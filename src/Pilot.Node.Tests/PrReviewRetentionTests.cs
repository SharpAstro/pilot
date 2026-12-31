using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2280: closed PR reviews older than forget-ended-after leave the live state through journaled events and are kept on disk, where each is found by its PR; one that
/// something may still act on stays, and one whose PR is open again comes back. In memory against a fixed clock: no process, no wall-clock wait.
/// </summary>
public sealed class PrReviewRetentionTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Repo = "acme/widget";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(3);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2rr-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly MemoryJournal _journal = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // Keeps every event in order, as a journal does, so the test can replay them and feed a mirror.
    private sealed class MemoryJournal : INodeJournal
    {
        public List<NodeEvent> Deltas { get; } = [];

        public SnapshotEvent? Snapshot { get; set; }

        public NodeHistory Load() => new("stream", Snapshot, [.. Deltas]);

        public void Append(NodeEvent nodeEvent, ReadOnlyMemory<byte> json)
        {
            if (nodeEvent is not SnapshotEvent)
            {
                Deltas.Add(nodeEvent);
            }
        }
    }

    private NodeState Open(INodeJournal journal, IPrReviewRecords? records = null) =>
        new(journal, new FixedTime(Now)) { PrReviewRecords = records ?? new PrReviewRecords(_root), CardRecords = new CardRecords(_root) };

    private static PrReviewRetentionSweep Sweep(NodeState state) => new(state, new FixedTime(Now)) { Pause = TimeSpan.Zero, After = () => Window };

    private PrReviewRow Closed(int number, DateTimeOffset closed, string repo = Repo) => new()
    {
        Repo = repo, Number = number, Url = $"https://github.com/{repo}/pull/{number}", Base = "main", Head = $"{number:x8}".PadRight(40, '0'), ClonePath = Path.Combine(_root, "widget"),
        Worktree = Path.Combine(_root, "widget", ".claude", "worktrees", $"review-widget-{number}"), Reviewer = $"de1-review-widget-{number}", State = PrReviewState.Closed,
        Verdict = "changes", Report = "Two things.", StartedAt = closed.AddHours(-1), FinishedAt = closed.AddMinutes(-10), ClosedAt = closed,
        Rounds = [new ReviewRound { Round = 1, Head = new string('1', 40), Verdict = ReviewState.Changes, Findings = "## Blocking\n- README.md:1 the first point" }],
    };

    // The PR watch read these repos just now, and these PRs are the open ones.
    private static PullRequestsRow Read(string[] repos, params int[] open) => new()
    {
        ReadAt = Now, RepoReads = [.. repos.Select(r => new PullRequestRepoRead(r, Now.AddMinutes(-1), "DE1"))],
        PullRequests = [.. open.Select(n => new PullRequestRow { Repo = Repo, Number = n, Title = "t", Url = $"https://github.com/{Repo}/pull/{n}", Kind = PullRequestKind.Ready, Label = "Ready" })],
    };

    [Fact]
    public async Task ThousandsOfClosedReviewsLeaveInBatchesAndEachIsStillFoundByItsPr()
    {
        const int count = 6_000;
        string[] repos = ["acme/widget", "acme/gadget", "acme/quiet"];
        var state = Open(_journal, new MemoryPrReviewRecords());
        state.PutPullRequests(Read(repos));
        // Sixty days of them over two repos, and one review of a third long ago.
        var rows = Enumerable.Range(1, count).Select(i => Closed(i, Now.AddDays(-60) + (TimeSpan.FromDays(60) * i / count), repos[i % 2])).Append(Closed(1, Now.AddDays(-50), "acme/quiet")).ToArray();
        foreach (var row in rows)
        {
            state.PutPrReview(row);
        }
        var fed = _journal.Deltas.Count;
        var mirror = new NodeMirror();
        mirror.Apply(state.Snapshot());

        var removed = await Sweep(state).SweepAsync(Ct);
        (await Sweep(state).SweepAsync(Ct)).ShouldBe(0);

        // The window's, and the one review that keeps the third repo read.
        var expected = rows.Where(r => r.ClosedAt > Now - Window || r.Repo == "acme/quiet").Select(r => Verbs.PrTarget(r.Repo, r.Number)).Order().ToArray();
        expected.Length.ShouldBeInRange(300, 302);
        string[] Held(NodeState of) => [.. of.PrReviews().Select(r => Verbs.PrTarget(r.Repo, r.Number)).Order()];
        Held(state).ShouldBe(expected);
        removed.ShouldBe(rows.Length - expected.Length);
        PullRequestWatch.TrackedRepos([], state.PrReviews(), []).ShouldBe(repos, ignoreOrder: true);

        var events = _journal.Deltas.Skip(fed).OfType<PrReviewsRemovedEvent>().ToList();
        events.Count.ShouldBe((int)Math.Ceiling(removed / 300.0));
        rows.ShouldAllBe(r => state.FindPrReview(r.Repo, r.Number) == r);

        // A client drops them as the node does, and neither a replay nor a snapshot brings one back.
        foreach (var delta in _journal.Deltas.Skip(fed))
        {
            mirror.Apply(delta);
        }
        mirror.PrReviews.Keys.Order().ToArray().ShouldBe(expected);
        Held(Open(_journal)).ShouldBe(expected);
        Held(Open(new MemoryJournal { Snapshot = state.Snapshot() })).ShouldBe(expected);
    }

    public static TheoryData<string> Holds => ["the PR is open", "its repo was not read since", "a fixer", "a fixer that is due", "a claim", "a fixer's left folder", "a held fix", "a kept patch",
        "a second read", "an open card", "a running session", "its worktree is there", "the fixer's worktree is there", "it is not closed", "it closed within the window", "the setting is off"];

    [Theory]
    [MemberData(nameof(Holds))]
    public async Task AReviewSomethingMayStillActOnStays(string why)
    {
        var state = Open(_journal);
        var old = Closed(7, Now.AddDays(-10));
        var row = why switch
        {
            "a fixer" => old with { Fixer = "de1-fix-widget-7" },
            "a fixer that is due" => old with { FixerDue = true },
            "a claim" => old with { FixClaim = new FixClaim { Head = old.Head, By = "ada" } },
            "a fixer's left folder" => old with { FixLeftWorktree = "/somewhere" },
            "a held fix" => old with { FixHeldKey = "k" },
            "a kept patch" => old with { FixCarriedPatch = "/p.patch" },
            "a second read" => old with { DesignReads = 1 },
            "it is not closed" => old with { State = PrReviewState.Reviewed, ClosedAt = null },
            "it closed within the window" => old with { ClosedAt = Now - Window + TimeSpan.FromMinutes(1) },
            _ => old,
        };
        state.PutPrReview(row);
        // A newer one of the repo, so #7 is not kept for being the newest.
        state.PutPrReview(Closed(8, Now.AddHours(-1)));
        state.PutPullRequests(why switch
        {
            "the PR is open" => Read([Repo], 7),
            "its repo was not read since" => Read([Repo]) with { RepoReads = [new PullRequestRepoRead(Repo, Now.AddDays(-11), "DE1")] },
            _ => Read([Repo]),
        });
        if (why == "an open card")
        {
            state.RaiseCard(CardBin.ForYou, "pr-fix-ended", Verbs.PrTarget(Repo, 7), "a card about it");
        }
        if (why == "a running session")
        {
            state.PutSession(new SessionRow
            {
                Id = "abcd1234", SessionId = "abcd1234-0000", Name = "de1-fix-widget-7b", Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Worker, Pr = 7,
                ContextTokens = 0, ContextWindow = 1, State = SessionState.Idle, SpendWeighted = 0, StartedAt = Now.AddDays(-10),
            });
        }
        if (why is "its worktree is there" or "the fixer's worktree is there")
        {
            Directory.CreateDirectory(why == "its worktree is there" ? row.Worktree : PrReviews.OwnFixWorktreeOf(row));
        }

        var sweep = why == "the setting is off" ? new PrReviewRetentionSweep(state, new FixedTime(Now)) { After = () => null } : Sweep(state);
        (await sweep.SweepAsync(Ct)).ShouldBe(0, why);
        state.PrReviews().Length.ShouldBe(2, why);
    }

    [Fact]
    public async Task AReviewThatLeftIsReadFromDiskAndComesBackWhenItsPrIsOpenAgain()
    {
        var state = Open(_journal);
        var old = Closed(7, Now.AddDays(-10));
        state.PutPrReview(old);
        state.PutPrReview(Closed(8, Now.AddHours(-1)));
        state.PutPullRequests(Read([Repo]));
        (await Sweep(state).SweepAsync(Ct)).ShouldBe(1);

        state.PrReviews().Select(r => r.Number).ShouldBe([8]);
        var kept = state.FindPrReview("ACME/Widget", 7).ShouldNotBeNull();
        kept.Rounds.ShouldNotBeNull().ShouldHaveSingleItem().Findings.ShouldContain("the first point");
        state.FindPrReview(Repo, 9).ShouldBeNull();
        state.PrReviews().Select(r => r.Number).ShouldBe([8], "a read alone brings nothing back");

        state.PutPullRequests(Read([Repo], 7, 9));
        state.PrReviews().Select(r => r.Number).Order().ShouldBe([7, 8]);
        _journal.Deltas.OfType<PrReviewAddedEvent>().Last().Review.Number.ShouldBe(7);
        // Open, it stays; closed again, it leaves again.
        (await Sweep(state).SweepAsync(Ct)).ShouldBe(0);
        state.PutPullRequests(Read([Repo], 9));
        (await Sweep(state).SweepAsync(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task AChangeOfAReviewThatLeftBringsItBackChangedAndNeverOverANewerOne()
    {
        var state = Open(_journal);
        var old = Closed(7, Now.AddDays(-10));
        state.PutPrReview(old);
        state.PutPrReview(Closed(8, Now.AddHours(-1)));
        state.PutPullRequests(Read([Repo]));
        (await Sweep(state).SweepAsync(Ct)).ShouldBe(1);

        // Another review's row changes nothing, and brings nothing back.
        state.UpdatePrReview(old with { Head = new string('f', 40) }, r => r with { QueueNote = "no" }).ShouldBeNull();
        state.PrReviews().Length.ShouldBe(1);

        state.UpdatePrReview(old, r => r with { QueueNote = "merged" }).ShouldNotBeNull().QueueNote.ShouldBe("merged");
        state.FindPrReview(Repo, 7).ShouldNotBeNull().QueueNote.ShouldBe("merged", "the live row is read, not the file");
        _journal.Deltas[^1].ShouldBeOfType<PrReviewAddedEvent>();

        // A row that changed since it was listed is left where it is.
        var listed = state.DroppablePrReviews(Now - Window).ShouldHaveSingleItem();
        state.UpdatePrReview(listed, r => r with { QueueNote = "and again" });
        state.RemovePrReviews([listed], Now - Window).ShouldBe(0);
        state.FindPrReview(Repo, 7).ShouldNotBeNull().QueueNote.ShouldBe("and again");
    }

    [Fact]
    public void TheRecordsReadNothingForANameThatIsNoRepoAndSayWhichFileTheyCannotRead()
    {
        var error = new StringWriter();
        var records = new PrReviewRecords(_root) { Error = error };
        records.Save([Closed(7, Now)]);
        var file = Path.Combine(_root, "pr-reviews", "acme", "widget-7.json");
        File.Exists(file).ShouldBeTrue();
        records.Read("Acme/Widget", 7).ShouldNotBeNull().Number.ShouldBe(7);
        records.Read("../acme/widget", 7).ShouldBeNull();
        records.Read("acme/..", 7).ShouldBeNull();
        records.Read("widget", 7).ShouldBeNull();
        error.ToString().ShouldBeEmpty();

        File.WriteAllText(file, "{");
        records.Read(Repo, 7).ShouldBeNull();
        error.ToString().ShouldContain("acme/widget#7");
    }
}

/// <summary>#2280: a PR opened again after its review left the state is reviewed as the PR it was, by the node's own start of a review.</summary>
public sealed class ReopenedPrReviewTests : PrFixTestsBase
{
    [Fact]
    public async Task APrOpenedAgainAfterItsReviewLeftGoesOnFromItsOldRounds()
    {
        _state.PrReviewRecords = new PrReviewRecords(Path.Combine(_root, "data"));
        var closed = _clock.GetUtcNow().AddDays(-10);
        var before = new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = new string('1', 40), ClonePath = WidgetClone,
            Worktree = Path.Combine(_root, "gone"), Reviewer = "du1-review-widget-7", Author = "ada", State = PrReviewState.Closed, Verdict = "changes", StartedAt = closed.AddHours(-1), ClosedAt = closed,
            FixPushes = 1, Rounds = [new ReviewRound { Round = 1, Head = new string('1', 40), Verdict = ReviewState.Changes, Findings = "## Blocking\n- README.md:1 the old point" }],
        };
        _state.PutPrReview(before);
        _state.PutPrReview(before with { Number = 8, StartedAt = closed });
        _state.PutPullRequests(new PullRequestsRow { ReadAt = _clock.GetUtcNow(), RepoReads = [new PullRequestRepoRead("acme/widget", _clock.GetUtcNow(), "DU1")] });
        (await new PrReviewRetentionSweep(_state, _clock) { Pause = TimeSpan.Zero, After = () => TimeSpan.FromDays(3) }.SweepAsync(Ct)).ShouldBe(1);
        _state.PrReviews().Select(r => r.Number).ShouldBe([8]);

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        var again = _state.PrReviews().Single(r => r.Number == 7);
        again.State.ShouldBe(PrReviewState.Reviewing);
        again.Rounds.ShouldNotBeNull().ShouldHaveSingleItem().Findings.ShouldContain("the old point");
        again.FixPushes.ShouldBe(1);
        _workers.Started.ShouldHaveSingleItem().Brief.ShouldContain("the old point");
    }
}
