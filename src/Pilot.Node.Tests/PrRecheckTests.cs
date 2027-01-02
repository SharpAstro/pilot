using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The <c>pilot: recheck</c> label (#286): the node sees it on any open PR of a tracked repo, decides whether the PR is its
/// own to look at, and runs one recheck of it at a time. GitHub is a fake gh over bare repos; git is the in-memory model, or real git under PILOT_TEST_REAL_GIT=1.
/// </summary>
public abstract class PrRecheckTestsBase : IDisposable
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected readonly string _root = Path.Combine(Path.GetTempPath(), "p2r-" + Guid.NewGuid().ToString("N")[..8]);
    private protected readonly SeededRepos _repos;
    private protected readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private protected readonly FakeWorkers _workers = new();
    private protected readonly FakeGitHub _github = new();
    private protected readonly FakeFleet _fleet = new();
    private protected readonly PrReviews _reviews;
    private protected readonly PrRecheck _recheck;
    private protected readonly string _head;

    protected PrRecheckTestsBase()
    {
        // The model owns _root, so PrOrigins.Git and PrOrigins.Push are answered by it; real git only when the run asks (PILOT_TEST_REAL_GIT=1).
        _repos = new SeededRepos(_root);
        var (widget, head) = PrOrigins.Make(_root, "widget", 7);
        _head = head;
        Directory.CreateDirectory(Roots);
        PrOrigins.Git(Roots, "clone", "-q", widget, "widget");
        PrOrigins.Git(WidgetClone, "config", "remote.origin.url", "https://github.com/acme/widget.git");
        PrOrigins.Git(WidgetClone, "config", $"url.{widget.Replace('\\', '/')}.insteadOf", "https://github.com/acme/widget.git");
        _github.Prs["acme/widget#7"] = Pr("OPEN");
        _github.OpenPrs[WidgetClone] = [GhAnswers.OpenPullRequest(number: 7, title: "PR 7", head: "feature/seven")];
        _github.SetLabels(7, PilotMarks.Recheck);

        var git = _repos.Git;
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1", RepoRootsGiven: [Roots]);
        var catalog = new RepoCatalog(_state, options);
        _reviews = new PrReviews(_state, _workers, _github, git, _repos.Planes(), catalog, options, TimeProvider.System)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            PostsItself = false,
        };
        // The node's own rebases make commits, and a CI runner has no identity of its own to make them with.
        PrOrigins.Git(WidgetClone, "config", "user.email", "t@example.com");
        PrOrigins.Git(WidgetClone, "config", "user.name", "t");
        _flights = new FlightCommander(_state, _repos.Planes(), TimeProvider.System, _workers);
        _legs = new LegCommander(_state, _workers, new FakeChecks(), _github, git, _repos.Planes(), _flights, options, TimeProvider.System)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
        };
        _recheck = new PrRecheck(_state, _github, _reviews, catalog, _legs) { Fleet = _fleet };
    }

    private protected readonly FlightCommander _flights;
    private protected readonly LegCommander _legs;

    private protected string Roots => Path.Combine(_root, "repos");

    private protected string WidgetClone => Path.Combine(Roots, "widget");

    private protected PullRequest Pr(string state) =>
        GhAnswers.PullRequestByNumber(number: 7, head: _head, url: "https://github.com/acme/widget/pull/7", title: "PR 7", author: "ada", baseBranch: "main", prState: state);

    public void Dispose() => _repos.Dispose();

    /// <summary>What the watch's search reads of acme/widget: PR 7, with the labels the fake gives it.</summary>
    private protected PullRequestRow[] WatchRead() =>
    [
        new PullRequestRow
        {
            Repo = "acme/widget",
            Number = 7,
            Title = "PR 7",
            Url = "https://github.com/acme/widget/pull/7",
            Kind = PullRequestKind.Unknown,
            Label = "Checking merge state",
            Labels = [.. _github.Labels.GetValueOrDefault(7)?.Keys ?? []],
        },
    ];

    /// <summary>One read of the watch that answered for acme/widget.</summary>
    private protected void Look() => _recheck.Looked(["acme/widget"], WatchRead());

    private protected async Task LookAsync()
    {
        Look();
        await _recheck.WhenIdleAsync();
    }

    /// <summary>One read of the watch whose list shows PR 7 with <paramref name="labels"/>, whatever the fake has on it.</summary>
    private protected async Task LookAtListAsync(params string[] labels)
    {
        _recheck.Looked(["acme/widget"], [.. WatchRead().Select(p => p with { Labels = labels })]);
        await _recheck.WhenIdleAsync();
    }

    private protected string[] Handled() => [.. _state.Cards().Where(c => c.Kind == PrRecheck.HandledKind && c.Bin == CardBin.Handled).Select(c => c.Title)];

    private protected PrReviewRow? Review() => _state.PrReviews().FirstOrDefault(r => r.Number == 7);

    /// <summary>A PR reviewed with review-pr at its head, the verdict in (approve unless asked otherwise), the recheck label on it.</summary>
    private protected async Task<PrReviewRow> ReviewedAsync(string verdict = "approve", string report = "Fine.")
    {
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.ReviewPr, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        var reviewer = Review().ShouldNotBeNull().Reviewer;
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.PrVerdict, Target = "pr/acme/widget#7", Args = [verdict, report], Who = reviewer }, Ct)).Error.ShouldBeNull();
        _github.LabelCalls.Clear();
        _github.SetLabels(7, PilotMarks.Recheck);
        return Review().ShouldNotBeNull();
    }

    private protected string Origin => Path.Combine(_root, "github", "widget.git");

    /// <summary>
    /// PR 7 as a branch of the base repo, <c>feature/seven</c>, one commit past main (which edits README.md when
    /// <paramref name="touchesReadme"/>); main then moves on (with its own README.md edit when <paramref name="mainEditsReadme"/>).
    /// The fake's PR 7 is the controller's, at that head. Returns the head and main's new tip.
    /// </summary>
    private protected (string Head, string Main) OwnBranch(bool touchesReadme, bool mainEditsReadme)
    {
        string[] who = ["-c", "user.email=t@example.com", "-c", "user.name=t"];
        var work = Path.Combine(_root, "work-own");
        PrOrigins.Git(_root, "clone", "-q", Origin, work);
        PrOrigins.Git(work, "checkout", "-q", "-b", "feature/seven");
        File.WriteAllText(Path.Combine(work, touchesReadme ? "README.md" : "seven.txt"), "seven\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "seven"]);
        var head = PrOrigins.Git(work, "rev-parse", "HEAD");
        PrOrigins.Git(work, "push", "-q", "-f", "origin", "HEAD:refs/heads/feature/seven", "HEAD:refs/pull/7/head");

        PrOrigins.Git(work, "checkout", "-q", "main");
        File.WriteAllText(Path.Combine(work, mainEditsReadme ? "README.md" : "main.txt"), "main moved\n");
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, [.. who, "commit", "-q", "-m", "main moves"]);
        PrOrigins.Git(work, "push", "-q", "origin", "HEAD:main");
        _github.Prs["acme/widget#7"] = GhAnswers.PullRequestByNumber(number: 7, head: head, url: "https://github.com/acme/widget/pull/7", title: "PR 7", author: "controller", baseBranch: "main", headRef: "feature/seven");
        return (head, PrOrigins.Git(work, "rev-parse", "HEAD"));
    }

    /// <summary>A changes review the recheck would start a fixer on, the PR's own and its branch in place, then changed by <paramref name="shape"/>.</summary>
    private protected async Task NoFixerAsync(Func<PrReviewRow, PrReviewRow> shape, string why, string login = "ada")
    {
        _github.Login = login;
        await ReviewedAsync("changes");
        PrOrigins.Git(Path.Combine(_root, "work-widget"), "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { HeadRef = "feature/seven" };
        _state.PutPrReview(shape(Review().ShouldNotBeNull()));
        _workers.Started.Clear();

        await LookAsync();

        _workers.Started.ShouldBeEmpty();
        Review().ShouldNotBeNull().Fixer.ShouldBeNull();
        Handled().ShouldBe([$"recheck of widget#7: nothing to do at {Short(_head)}: its review asks for changes, and no fixer starts: {why}"]);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrRecheck.FailedKind);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Changes]);
    }

    /// <summary>A flight of this node's on PR 7 (the recheck's PR), its leg done and pushed, reviewed and passed; the recheck label on the PR.</summary>
    private protected async Task<FlightRow> PassedFlightAsync(string? readme = null)
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(WidgetClone), Args = ["1", "Flight 1"], Who = "controller" }, Ct)).Error.ShouldBeNull();
        var flight = _state.Flights().Single();
        async Task Run(string verb, string target, string who, params string[] args) =>
            (await _legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct)).Error.ShouldBeNull();
        await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", "name=parser", "goal=Do it", "done-when=It is done", "item=The step");
        await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, "parser"), "controller");
        await Launched(() => _state.Legs(flight.Code).Single().Worker is not null, "the worker was not recorded");
        var worker = _state.Legs(flight.Code).Single().Worker.ShouldNotBeNull();
        File.WriteAllText(Path.Combine(flight.Worktree, readme is null ? "parser.txt" : "README.md"), readme ?? "work\n");
        PrOrigins.Git(flight.Worktree, "add", ".");
        PrOrigins.Git(flight.Worktree, "commit", "-q", "-m", "parser work");
        await Run(Verbs.Check, Verbs.LegTarget(flight.Code, "parser"), worker, "1");
        await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "parser"), worker, "done", "did it");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        await Launched(() => _state.Flights().Single().Review is not null, "the reviewer was not recorded");

        // The fake opens a PR of its own number; this one is PR 7 of acme/widget, at the head the plane pushed.
        var head = PrOrigins.Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Pr = Pr("OPEN") with { Head = head };
        _state.PutFlight(_state.Flights().Single() with { PullRequest = 7, PullRequestUrl = "https://github.com/acme/widget/pull/7" });
        _github.Prs["acme/widget#7"] = _github.Pr;
        // A reviewer that was held or queued at the open (a loaded machine, a limit) leaves no review: say why, not a null.
        var opened = _state.Flights().Single();
        opened.Review.ShouldNotBeNull($"no review after the PR opened; queued: {opened.Queued}; cards: {string.Join("; ", _state.Cards(openOnly: true).Select(c => $"{c.Kind}: {c.Title}"))}");
        await Run(Verbs.Review, "flight/" + flight.Code, opened.Review.Reviewer, "pass", "fine");
        _github.SetLabels(7, PilotMarks.Recheck);
        return _state.Flights().Single();
    }

    /// <summary>A session the node launches after the command answers is recorded later than that, on a loaded machine much later.</summary>
    private protected static async Task Launched(Func<bool> recorded, string what)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!recorded())
        {
            clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(120), what); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
            await Task.Delay(10, Ct);
        }
    }

    private protected static string Short(string sha) => sha[..9];

    /// <summary>Main moves on after the flight was cut, as it does while a PR waits.</summary>
    private protected void MainMoves(string file = "later.txt", string text = "later\n")
    {
        var work = Path.Combine(_root, "work-widget");
        PrOrigins.Git(work, "fetch", "-q", "origin", "main");
        PrOrigins.Git(work, "reset", "-q", "--hard", "origin/main");
        File.WriteAllText(Path.Combine(work, file), text);
        PrOrigins.Git(work, "add", ".");
        PrOrigins.Git(work, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "later on main");
        PrOrigins.Git(work, "push", "-q", "origin", "HEAD:main");
    }

    private protected FlightRow Flight(string code, bool own, int number = 7) => new()
    {
        Code = code,
        Repo = "widget",
        RepoPath = own ? WidgetClone : "/elsewhere/widget",
        Issue = 1,
        Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/w",
        Base = "main",
        State = FlightState.Flying,
        CreatedAt = DateTimeOffset.UtcNow,
        PullRequest = number,
        PullRequestUrl = $"https://github.com/acme/widget/pull/{number}",
    };

    // Up to 10 s: what a passing wait takes is unchanged, and 2 s failed on a machine busy with its flights' builds (SE1, 2026-10-27).
    private protected static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 1000 && !condition(); i++)
        {
            await Task.Delay(10, Ct);
        }
        condition().ShouldBeTrue();
    }

    private protected sealed class FakeFleet : IFleet
    {
        public List<IFleetPeer> Peers { get; } = [];

        IReadOnlyList<IFleetPeer> IFleet.Peers() => [.. Peers];
    }

    private protected sealed class Peer(string endpoint) : IFleetPeer
    {
        public string Name => endpoint;

        public string Endpoint => endpoint;

        public bool HasGrant => true;

        public bool InFleet { get; init; } = true;

        public bool Unreachable { get; init; }

        public Exception? Throws { get; init; }

        public FlightRow[] Flights { get; init; } = [];

        public PrReviewRow[] PrReviews { get; init; } = [];

        /// <summary>What it read of the open PRs, which the watch may take.</summary>
        public PullRequestsRow? PullRequests { get; init; }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) =>
            Throws is not null ? Task.FromException<FleetLoad>(Throws) : Unreachable ? Task.FromException<FleetLoad>(new HttpRequestException("connection refused")) : Task.FromResult(new FleetLoad(null, Flights, PrReviews, PullRequests: PullRequests));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

}

/// <summary>Part 1 of PrRecheckTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrRecheckTests1 : PrRecheckTestsBase
{
    [Fact]
    public async Task AnUntouchedLabelledPrStartsAReviewAndItsLabelBecomesReviewing()
    {
        await LookAsync();

        var review = Review().ShouldNotBeNull();
        (review.Repo, review.State, review.Head).ShouldBe(("acme/widget", PrReviewState.Reviewing, _head));
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-review-widget-7");
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
        Handled().ShouldBe(["recheck of widget#7: review started"]);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou);
    }

    [Fact]
    public async Task APrWithoutTheLabelIsLeftAlone()
    {
        _github.SetLabels(7, "pilot: passed");

        await LookAsync();

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        _github.Labels[7].Keys.ShouldBe(["pilot: passed"]);
    }

    [Fact]
    public async Task ALabelThatOnlyTheListShowsStartsNothingAndCostsOneReadOfThatPr()
    {
        // The list may be another node's read, or older than the PR is now: on GitHub the label is not on it.
        _github.Labels[7].Clear();

        await LookAtListAsync(PilotMarks.Recheck);

        _workers.Started.ShouldBeEmpty();
        Review().ShouldBeNull();
        _state.Cards().ShouldBeEmpty();
        _github.LabelCalls.ShouldBeEmpty();
        _github.RemoveCalls.ShouldBeEmpty();
        _github.PrReads["acme/widget#7"].ShouldBe(1);

        // Put on afterwards it is taken at the next look, though no list ever showed it gone.
        _github.SetLabels(7, PilotMarks.Recheck);
        await LookAsync();

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-review-widget-7");
    }

    [Theory]
    [InlineData("MERGED", "merged")]
    [InlineData("CLOSED", "closed")]
    public async Task APrMergedOrClosedMeanwhileLosesTheLabelAndAHandledLineSaysWhy(string state, string said)
    {
        _github.Prs["acme/widget#7"] = Pr(state);

        await LookAsync();

        _github.Labels[7].Keys.ShouldBeEmpty();
        _github.RemoveCalls.ShouldBe([(7, PilotMarks.Recheck)]);
        Handled().ShouldBe([$"recheck of widget#7: already {said}"]);
        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task APrAlreadyInTheMergeQueueIsLeftWithTheQueuedLabelAlone()
    {
        _github.Queue = GhAnswers.MergeQueue("queued", _head, 1);

        await LookAsync();

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Queued]);
        Handled().ShouldBe(["recheck of widget#7: already queued"]);
        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARecheckThatCannotReadTheJobKeepsTheLabelAndRaisesAForYouCardOnceUntilTheLabelIsPutBack()
    {
        // No grant: gh cannot read the PR.
        _github.Prs.Clear();

        await LookAsync();

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Recheck]);
        var card = _state.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind, card.Subject).ShouldBe((CardBin.ForYou, PrRecheck.FailedKind, "pr/acme/widget#7"));
        card.Title.ShouldBe("The recheck of widget#7 could not run");
        card.Detail.ShouldNotBeNull().ShouldContain("not found");
        Handled().ShouldBeEmpty();

        // Looked at again with the label still on: not tried every look.
        var cards = _state.Cards().Length;
        await LookAsync();
        await LookAsync();
        _state.Cards().Length.ShouldBe(cards);

        // Taken off and put back, with gh working again: it runs, and the card is closed.
        _github.Labels[7].Clear();
        await LookAsync();
        _github.Prs["acme/widget#7"] = Pr("OPEN");
        _github.Labels[7].TryAdd(PilotMarks.Recheck, 0);
        await LookAsync();
        Review().ShouldNotBeNull();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrRecheck.FailedKind);
    }

    [Fact]
    public async Task AReviewThatCannotStartKeepsTheLabelAndRaisesAForYouCard()
    {
        _workers.Fail = new FlightException("claude would not start");

        await LookAsync();

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Recheck]);
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == PrRecheck.FailedKind);
        (card.Bin, card.Detail).ShouldBe((CardBin.ForYou, card.Detail));
        card.Detail.ShouldNotBeNull().ShouldContain("claude would not start");
        _github.LabelCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task APrAnotherNodeHoldsAReviewOrAFlightOfIsLeftToThatNode()
    {
        _fleet.Peers.Add(new Peer("a.local:1") { Flights = [Flight("AA1", own: false)] });
        _fleet.Peers.Add(new Peer("b.local:1") { Unreachable = true });

        await LookAsync();

        Review().ShouldBeNull();
        _workers.Started.ShouldBeEmpty();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Recheck]);
        _state.Cards().ShouldBeEmpty();

        // Its review is as much its own as its flight.
        _fleet.Peers.Clear();
        _fleet.Peers.Add(new Peer("c.local:1") { PrReviews = [new PrReviewRow { Repo = "acme/widget", Number = 7, State = PrReviewState.Closed, Url = "u", Base = "main", Head = "h", ClonePath = "c", Worktree = "w", Reviewer = "r", StartedAt = DateTimeOffset.UtcNow }] });
        _github.Labels[7].Clear();
        await LookAsync();
        _github.Labels[7].TryAdd(PilotMarks.Recheck, 0);
        await LookAsync();
        Review().ShouldBeNull();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Recheck]);
    }

    [Fact]
    public async Task APeerThatHoldsNothingOfItOrDoesNotAnswerLeavesThePrToThisNode()
    {
        _fleet.Peers.Add(new Peer("a.local:1") { Flights = [Flight("AA1", own: false, number: 8)] });
        _fleet.Peers.Add(new Peer("b.local:1") { Unreachable = true });
        // One that is only commanded from here holds up nothing by what it says.
        _fleet.Peers.Add(new Peer("c.local:1") { InFleet = false, Flights = [Flight("AA2", own: false)] });

        await LookAsync();

        Review().ShouldNotBeNull();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
    }

    [Fact]
    public async Task APeerWhoseEventStreamCannotConnectLeavesThePrToThisNode()
    {
        _fleet.Peers.Add(new Peer("a.local:1") { Throws = new System.Net.WebSockets.WebSocketException("Unable to connect to the remote server") });

        await LookAsync();

        Review().ShouldNotBeNull();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
        Handled().ShouldBe(["recheck of widget#7: review started"]);
        _state.Cards().ShouldNotContain(c => c.Kind == PrRecheck.FailedKind);
    }

    [Fact]
    public async Task APeerThatThrowsInvalidOperationLeavesThePrToThisNode()
    {
        _fleet.Peers.Add(new Peer("a.local:1") { Throws = new InvalidOperationException("not connected") });

        await LookAsync();

        Review().ShouldNotBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrRecheck.FailedKind);
    }

    [Fact]
    public async Task APeerThatTimesOutLeavesThePrToThisNode()
    {
        _fleet.Peers.Add(new Peer("a.local:1") { Throws = new TimeoutException("no answer") });

        await LookAsync();

        Review().ShouldNotBeNull();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
        Handled().ShouldBe(["recheck of widget#7: review started"]);
        _state.Cards().ShouldNotContain(c => c.Kind == PrRecheck.FailedKind);
    }

    [Fact]
    public async Task ARecheckThatCannotStartNamesThePeersItCouldNotReach()
    {
        _fleet.Peers.Add(new Peer("a.local:1") { Throws = new System.Net.WebSockets.WebSocketException("Unable to connect to the remote server") });
        _workers.Fail = new FlightException("claude would not start");

        await LookAsync();

        var card = _state.Cards(openOnly: true).Single(c => c.Kind == PrRecheck.FailedKind);
        card.Detail.ShouldNotBeNull().ShouldContain("Could not reach: a.local:1");
    }

    [Fact]
    public async Task AReviewedPrWhoseHeadMovedSinceTheReviewIsReviewedAfresh()
    {
        var review = await ReviewedAsync();
        var moved = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, "a later push");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved };

        await LookAsync();

        var now = Review().ShouldNotBeNull();
        (now.State, now.Head).ShouldBe((PrReviewState.Reviewing, moved));
        now.Head.ShouldNotBe(review.Head);
        Handled().ShouldBe([$"recheck of widget#7: head {Short(moved)} was not the one reviewed ({Short(_head)}), review restarted"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
    }

    [Fact]
    public async Task ARecheckOfAMovedHeadLeavesTheOpenDesignRingForTheReviewItStartsInsteadOfClosingItAsMoved()
    {
        // A review whose design question has no option that reaches the criteria: its ring is open.
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.ReviewPr, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        (await _reviews.RunAsync(new CommandRequest
        {
            Verb = Verbs.PrVerdict, Target = "pr/acme/widget#7", Who = Review().ShouldNotBeNull().Reviewer, Args = ["comment", "A question.", DecidableDesign.NoneReaches],
        }, Ct)).Error.ShouldBeNull();
        // The node does not post it here, so the controller does: the post is when the design question is held for its second read (pilot #1855).
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.PostReview, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        // The second read leaves it open, and its post raises the design card.
        // The first sweep ends the posted review; the next starts the second read.
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);
        (await _reviews.RunAsync(new CommandRequest
        {
            Verb = Verbs.PrVerdict, Target = "pr/acme/widget#7", Who = Review().ShouldNotBeNull().Reviewer, Args = ["comment", "A question.", DecidableDesign.NoneReaches],
        }, Ct)).Error.ShouldBeNull();
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.PostReview, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        var ring = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.DesignKind).ShouldHaveSingleItem();
        _github.SetLabels(7, PilotMarks.Recheck);
        var moved = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, "a later push");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved };

        await LookAsync();

        // The recheck started a review of the new head, which settles the question: the ring is not closed for the head here
        // (PrRecheck passes newerReviewFollows: true), where a plain sweep would close it as "the head moved".
        Review().ShouldNotBeNull().Head.ShouldBe(moved);
        var now = _state.Cards().Single(c => c.Id == ring.Id);
        now.State.ShouldBe(CardState.Open);
        now.Outcome.ShouldBeNull();
    }
}

/// <summary>Part 2 of PrRecheckTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrRecheckTests2 :PrRecheckTestsBase
{
    /// <summary>The fixer pushes a commit: the PR's head moves and the fixer's worktree, which pushed it, holds it (a head it lacks is the moved-head stop, pilot #1341).</summary>
    private string FixerPushes()
    {
        var moved = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, "the fixer's push");
        var tree = Path.Combine(WidgetClone, ".claude", "worktrees", "fix-widget-7");
        if (Directory.Exists(tree))
        {
            PrOrigins.Git(tree, "fetch", "-q", "origin", "refs/pull/7/head");
            PrOrigins.Git(tree, "merge", "-q", "--ff-only", moved);
        }
        return moved;
    }

    [Fact]
    public async Task AReviewedPrWhoseHeadIsTheOneReviewedAndPassedAndGreenIsQueued()
    {
        await ReviewedAsync();
        _github.Checks = ChoiceStatus.Passing;
        _github.Queues = true;
        _github.Queue = GhAnswers.MergeQueue("idle", _head);

        await LookAsync();

        _github.Merged.ShouldHaveSingleItem().ShouldBe((7, _head, _reviews.Models.MergeMethod));
        Review().ShouldNotBeNull().QueuedAt.ShouldNotBeNull();
        Handled().ShouldBe([$"recheck of widget#7: passed and green, queued for merge at {Short(_head)}"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Queued]);
    }

    [Fact]
    public async Task APassedPrIsNotQueuedForALabelThatOnlyTheListShows()
    {
        await ReviewedAsync();
        _github.Checks = ChoiceStatus.Passing;
        _github.Queues = true;
        _github.Queue = GhAnswers.MergeQueue("idle", _head);
        _github.Labels[7].Clear();

        await LookAtListAsync(PilotMarks.Recheck);

        _github.Merged.ShouldBeEmpty();
        Review().ShouldNotBeNull().QueuedAt.ShouldBeNull();
        Handled().ShouldBeEmpty();
        _github.LabelCalls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewedPrThatConflictsGetsAForYouCardAndTheConflictsLabel()
    {
        await ReviewedAsync();
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Mergeable = "CONFLICTING" };

        await LookAsync();

        var card = _state.Cards(openOnly: true).Single(c => c.Kind == PrRecheck.ConflictKind);
        (card.Bin, card.Subject).ShouldBe((CardBin.ForYou, "pr/acme/widget#7"));
        card.Detail.ShouldNotBeNull().ShouldContain("not pilot's branch to update");
        Handled().ShouldBe(["recheck of widget#7: conflicts with its base, not pilot's branch to update: a card asks you"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Conflicts]);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewedPrOnTheControllersOwnBranchThatConflictsGetsItsBaseMergedInAndIsReviewedAfresh()
    {
        var (head, main) = OwnBranch(touchesReadme: false, mainEditsReadme: false);
        await ReviewedAsync();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Mergeable = "CONFLICTING" };

        await LookAsync();

        var updated = PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven");
        updated.ShouldNotBe(head);
        PrOrigins.Git(Origin, "merge-base", "--is-ancestor", main, updated).ShouldBeEmpty();
        // The base was merged in, not rebased onto: the head read is kept, and the push was a plain fast-forward of it.
        PrOrigins.Git(Origin, "merge-base", "--is-ancestor", head, updated).ShouldBeEmpty();
        Handled().ShouldBe(["recheck of widget#7: main merged in, review restarted"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
        Review().ShouldNotBeNull().State.ShouldBe(PrReviewState.Reviewing);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrRecheck.ConflictKind);
        Directory.Exists(Path.Combine(WidgetClone, ".claude", "worktrees", "update-widget-7")).ShouldBeFalse();
    }

    [Fact]
    public async Task AReviewedPassedPrOnTheControllersOwnBranchWhoseBaseMergeConflictsStartsOneConflictFixerAndRaisesNoCard()
    {
        var (head, _) = OwnBranch(touchesReadme: true, mainEditsReadme: true);
        await ReviewedAsync();
        _workers.Started.Clear();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { Mergeable = "CONFLICTING" };

        await LookAsync();

        PrOrigins.Git(Origin, "rev-parse", "refs/heads/feature/seven").ShouldBe(head);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrRecheck.ConflictKind);
        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-fix-widget-7");
        Handled().ShouldHaveSingleItem().ShouldContain("a conflict fixer is on it");
    }

    [Fact]
    public async Task AReviewedPrWhoseChangesNobodyIsFixingStartsItsFixerAndKeepsTheChangesLabel()
    {
        // tianwen #1857: its fixer could not start, and once that was cleared the recheck took the label off with nothing started.
        _github.Login = "ada";
        await ReviewedAsync("changes");
        Review().ShouldNotBeNull().Fixer.ShouldBeNull();
        _workers.Started.Clear();
        // The PR's branch, which the fixer works on: in the origin, and said by gh.
        PrOrigins.Git(Path.Combine(_root, "work-widget"), "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { HeadRef = "feature/seven" };

        await LookAsync();

        _workers.Started.ShouldHaveSingleItem().Name.ShouldBe("du1-fix-widget-7");
        Review().ShouldNotBeNull().Fixer.ShouldBe("du1-fix-widget-7");
        Handled().ShouldBe([$"recheck of widget#7: its review asks for changes at {Short(_head)}, fixer started"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Changes]);
    }

    [Fact]
    public async Task ARecheckOfAPassThatLeftPointsKeepsTheFixingLabelWhileItsFixerIsOn()
    {
        // The label is the one rule's answer (a fixer on it reads fixing), not a flat passed written over the fixer's label.
        _github.Login = "ada";
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.ReviewPr, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.PrVerdict, Target = "pr/acme/widget#7", Args = ["approve", "Fine.\n\n## Not blocking\n- the title could be shorter in README.md:2\n"], Who = Review().ShouldNotBeNull().Reviewer }, Ct)).Error.ShouldBeNull();
        _state.PutPrReview(Review().ShouldNotBeNull() with { Fixer = "du1-fix-widget-7", FixerJob = "job-1" });
        _github.SetLabels(7, PilotMarks.Recheck);

        await LookAsync();

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Fixing]);
    }

    [Fact]
    public async Task ARecheckStartsNoFixerOnAReviewThatAsksAQuestionOfDesign() =>
        await NoFixerAsync(r => r with { Findings = [new PrFinding { Path = "README.md", Line = 1, Body = "design: is this wanted?", Inline = false }] },
            "its review asks a question of design, which is the author's to decide");

    [Fact]
    public async Task ARecheckStartsNoFixerOnceTheFixLoopIsHeld() =>
        await NoFixerAsync(r => r with { FixRound = ReviewConvergence.RunawayRounds, Rounds = PrFixTestsBase.RunawayHeld() },
            "its fix loop is held: it has had 8 rounds with changes, which is the 8-round guard: it holds however the points stand, so no more start");

    [Fact]
    public async Task ARecheckStartsNoFixerOnSomeoneElsesPrUntilFixItIsChosen() =>
        await NoFixerAsync(r => r, "it is ada's PR, and Fix it has not been chosen", login: "grace");

    private CardRow[] NoFixerCards(bool openOnly = false) => [.. _state.Cards(openOnly: openOnly).Where(c => c.Kind == PrReviews.NoFixerKind)];

    private static PrReviewRow AsksDesign(PrReviewRow r) =>
        r with { Findings = [new PrFinding { Path = "README.md", Line = 1, Body = "design: is this wanted?", Inline = false }] };

    [Fact]
    public async Task ARecheckOfAChangesReviewWithNoFixerRingsTheOwnerOnceAndADismissalSticksUntilTheHeadMoves()
    {
        await NoFixerAsync(AsksDesign, "its review asks a question of design, which is the author's to decide");

        var ring = NoFixerCards(openOnly: true).ShouldHaveSingleItem();
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Kind.ShouldBe(PrReviews.NoFixerKind);
        ring.Detail.ShouldNotBeNull().ShouldContain("design: is this wanted?");
        ring.Detail.ShouldContain("the author's to decide");

        // A sweep, and the same recheck again, leave it open and add no second.
        await _reviews.SweepAsync(Ct);
        _github.SetLabels(7, PilotMarks.Recheck);
        await LookAsync();
        NoFixerCards(openOnly: true).ShouldHaveSingleItem().Id.ShouldBe(ring.Id);

        // Dismissed, the label put back: a recheck, a sweep and another recheck raise nothing again.
        _state.CloseCard(ring.Id, "dismissed", "controller");
        _github.SetLabels(7, PilotMarks.Recheck);
        await LookAsync();
        await _reviews.SweepAsync(Ct);
        _github.SetLabels(7, PilotMarks.Recheck);
        await LookAsync();
        NoFixerCards().ShouldHaveSingleItem().Outcome.ShouldBe("dismissed");

        // Nothing the node closed on its own says a bare "handled" (the Handled lines are born closed, as records).
        _state.Cards().Where(c => c.Bin != CardBin.Handled && c.State == CardState.Closed && c.ClosedBy == "node")
            .ShouldNotContain(c => c.Outcome == "handled");
    }

    [Fact]
    public async Task TheNoFixerRingClosesNamingTheHeadThatMovedPastIt()
    {
        await NoFixerAsync(AsksDesign, "its review asks a question of design, which is the author's to decide");
        var ring = NoFixerCards(openOnly: true).ShouldHaveSingleItem();
        var moved = PrOrigins.Push(Path.Combine(_root, "work-widget"), 7, "a later push");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved, HeadRef = "feature/seven" };
        _github.SetLabels(7, PilotMarks.Recheck);

        await LookAsync();

        var closed = NoFixerCards().ShouldHaveSingleItem();
        closed.Id.ShouldBe(ring.Id);
        (closed.State, closed.ClosedBy).ShouldBe((CardState.Closed, "node"));
        closed.Outcome.ShouldNotBeNull().ShouldContain("the head moved past");
        closed.Outcome.ShouldContain(Short(moved));
    }

    [Fact]
    public async Task TheFixersPushWhoseReviewCouldNotStartStaysAnOpenCardAfterTheSweep()
    {
        _github.Login = "ada";
        await ReviewedAsync("changes");
        PrOrigins.Git(Path.Combine(_root, "work-widget"), "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { HeadRef = "feature/seven" };
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        Review().ShouldNotBeNull().Fixer.ShouldNotBeNull();

        // The fixer pushed, and the review of the pushed head cannot start.
        var moved = FixerPushes();
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved, HeadRef = "feature/seven" };
        _workers.Fail = new FlightException("claude would not start");

        await _reviews.SweepAsync(Ct);

        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == PrReviews.PushedUnreviewedKind);
    }

    [Theory]
    [InlineData("MERGED", "merged")]
    [InlineData("CLOSED", "closed")]
    public async Task TheFixersUnreviewedPushCardClosesOnceThePrIsMergedOrClosed(string prState, string said)
    {
        // The node presses Review on this card on each look (#1311); a PR that is gone must not keep it, or the press reads GitHub for ever.
        _github.Login = "ada";
        await ReviewedAsync("changes");
        PrOrigins.Git(Path.Combine(_root, "work-widget"), "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { HeadRef = "feature/seven" };
        (await _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = "pr/acme/widget#7", Who = "controller" }, Ct)).Error.ShouldBeNull();
        var moved = FixerPushes();
        _github.Prs["acme/widget#7"] = Pr("OPEN") with { Head = moved, HeadRef = "feature/seven" };
        _workers.Fail = new FlightException("claude would not start");
        await _reviews.SweepAsync(Ct);
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.PushedUnreviewedKind).ShouldHaveSingleItem();

        _github.Prs["acme/widget#7"] = Pr(prState) with { Head = moved, HeadRef = "feature/seven" };
        await _reviews.SweepAsync(Ct);

        var closed = _state.Cards().Single(c => c.Id == card.Id);
        (closed.State, closed.ClosedBy).ShouldBe((CardState.Closed, "node"));
        closed.Outcome.ShouldNotBeNull().ShouldContain($"acme/widget#7 is {said}");
    }

    [Fact]
    public async Task TheFixerGuardSaysNoForARepoTheNodeDoesNotTrack()
    {
        // A recheck only looks at tracked repos, so this is the guard itself: a repo that left the roots between look and fix gets none.
        _github.Login = "ada";
        var review = await ReviewedAsync("changes");

        (await _reviews.WhyNoFixerAsync(new PrRef("acme", "gadget", 7), review, Ct)).ShouldBe("acme/gadget is not a repo the node tracks");
        (await _reviews.WhyNoFixerAsync(new PrRef("acme", "widget", 7), review, Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task AReviewedPrWithNothingToDoSaysWhereItStands()
    {
        await ReviewedAsync();
        _github.Checks = ChoiceStatus.Pending;

        await LookAsync();

        _github.Merged.ShouldBeEmpty();
        Handled().ShouldBe([$"recheck of widget#7: nothing to do at {Short(_head)}: its checks are still running"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Passed]);
    }

    [Fact]
    public async Task AReviewedPrHeldForItsLiveFixerSaysSoNotThatItsChecksAreRunning()
    {
        // pilot #1291: a fixer of PR 7 the row does not name is still working, so the PR is held; the recheck names the fixer.
        await ReviewedAsync();
        _github.Checks = ChoiceStatus.Pending;
        _state.PutSession(new SessionRow
        {
            Id = "feed1234", SessionId = "feed1234-0000", Name = "du1-fix-widget-7", Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Fixer,
            Pr = 7, Repo = "widget", ContextTokens = 0, ContextWindow = 1, State = SessionState.Working, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow,
        });

        await LookAsync();

        _github.Merged.ShouldBeEmpty();
        Handled().ShouldBe([$"recheck of widget#7: nothing queued at {Short(_head)}: its fixer du1-fix-widget-7 is still working on it"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Passed]);
    }

    [Fact]
    public async Task AFlightsPrBehindItsBaseHasItMergedInAndItsPassedReviewCarriedToTheNewHead()
    {
        var flight = await PassedFlightAsync();
        MainMoves();
        _github.Merge = GhAnswers.MergeState(MergeKinds.Behind);

        await LookAsync();

        var now = _state.Flights().Single();
        PrOrigins.Git(now.Worktree, "merge-base", "--is-ancestor", "origin/main", "HEAD");
        var review = now.Review.ShouldNotBeNull();
        // Only a clean merge of the base moved the head: the pass goes with it.
        review.State.ShouldBe(ReviewState.Passed);
        var read = review.ReviewedHead.ShouldNotBeNull();
        read.ShouldNotBe(flight.Review.ShouldNotBeNull().ReviewedHead);
        read.ShouldBe(PrOrigins.Git(now.Worktree, "rev-parse", "HEAD").Trim());
        Handled().ShouldBe([$"recheck of widget#7: brought up to date with main, its review carried over to {Short(read)}"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Passed]);
        _github.Merged.ShouldBeEmpty();
    }
}

/// <summary>Part 3 of PrRecheckTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class PrRecheckTests3 : PrRecheckTestsBase
{
    [Fact]
    public async Task AFlightsPrWhoseBaseMergeConflictsSendsTheLastLegRoundAndTheHandledLineSaysSo()
    {
        await PassedFlightAsync(readme: "theirs\n");
        MainMoves("README.md", "ours\n");
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "CONFLICTING" };

        await LookAsync();

        // The last leg went round once with the conflict (a review round it is not), and nothing rings: the Handled line says a worker has it.
        var said = Handled().ShouldHaveSingleItem();
        said.ShouldStartWith("recheck of widget#7: merging ");
        said.ShouldContain("conflicts");
        said.ShouldContain(LegCommander.WorkerResolves);
        _state.Legs(_state.Flights().Single().Code).ShouldAllBe(l => l.GoArounds == 1 && l.ReviewGoArounds == 0 && l.State == LegState.Flying);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.Ring);
    }

    [Fact]
    public async Task AFlightsPrWithAFailingCheckIsSentBackAsChangesEvenWhenTheTimedLookTriedThatHeadAlready()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Failing;
        var timed = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        await timed.LookAsync(Ct);
        await timed.LookAsync(Ct);
        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);

        // The head is the same and the look would not send it back again; the person asking does. The go-around that followed
        // is taken as done and passed again, the checks still red.
        // The node's round took the leg round (its worker starts in the background) and it is taken as done again.
        var code = _state.Flights().Single().Code;
        await Launched(() => _state.Legs(code).All(l => l.State == LegState.Flying), "the node's round did not start");
        await Launched(() => _github.Labels[7].ContainsKey(PilotMarks.Fixing), "the label did not follow the round");
        foreach (var leg in _state.Legs(_state.Flights().Single().Code))
        {
            _state.PutLeg(leg with { State = LegState.Done });
        }
        _state.PutFlight(_state.Flights().Single() with { Review = _state.Flights().Single().Review.ShouldNotBeNull() with { State = ReviewState.Passed } });
        _github.DraftCalls.Clear();
        _github.SetLabels(7, PilotMarks.Recheck);
        await timed.LookAsync(Ct);
        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);

        await LookAsync();

        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        _github.DraftCalls.ShouldContain((7, true));
        Handled().ShouldBe([$"recheck of widget#7: checks failed at {Short(_github.Pr.ShouldNotBeNull().Head)}, sent back as changes"]);
        await Launched(() => _state.Legs(code).All(l => l.State == LegState.Flying), "the node's round did not start");
        await Launched(() => _github.Labels[7].ContainsKey(PilotMarks.Fixing), "the label did not follow the round");
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Fixing]);
    }

    // Pilot #2155: the branch moved past the red head GitHub still answered, so the recheck says so and not that a round is being started.
    [Fact]
    public async Task ARedChecksRecheckOfAHeadTheBranchHasMovedPastSaysSoAndSendsNothing()
    {
        var flight = await PassedFlightAsync();
        var red = _github.Pr.ShouldNotBeNull().Head;
        File.WriteAllText(Path.Combine(flight.Worktree, "late.txt"), "late\n");
        PrOrigins.Git(flight.Worktree, "add", ".");
        PrOrigins.Git(flight.Worktree, "commit", "-q", "-m", "late work");
        PrOrigins.Git(flight.Worktree, "push", "-q", "origin", flight.Branch);
        _github.Checks = ChoiceStatus.Failing;

        await LookAsync();

        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        Handled().ShouldBe([$"recheck of widget#7: checks failed at {Short(red)}: {LegCommander.ChecksHeadReplaced}, asked again at the next look"]);
    }

    // PIL1898: the label follows the round the recheck sent, whichever of the round's start and the recheck's write lands first.
    [Fact]
    public async Task ARedChecksRecheckLeavesFixingWhenTheRoundsWorkerIsRecordedAfterTheRecheckEnded()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Failing;
        var code = _state.Flights().Single().Code;
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = up.Task;

        await LookAsync();

        // The round's worker is not up yet: the leg is still done and the label reads changes.
        _state.Legs(code).ShouldAllBe(l => l.State == LegState.Done);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Changes]);

        up.SetResult();
        await Launched(() => _state.Legs(code).All(l => l.State == LegState.Flying), "the node's round did not start");
        await Launched(() => _github.Labels[7].ContainsKey(PilotMarks.Fixing), "the label did not follow the round");

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Fixing]);
        _state.Flights().Single().Review.ShouldNotBeNull().Label.ShouldBe(PilotMarks.Fixing);
    }

    [Fact]
    public async Task ARedChecksRecheckLeavesFixingWhenTheRoundsWorkerIsRecordedBeforeTheRechecksLabelWriteLands()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Failing;
        var code = _state.Flights().Single().Code;
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var write = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = up.Task;
        // The first write is the turn to changes; the second is the recheck's own, held.
        _github.LabelHold = write.Task;
        _github.LabelHoldOn = 2;

        Look();
        await _github.LabelHoldReached.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);

        // The recheck chose its label while the leg was done; now the worker is recorded, and only then does the write land.
        up.SetResult();
        await Launched(() => _state.Legs(code).All(l => l.State == LegState.Flying), "the node's round did not start");
        write.SetResult();
        await _recheck.WhenIdleAsync();
        await Launched(() => _github.Labels[7].ContainsKey(PilotMarks.Fixing), "the label did not follow the round");

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Fixing]);
        _github.Labels[7].ShouldNotContainKey(PilotMarks.Recheck);
    }

    [Fact]
    public async Task AFlightsPrWhoseHeadTheReviewNeverReadIsReviewedAfresh()
    {
        await PassedFlightAsync();
        const string moved = "ab12cd34ab12cd34ab12cd34ab12cd34ab12cd34";
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = moved };
        var started = _workers.Started.Count;

        await LookAsync();

        _workers.Started.Count.ShouldBe(started + 1);
        var review = _state.Flights().Single().Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Reviewing);
        Handled().ShouldBe([$"recheck of widget#7: head ab12cd34a was not the one reviewed, review restarted at {Short(review.ReviewedHead.ShouldNotBeNull())}"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
    }

    [Fact]
    public async Task AFlightsPassedGreenCleanPrGoesToTheMergeQueue()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Passing;
        _github.Queues = true;

        await LookAsync();

        var head = _github.Pr.ShouldNotBeNull().Head;
        _github.Merged.ShouldHaveSingleItem().ShouldBe((7, head, _legs.Models.MergeMethod));
        Handled().ShouldBe([$"recheck of widget#7: passed and green, queued for merge at {Short(head)}"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Queued]);
    }

    [Fact]
    public async Task ARecheckWhileTheFlightsMergeRunsSaysSoTakesTheLabelOffAndDoesNotSayMerged()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Passing;
        var head = _github.Pr.ShouldNotBeNull().Head;
        var open = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.OnCall = call =>
        {
            if (call != nameof(IGitHub.MergeAsync))
            {
                return Task.CompletedTask;
            }
            reached.TrySetResult();
            return Task.WhenAny(open.Task, Task.Delay(TimeSpan.FromSeconds(25)));
        };
        var first = _legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(_state.Flights().Single().Code), Args = [head], Who = "controller" }, Ct);
        (await Task.WhenAny(reached.Task, Task.Delay(TimeSpan.FromSeconds(120), Ct))).ShouldBe(reached.Task, "the first merge did not reach GitHub"); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)

        await LookAsync();

        Handled().ShouldBe([$"recheck of widget#7: a merge is already running at {Short(head)}"]);
        Handled().ShouldNotContain(h => h.Contains("merged at"));
        _github.Labels[7].Keys.ShouldNotContain(PilotMarks.Recheck);
        open.SetResult();
        (await first).Ok.ShouldBeTrue();
        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ARecheckOfAFlightWhoseReviewNotesLegIsLeftLabelsItFixingNotPassed()
    {
        // pilot #1436: a pass with notes reads passed while its review-notes leg makes the fixes; a recheck must not put passed back.
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Pending;
        var code = _state.Flights().Single().Code;
        _state.PutLeg(new LegRow { Flight = code, Name = "review-notes", Order = 2, Goal = "Make the review's notes", DoneWhen = "They are made", State = LegState.Planned });

        await LookAsync();

        _github.Labels[7].Keys.ShouldBe([PilotMarks.Fixing]);
    }

    [Fact]
    public async Task AFlightsPrWithNothingToDoSaysSoAndLeavesTheLabelForWhereItStands()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Pending;
        var started = _workers.Started.Count;

        await LookAsync();

        _github.Merged.ShouldBeEmpty();
        _workers.Started.Count.ShouldBe(started);
        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        Handled().ShouldBe([$"recheck of widget#7: nothing to do at {Short(_github.Pr.ShouldNotBeNull().Head)}: its checks are still running"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Passed]);
    }

    [Fact]
    public async Task ALabelPutBackWhileARecheckRunsRunsItOnceMoreAfterNeverTwiceAtOnce()
    {
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;

        // The first recheck waits on its worker's start.
        Look();
        await WaitFor(() => _state.PrReviews().Length == 0 && _workers.Hold is null);
        _workers.Started.ShouldBeEmpty();

        // The label still there at the next looks: no second run beside it.
        Look();
        Look();

        // Taken off and put back while it runs.
        _github.Labels[7].Clear();
        Look();
        _github.Labels[7].TryAdd(PilotMarks.Recheck, 0);
        var reads = _github.PrReads["acme/widget#7"];
        Look();
        _workers.Started.ShouldBeEmpty();
        // It is read on the PR at once, before the first recheck's own label takes it off.
        await WaitFor(() => _github.PrReads["acme/widget#7"] == reads + 1);

        gate.SetResult();
        await _recheck.WhenIdleAsync();

        // Once, then once more: the second finds the review the first started, which is its own now.
        _workers.Started.Count.ShouldBe(1);
        Handled().ShouldContain("recheck of widget#7: review started");
        Handled().ShouldContain(h => h.Contains("its review is still reading it"));
        Handled().Length.ShouldBe(2);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
    }

    [Fact]
    public async Task ALabelThatOnlyTheListShowsPutBackRunsTheRecheckNoSecondTime()
    {
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        Look();
        await WaitFor(() => _workers.Hold is null);

        // Taken off while it runs; the next list still has it.
        _github.Labels[7].Clear();
        Look();
        _recheck.Looked(["acme/widget"], [.. WatchRead().Select(p => p with { Labels = [PilotMarks.Recheck] })]);
        gate.SetResult();
        await _recheck.WhenIdleAsync();

        _workers.Started.Count.ShouldBe(1);
        Handled().ShouldBe(["recheck of widget#7: review started"]);
    }

    [Fact]
    public async Task ALabelPutBackThatCannotBeReadIsAskedAgainAfterARecheckThatKeptTheLabel()
    {
        var gate = new TaskCompletionSource();
        _workers.Hold = gate.Task;
        Look();
        await WaitFor(() => _workers.Hold is null);

        // Taken off and put back while it runs, and the one read of the put-back fails.
        _github.Labels[7].Clear();
        Look();
        _github.Labels[7].TryAdd(PilotMarks.Recheck, 0);
        var reads = _github.PrReads["acme/widget#7"];
        _github.OnPullRequestRead = _ => throw new FlightException("gh is away");
        Look();
        await WaitFor(() => _github.PrReads["acme/widget#7"] == reads + 1);

        // The review does not start, so the recheck leaves the label on the PR.
        gate.SetException(new FlightException("no worker"));
        await _recheck.WhenIdleAsync();
        _github.OnPullRequestRead = null;
        _github.Labels[7].Keys.ShouldContain(PilotMarks.Recheck);

        reads = _github.PrReads["acme/widget#7"];
        await LookAsync();
        _github.PrReads["acme/widget#7"].ShouldBeGreaterThan(reads);
    }

    [Fact]
    public async Task ALabelSeenAgainAfterARecheckEndedRunsItOnceMore()
    {
        _github.Queue = GhAnswers.MergeQueue("queued", _head, 1);
        await LookAsync();
        Handled().ShouldBe(["recheck of widget#7: already queued"]);

        // Out of the queue, and a person puts the label back on the PR that was rechecked.
        _github.Queue = null;
        _github.Labels[7].TryAdd(PilotMarks.Recheck, 0);
        await LookAsync();

        _workers.Started.ShouldHaveSingleItem();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Reviewing]);
        Handled().Length.ShouldBe(2);
    }

    [Fact]
    public async Task ARepoTheWatchDidNotReadKeepsWhatTheRecheckKnewOfItsLabels()
    {
        // Read and labelled: PR 7's recheck keeps the label (a peer holds it), and is not tried at each look.
        _fleet.Peers.Add(new Peer("a.local:1") { Flights = [Flight("AA1", own: false)] });
        await LookAsync();
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Recheck]);
        _fleet.Peers.Clear();

        // A look with the repo's batch failed or rate-limited (not among the repos read): the label is not seen gone, so
        // seeing it again after is no new ask, and no recheck starts.
        _recheck.Looked([], []);
        await LookAsync();
        _workers.Started.ShouldBeEmpty();

        // Read again with the label gone, and put back: now it is a new ask.
        _github.Labels[7].Clear();
        await LookAsync();
        _github.Labels[7].TryAdd(PilotMarks.Recheck, 0);
        await LookAsync();
        _workers.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFlightsOwnPrReadWithTheLabelStartsTheRecheckAtOnceAndWithoutTheWatch()
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Pending;
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs) { Recheck = _recheck };

        await checks.LookAsync(Ct);
        await _recheck.WhenIdleAsync();

        Handled().ShouldBe([$"recheck of widget#7: nothing to do at {Short(_github.Pr.ShouldNotBeNull().Head)}: its checks are still running"]);
        _github.Labels[7].Keys.ShouldBe([PilotMarks.Passed]);
    }

    [Fact]
    public async Task AnIdleHourOfTheWatchWithTheRecheckListeningMakesFourSearchesAndNoLabelListing()
    {
        var time = new ManualClock(DateTimeOffset.Parse("2026-10-31T12:00:00Z"));
        var github = new FakeGitHub();
        github.PutPullRequests(WatchRead());
        // The watch reads only the repos pilot works in: this clone says it does with a PILOT.md.
        File.WriteAllText(Path.Combine(WidgetClone, RepoCatalog.MarkerFile), "rules");
        var catalogOptions = new NodeOptions(Path.Combine(_root, "node2.sock"), Path.Combine(_root, "data2"), MachinePrefix: "DU1", RepoRootsGiven: [Roots]);
        var catalog = new RepoCatalog(_state, catalogOptions);
        var watch = new PullRequestWatch(_state, catalog, github, time) { Interval = TimeSpan.FromMinutes(1), Idle = () => TimeSpan.FromMinutes(15) };
        var recheck = new PrRecheck(_state, github, _reviews, catalog, _legs, watch);
        var log = new StringWriter();
        recheck.Error = log;

        for (var i = 0; i < 4; i++)
        {
            await watch.RefreshAsync(Ct);
        }

        github.Searches.Count.ShouldBe(4);
        github.OpenPrCalls.ShouldBe(0);
        log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l.Contains("0 GitHub calls")).ShouldBe(4);
        await recheck.WhenIdleAsync();
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task AFlightsPrWhoseOnlyRedCheckIsThePilotReviewStatusIsNotSentBack()
    {
        // pilot #1897: the node's own status, left by a review answered without a commit, is no red CI.
        await PassedFlightAsync();
        _github.Summary = GhAnswers.ChecksWithStatus(("fail", PilotMarks.StatusContext), ("pass", "build"));
        var code = _state.Flights().Single().Code;

        await LookAsync();

        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        _state.Legs(code).ShouldAllBe(l => l.GoArounds == 0 && l.State == LegState.Done);
        Handled().ShouldHaveSingleItem().ShouldContain("nothing to do");
        _state.Cards().ShouldNotContain(c => c.Kind == "pr-checks-failed");
        _github.Reruns.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFlightsPrWithACiCheckRedBesideThePilotReviewStatusIsSentBackAndNamesTheCiCheck()
    {
        // The other half of the one above: a CI check failing beside the node's own status still sends the PR back.
        await PassedFlightAsync();
        _github.Summary = GhAnswers.ChecksWithStatus(("fail", PilotMarks.StatusContext), ("fail", "build (linux)"));
        _github.Summary.ShouldNotBeNull().FailedName.ShouldBe("build (linux)");
        var code = _state.Flights().Single().Code;

        await LookAsync();

        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        Handled().ShouldHaveSingleItem().ShouldContain("sent back as changes");
        await Launched(() => _state.Legs(code).All(l => l.State == LegState.Flying), "the node's round did not start");
    }
}
