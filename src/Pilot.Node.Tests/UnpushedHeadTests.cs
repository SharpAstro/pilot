using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A plane holding commits not on origin's copy of its flight's branch is not what a rerun or a round is for (#1570): the rerun would run the
/// head GitHub holds, which lacks the fix, and a round would be sent over it. The node reruns nothing and sends nobody round by itself, and one
/// card says "the plane has N commits not pushed" and offers the push; a person's go-around still goes. All four paths (the PR sweep's rerun, the
/// investigation hold's CI release, the rerun-checks verb and the go-around), on the in-memory git and the fake GitHub.
/// </summary>
public sealed class UnpushedHeadTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string Words = "TIA72: the plane has 1 commit not pushed";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2uh-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-12-01T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly SeededRepos _repos;
    private readonly NodeState _state;
    private readonly NodeOptions _options;
    private readonly FakeGitHub _github = new();
    private readonly FailureAlerts _alerts;
    private readonly LegCommander _legs;
    private readonly CountingGit _git;
    private readonly PrChecks _checks;

    public UnpushedHeadTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        _state = new NodeState(new InMemoryJournal(), _time);
        var failures = new FailureInvestigations(_state, _github, new FailureLedger(), _time)
        {
            CreateFlight = (command, _) => Task.FromResult(FakeCreate.Flight(_state, command, "TIA901")),
        };
        _alerts = new FailureAlerts(_state, _github, failures, _time);
        var planes = _repos.Planes();
        var workers = new FakeWorkers();
        var flights = new FlightCommander(_state, planes, _time, workers, _github);
        _legs = new LegCommander(_state, workers, new FakeChecks(), _github, _git = new CountingGit(_repos.Git), planes, flights,
            _options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), _time)
        {
            Alerts = _alerts,
        };
        _alerts.Legs = _legs;
        _checks = new PrChecks(_state, _github, _time, flights, _legs) { RerunFirst = true, Investigations = failures, Alerts = _alerts };
    }

    public void Dispose() => _repos.Dispose();

    private string Repo => Path.Combine(_root, "tianwen");

    private static string Branch(string code) => $"flight/{code.ToLowerInvariant()}";

    private string Plane(string code) => Path.Combine(Repo, ".claude", "worktrees", code);

    // The flight's plane, its branch pushed once; with unpushed a commit on top that origin lacks.
    private void MakePlane(string code, bool unpushed)
    {
        _repos.Run(Repo, "worktree", "add", "-q", "-b", Branch(code), Plane(code));
        _repos.Run(Plane(code), "push", "-q", "-u", "origin", Branch(code));
        if (unpushed)
        {
            CommitFix(code);
        }
    }

    private void CommitFix(string code)
    {
        File.WriteAllText(Path.Combine(Plane(code), "fix.txt"), "the fix\n");
        _repos.Run(Plane(code), "add", ".");
        _repos.Run(Plane(code), "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the fix");
    }

    private void PushPlane(string code) => _repos.Run(Plane(code), "push", "-q", "origin", Branch(code));

    private void Flight(string code, int pr, LegState leg, string[]? armed = null, bool passed = false)
    {
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = "tianwen", RepoPath = Repo, Issue = int.Parse(code[3..], System.Globalization.CultureInfo.InvariantCulture), Branch = Branch(code),
            Worktree = Plane(code), Base = "origin/main", State = FlightState.Flying, CreatedAt = _time.GetUtcNow(),
            PullRequest = pr, PullRequestUrl = $"https://github.com/x/tianwen/pull/{pr}", MergeWhenGreen = armed,
            Review = passed ? new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", StartedAt = _time.GetUtcNow() } : null,
        });
        _state.PutLeg(new LegRow { Flight = code, Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = leg, Check = "dotnet test" });
        _github.PrOf[Branch(code)] = GhAnswers.PullRequestByBranch(number: pr, head: PrHead, url: $"https://github.com/x/tianwen/pull/{pr}");
        _github.Pr = GhAnswers.PullRequestByBranch(number: pr, head: PrHead, url: $"https://github.com/x/tianwen/pull/{pr}");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", $"https://github.com/x/tianwen/actions/runs/{pr}");
        _github.Merge = GhAnswers.MergeState(MergeKinds.Blocked, 1, 2, failedName: "build");
    }

    // A flight whose merge the node armed by its own rules, at a head whose checks fail on a test the PR does not touch.
    private void CiFlight(string code, int pr)
    {
        Flight(code, pr, LegState.Done, armed: [PrHead, "squash", LegCommander.ArmedByRules]);
        const string test = "Pilot.Node.Tests.NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing";
        _github.PrFiles[pr] = ["src/Pilot.Node/Flights/PrChecks.cs"];
        var log = $"  Failed {test} [10 s]\n  Error Message:\n   Shouldly.ShouldAssertException : (503) should be (409)\n  Stack Trace:\n     at {test}() in /_/src/Pilot.Node.Tests/NodePlanetaryTests.cs:line 88";
        _github.FailedRuns[(pr, false)] = new FailedRun(pr, $"https://github.com/x/tianwen/actions/runs/{pr}", ["build"], log);
        _github.BaseAnswer = new BaseRun(1, false, log);
    }

    private CardSettler HoldPushCards()
    {
        var reviews = new PrReviews(_state, new FakeWorkers(), _github, _repos.Git, _repos.Planes(), new RepoCatalog(_state, _options), _options, _time);
        _state.Retries = new CardRetries(_state, reviews) { Legs = () => _legs };
        return new CardSettler(_state, new StaleCards(_state, _github), new CardFacts(_state, _github, () => []), _time);
    }

    [Fact]
    public async Task AnUnpushedCardIsShownOnlyOnceASweepHasReadGitAgain()
    {
        var settler = HoldPushCards();
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);

        await _legs.UnpushedHeadAsync(_state.Flights().Single(), Ct);
        await settler.LookAsync(slow: false, Ct);
        Cards().ShouldHaveSingleItem().Held.ShouldNotBeNull().Why.ShouldBe(CardRetries.ReadAgain);

        await _legs.AdvanceAllAsync(Ct);
        await settler.LookAsync(slow: false, Ct);

        var shown = Cards().ShouldHaveSingleItem();
        shown.Held.ShouldBeNull();
        shown.Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task AnUnpushedCardWhoseCommitsArePushedBeforeItIsShownClosesWithOneHandledLine()
    {
        var settler = HoldPushCards();
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);
        await _legs.UnpushedHeadAsync(_state.Flights().Single(), Ct);
        var card = Cards().ShouldHaveSingleItem();

        PushPlane("TIA72");
        await _legs.AdvanceAllAsync(Ct);
        await settler.LookAsync(slow: false, Ct);

        Cards().ShouldBeEmpty();
        _state.FindCard(card.Id).ShouldNotBeNull().Outcome.ShouldBe("pushed");
        _state.Cards().Where(c => c.Kind == StaleCards.HandledKind).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(card.Id);
    }

    private CardRow[] Cards() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.UnpushedHeadKind)];

    private Task<CommandResult> As(string who, string verb, string target, params string[] args) =>
        _legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct);

    [Fact]
    public async Task ThePrSweepRerunsNothingOnAnUnpushedPlaneAndRaisesTheCardOnceThenRerunsOncePushed()
    {
        MakePlane("TIA72", unpushed: true);
        CiFlight("TIA72", 72);

        await _checks.LookAsync(Ct);
        await _checks.LookAsync(Ct);

        _github.Reruns.ShouldBeEmpty();
        // The leg is not sent round for it, and nothing is marked as retried.
        _state.Legs("TIA72").Single().GoArounds.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == FailureAlerts.RetriedKind || c.Kind == "checks-rerun");
        var card = Cards().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegCommander.UnpushedHeadKind);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldBe(Words);
        card.Detail.ShouldNotBeNull().ShouldContain("the fix");
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.OpenPr);
        CardSummaries.Usable(card.Summary.ShouldNotBeNull()).ShouldBeTrue();

        PushPlane("TIA72");
        await _checks.LookAsync(Ct);

        _github.Reruns.ShouldBe([72]);
        Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task ThePrSweepRerunsAsBeforeWhenThePlaneIsEqualToOrigin()
    {
        MakePlane("TIA72", unpushed: false);
        CiFlight("TIA72", 72);

        await _checks.LookAsync(Ct);

        _github.Reruns.ShouldBe([72]);
        Cards().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheInvestigationHoldsCiReleaseRerunsOnlyWhenThePlaneIsPushed(bool unpushed)
    {
        // Two flights fail the same test: the second puts the tower on alert and holds both (their planes pushed then); the investigation lands.
        MakePlane("TIA74", unpushed: false);
        CiFlight("TIA74", 74);
        await _checks.LookAsync(Ct);
        MakePlane("TIA75", unpushed: false);
        CiFlight("TIA75", 75);
        await _checks.LookAsync(Ct);
        _alerts.HoldOf("TIA74").ShouldNotBeNull().Where.ShouldBe(FailureWhere.Ci);
        _alerts.HoldOf("TIA75").ShouldNotBeNull();
        _github.Reruns.Clear();
        if (unpushed)
        {
            CommitFix("TIA74");
            CommitFix("TIA75");
        }

        _state.PutFlight(new FlightRow
        {
            Code = "TIA901", Repo = "tianwen", RepoPath = Repo, Issue = 1, Branch = Branch("TIA901"), Worktree = Path.Combine(_root, "plane-901"), Base = "origin/main",
            State = FlightState.Landed, CreatedAt = _time.GetUtcNow(),
        });
        await _checks.LookAsync(Ct);

        if (unpushed)
        {
            _github.Reruns.ShouldBeEmpty();
            Cards().Select(c => c.Title).ShouldBe(["TIA74: the plane has 1 commit not pushed", "TIA75: the plane has 1 commit not pushed"], ignoreOrder: true);
        }
        else
        {
            _github.Reruns.ShouldBe([74, 75], ignoreOrder: true);
            Cards().ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task TheRerunChecksVerbRerunsNothingAndRaisesTheCardNamingTheCountThenRerunsOncePushed()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);
        var target = Verbs.FlightTarget("TIA72");

        var refused = await As("gui", Verbs.RerunChecks, target, PrHead);

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain(Words);
        _github.Reruns.ShouldBeEmpty();
        var card = Cards().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegCommander.UnpushedHeadKind);
        card.Title.ShouldBe(Words);

        // Asked again at the same plane head: still nothing run and no second card.
        (await As("gui", Verbs.RerunChecks, target, PrHead)).Ok.ShouldBeFalse();
        Cards().ShouldHaveSingleItem();

        PushPlane("TIA72");
        await As("gui", Verbs.RerunChecks, target, PrHead);

        _github.Reruns.ShouldBe([72]);
        Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheRerunChecksVerbRerunsAsBeforeWhenThePlaneIsEqualToOrigin()
    {
        MakePlane("TIA72", unpushed: false);
        Flight("TIA72", 72, LegState.Done, passed: true);

        await As("gui", Verbs.RerunChecks, Verbs.FlightTarget("TIA72"), PrHead);

        _github.Reruns.ShouldBe([72]);
        Cards().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("du1-watchtower")]
    [InlineData("node")]
    public async Task ARoundTheNodeOrTheWatchtowerSendsOverAnUnpushedPlaneIsRefusedWithTheCardsWordsOnceAPlaneHead(string who)
    {
        MakePlane("TIA72", unpushed: true);
        // Every leg done: the push the card offers can run, so the round waits for it.
        Flight("TIA72", 72, LegState.Done, passed: true);
        var target = Verbs.LegTarget("TIA72", "a");
        // A done leg goes round from a merge card offering it (a review asking for changes is a round that works in the plane, and is not refused).
        _state.RaiseCard(CardBin.ForYou, LegCommander.MergeFailed, Verbs.FlightTarget("TIA72"), "TIA72: checks failed", "build failed",
            [new CardChoice { Label = "Go around", Verb = Verbs.GoAround, Target = target }], summary: "The checks of TIA72 failed, so its leg can go around to fix them.");

        var refused = await As(who, Verbs.GoAround, target, "the check failed");
        var again = await As(who, Verbs.GoAround, target, "the check failed");

        refused.Error.ShouldNotBeNull().ShouldContain(Words);
        again.Error.ShouldNotBeNull().ShouldContain(Words);
        _state.Legs("TIA72").Single().State.ShouldBe(LegState.Done);
        _state.Legs("TIA72").Single().GoArounds.ShouldBe(0);
        // One card of the kind for the plane head, naming the count, however many rounds were refused.
        _state.Cards().Where(c => c.Kind == LegCommander.UnpushedHeadKind).ShouldHaveSingleItem().Title.ShouldBe(Words);
    }

    [Fact]
    public async Task TheWatchtowersRoundOfAFailedLegWithUnpushedCommitsStillGoes()
    {
        // A failed leg always holds commits and cannot push: refusing its round would be a silent derail.
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Failed);

        var went = await As("du1-watchtower", Verbs.GoAround, Verbs.LegTarget("TIA72", "a"), "the check failed");

        went.Error.ShouldBeNull();
        _state.Legs("TIA72").Single().GoArounds.ShouldBe(1);
        Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task APersonsGoAroundOverAnUnpushedPlaneStillGoes()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Failed);

        var went = await As("gui", Verbs.GoAround, Verbs.LegTarget("TIA72", "a"), "the check failed");

        went.Error.ShouldBeNull();
        _state.Legs("TIA72").Single().GoArounds.ShouldBe(1);
    }

    [Fact]
    public async Task TheNodesPushClosesTheCardWithNoLaterSweep()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);
        var target = Verbs.FlightTarget("TIA72");
        (await As("gui", Verbs.RerunChecks, target, PrHead)).Ok.ShouldBeFalse();
        Cards().ShouldHaveSingleItem();

        // The card's own offer: the node pushes the branch, and that alone closes the card (no UnpushedHeadAsync call follows).
        var pushed = await As("gui", Verbs.OpenPr, target);

        pushed.Error.ShouldBeNull();
        _git.Pushes.ShouldBe(1);
        Cards().ShouldBeEmpty();
    }

    private CardRow[] Rings() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == StopGate.UnpushedKind)];

    private void RingAbout(string target) =>
        _state.RaiseCard(CardBin.Ring, StopGate.UnpushedKind, target, "a session stopped with 1 commit not on origin", "told once");

    [Fact]
    public async Task AStoppedUnpushedCardAboutALegClosesWhenTheNodesOpenPrPushes()
    {
        MakePlane("COD127", unpushed: true);
        Flight("COD127", 127, LegState.Done, passed: true);
        RingAbout(Verbs.LegTarget("COD127", "a"));
        Rings().ShouldHaveSingleItem();

        (await As("gui", Verbs.OpenPr, Verbs.FlightTarget("COD127"))).Error.ShouldBeNull();

        _git.Pushes.ShouldBe(1);
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task AHandPushClosesTheRingAtTheNextSweepAndAnUnpushedCommitKeepsIt()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);
        RingAbout(Verbs.FlightTarget("TIA72"));

        await _legs.AdvanceAllAsync(Ct);
        Rings().ShouldHaveSingleItem();

        PushPlane("TIA72");
        _time.Advance(TimeSpan.FromSeconds(40));
        CommitFix2("TIA72");
        await _legs.AdvanceAllAsync(Ct);
        Rings().ShouldHaveSingleItem();

        PushPlane("TIA72");
        _time.Advance(TimeSpan.FromSeconds(40));
        await _legs.AdvanceAllAsync(Ct);
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ALandedFlightsAndAGonePlanesRingCloseAtTheSweep()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);
        _state.PutFlight(_state.Flights().Single(f => f.Code == "TIA72") with { State = FlightState.Landed });
        RingAbout(Verbs.FlightTarget("TIA72"));
        Flight("TIA73", 73, LegState.Done, passed: true);
        RingAbout(Verbs.LegTarget("TIA73", "a"));

        await _legs.AdvanceAllAsync(Ct);

        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASweepWithNoStoppedUnpushedCardRunsNoFetch()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);

        await _legs.AdvanceAllAsync(Ct);

        _git.Fetches.ShouldBe(0);
    }

    private void CommitFix2(string code)
    {
        File.WriteAllText(Path.Combine(Plane(code), "fix2.txt"), "more\n");
        _repos.Run(Plane(code), "add", ".");
        _repos.Run(Plane(code), "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "more");
    }

    [Fact]
    public async Task ASecondSweepInsideTheGraceFetchesNothingAndOneAfterItOrOnANewHeadFetchesAgain()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Done, passed: true);
        var flight = _state.Flights().Single(f => f.Code == "TIA72");

        await _legs.UnpushedHeadAsync(flight, Ct);
        _git.Fetches.ShouldBe(1);
        _time.Advance(TimeSpan.FromSeconds(10));
        await _legs.UnpushedHeadAsync(flight, Ct);
        _git.Fetches.ShouldBe(1);

        _time.Advance(TimeSpan.FromSeconds(25));
        await _legs.UnpushedHeadAsync(flight, Ct);
        _git.Fetches.ShouldBe(2);

        File.WriteAllText(Path.Combine(Plane("TIA72"), "fix2.txt"), "more\n");
        _repos.Run(Plane("TIA72"), "add", ".");
        _repos.Run(Plane("TIA72"), "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "more");
        await _legs.UnpushedHeadAsync(flight, Ct);
        _git.Fetches.ShouldBe(3);
    }

    [Fact]
    public async Task APlaneWithAFlyingLegAndAnUnpushedCommitIsRefusedWithTheWordsAndNoCard()
    {
        MakePlane("TIA72", unpushed: true);
        Flight("TIA72", 72, LegState.Flying);
        var flight = _state.Flights().Single(f => f.Code == "TIA72");

        (await _legs.UnpushedHeadAsync(flight, Ct)).ShouldBe(Words);

        Cards().ShouldBeEmpty();
    }

    private sealed class CountingGit(IGit inner) : IGit
    {
        public int Fetches { get; private set; }

        public int Pushes { get; private set; }

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            Fetches += args[0] == "fetch" ? 1 : 0;
            Pushes += args[0] == "push" ? 1 : 0;
            return inner.RunAsync(args, cwd, cancellationToken);
        }
    }

    [Fact]
    public async Task ARoundTheWatchtowerSendsGoesWhenThePlaneIsEqualToOrigin()
    {
        MakePlane("TIA72", unpushed: false);
        Flight("TIA72", 72, LegState.Failed);

        var went = await As("du1-watchtower", Verbs.GoAround, Verbs.LegTarget("TIA72", "a"), "the check failed");

        went.Error.ShouldBeNull();
        _state.Legs("TIA72").Single().GoArounds.ShouldBe(1);
        Cards().ShouldBeEmpty();
    }
}
