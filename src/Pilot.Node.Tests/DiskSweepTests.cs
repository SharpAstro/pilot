using System.Security.AccessControl;
using System.Security.Principal;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The disk sweep (pilot #711): job scratch of landed flights and of old jobs, and old probe outputs.</summary>
public sealed class DiskSweepTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 4, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2ds-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state;
    private readonly ManualTime _time = new(Start);
    private readonly DiskSweep _sweep;

    public DiskSweepTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        Directory.CreateDirectory(Jobs);
        Directory.CreateDirectory(Temp);
        _sweep = new DiskSweep(Jobs, Temp, _state, _time) { ScratchDays = () => 2 };
    }

    private string Jobs => Path.Combine(_root, "jobs");

    private string Temp => Path.Combine(_root, "temp");

    public void Dispose() => RemovalQueue.TryDelete(_root, out _);

    // A job folder with a state.json, a timeline and a tmp folder holding a file, all last written <paramref name="age"/> ago.
    private string Job(string id, TimeSpan age)
    {
        var job = Path.Combine(Jobs, id);
        var tmp = Path.Combine(job, "tmp");
        Directory.CreateDirectory(tmp);
        File.WriteAllText(Path.Combine(job, "state.json"), "{}");
        File.WriteAllText(Path.Combine(job, "timeline.jsonl"), "");
        File.WriteAllBytes(Path.Combine(tmp, "scratch.bin"), new byte[1000]);
        Age(tmp, age);
        return job;
    }

    private void Age(string folder, TimeSpan age)
    {
        var when = (Start - age).UtcDateTime;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
        {
            File.SetLastWriteTimeUtc(file, when);
        }
        foreach (var dir in Directory.EnumerateDirectories(folder, "*", SearchOption.AllDirectories).Append(folder))
        {
            Directory.SetLastWriteTimeUtc(dir, when);
        }
    }

    private void Session(string id, string? flight, SessionState state) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "s-" + id, Kind = SessionKind.Background, Cwd = "/x",
        Role = SessionRole.Worker, Flight = flight, ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Start,
    });

    [Fact]
    public void TheSweepDeletesTheTokenConfigsOfASessionWithNoRowLeftAndKeepsTheOthers()
    {
        var folder = Path.Combine(_root, "mcp-sessions");
        Directory.CreateDirectory(folder);
        foreach (var file in new[] { "s-aaaaaaaa-mcp.json", "s-aaaaaaaa-mcp-pilot.json", "s-gone-mcp.json", "s-gone-mcp-buddy.json" })
        {
            File.WriteAllText(Path.Combine(folder, file), "{}");
            File.SetLastWriteTimeUtc(Path.Combine(folder, file), (Start - TimeSpan.FromHours(3)).UtcDateTime);
        }
        // A config written a moment ago has no row yet (WithMcp writes it before the tracker lists the session): it stays.
        File.WriteAllText(Path.Combine(folder, "s-fresh-mcp.json"), "{}");
        File.SetLastWriteTimeUtc(Path.Combine(folder, "s-fresh-mcp.json"), (Start - TimeSpan.FromMinutes(1)).UtcDateTime);
        Session("aaaaaaaa", "PIL1", SessionState.Idle);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { McpSessionsFolder = folder };

        sweep.PruneMcpConfigs(_state.Sessions()).ShouldBe(2);

        Directory.EnumerateFiles(folder).Select(Path.GetFileName).Order().ShouldBe(["s-aaaaaaaa-mcp-pilot.json", "s-aaaaaaaa-mcp.json", "s-fresh-mcp.json"]);
    }

    [Fact]
    public async Task TheSweepDropsTheEndpointsKeptRowsOfSessionNamesWithNoRowLeft()
    {
        Session("aaaaaaaa", "PIL1", SessionState.Idle);
        IReadOnlySet<string>? kept = null;
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { PruneMcpStreams = names => { kept = names; return 0; } };

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        kept.ShouldBe(["s-aaaaaaaa"], ignoreOrder: true);
        var store = new McpStreamStore(_root);
        store.SetVersion("s-aaaaaaaa", "1");
        store.SetVersion("s-gone", "1");
        store.Prune(new HashSet<string> { "s-aaaaaaaa" }).ShouldBe(1);
        store.Version("s-gone").ShouldBeNull();
        store.Version("s-aaaaaaaa").ShouldBe("1");
        new McpStreamStore(_root).Version("s-gone").ShouldBeNull();
    }

    [Fact]
    public void ARestoredConfigIsWrittenAtTheRecordedPathOnlyWhenItIsMissing()
    {
        var path = Path.Combine(_root, "mcp-sessions", "s-gone-mcp.json");
        var entry = new McpHttpEntry("http://127.0.0.1:1/mcp", "s-gone", "tok");

        SessionMcpConfig.Restore(path, "pilot", null, _root, http: entry).ShouldBeTrue();
        var first = File.ReadAllText(path);
        first.ShouldContain("Bearer tok");
        File.WriteAllText(path, "kept");

        SessionMcpConfig.Restore(path, "pilot", null, _root, http: entry).ShouldBeTrue();
        File.ReadAllText(path).ShouldBe("kept");
    }

    private void Flight(string code, FlightState state) => _state.PutFlight(new FlightRow
    {
        Code = code, Repo = "pilot", Issue = 1, Title = "t", RepoPath = "/r", Branch = "b", Worktree = "/w", Base = "origin/main",
        State = state, CreatedAt = DateTimeOffset.UnixEpoch,
    });

    private string Probe(string name, TimeSpan age)
    {
        var folder = Path.Combine(Temp, name);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "out.png"), new byte[500]);
        Age(folder, age);
        return folder;
    }

    [Fact]
    public async Task ALandedFlightsEndedSessionLosesItsTmpAtOnceButKeepsItsStateJson()
    {
        Flight("PIL1", FlightState.Landed);
        Session("aaaaaaaa", "PIL1", SessionState.Ended);
        var job = Job("aaaaaaaa", TimeSpan.FromMinutes(5));

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(job, "tmp")).ShouldBeFalse();
        File.Exists(Path.Combine(job, "state.json")).ShouldBeTrue();
        File.Exists(Path.Combine(job, "timeline.jsonl")).ShouldBeTrue();
    }

    [Fact]
    public async Task ALiveSessionsTmpAndAFlightStillInTheAirKeepTheirScratch()
    {
        Flight("PIL1", FlightState.Landed);
        Flight("PIL2", FlightState.Flying);
        Session("bbbbbbbb", "PIL1", SessionState.Working);
        Session("cccccccc", "PIL2", SessionState.Ended);
        var live = Job("bbbbbbbb", TimeSpan.FromDays(10));
        var flying = Job("cccccccc", TimeSpan.FromMinutes(5));

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(live, "tmp")).ShouldBeTrue();
        Directory.Exists(Path.Combine(flying, "tmp")).ShouldBeTrue();
    }

    [Fact]
    public async Task ScratchOlderThanTheSettingGoesAndYoungerStays()
    {
        var old = Job("dddddddd", TimeSpan.FromDays(3));
        var young = Job("eeeeeeee", TimeSpan.FromDays(1));
        // One fresh file keeps a folder whose other files are old.
        var mixed = Job("ffffffff", TimeSpan.FromDays(5));
        File.WriteAllText(Path.Combine(mixed, "tmp", "fresh.txt"), "x");
        File.SetLastWriteTimeUtc(Path.Combine(mixed, "tmp", "fresh.txt"), (Start - TimeSpan.FromHours(1)).UtcDateTime);

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(old, "tmp")).ShouldBeFalse();
        File.Exists(Path.Combine(old, "state.json")).ShouldBeTrue();
        Directory.Exists(Path.Combine(young, "tmp")).ShouldBeTrue();
        Directory.Exists(Path.Combine(mixed, "tmp")).ShouldBeTrue();
    }

    [Fact]
    public async Task ProbeOutputsOlderThanADayGoAndAFreshOneAndOtherTempFoldersStay()
    {
        var old = Probe("p2o-old", TimeSpan.FromDays(2));
        var fresh = Probe("p2o-fresh", TimeSpan.FromHours(2));
        var other = Probe("unrelated-old", TimeSpan.FromDays(9));

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(old).ShouldBeFalse();
        Directory.Exists(fresh).ShouldBeTrue();
        Directory.Exists(other).ShouldBeTrue();
    }

    [Fact]
    public async Task ASweepThatFreedSomethingRaisesOneHandledLineNamingTheCountsAndTheUniqueBytes()
    {
        Job("11111111", TimeSpan.FromDays(4));
        Job("22222222", TimeSpan.FromDays(4));
        Probe("p2o-old", TimeSpan.FromDays(2));

        var (scratch, probes, bytes) = await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        (scratch, probes, bytes).ShouldBe((2, 1, 2500));
        var card = _state.Cards().Single(c => c.Kind == "disk-swept");
        card.Bin.ShouldBe(CardBin.Handled);
        card.Detail.ShouldNotBeNull().ShouldContain("2 job scratch folders");
        card.Detail.ShouldNotBeNull().ShouldContain("1 p2o-* probe folders");
        card.Title.ShouldContain("2.4 KB");

        // A second sweep has nothing left to free and says nothing.
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);
        _state.Cards().Count(c => c.Kind == "disk-swept").ShouldBe(1);
    }

    // ---- hand-made worktrees, landed planes and the disk ring ----

    private string Repo => Path.Combine(_root, "repo");

    private string Wt(string name) => Path.Combine(Repo, ".claude", "worktrees", name);

    private sealed class ScriptedGit : IGit
    {
        public List<string> Listed { get; } = [];

        public HashSet<string> Dirty { get; } = new(StringComparer.OrdinalIgnoreCase);

        public HashSet<string> Throws { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string Main { get; init; } = "";

        public Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (args[0] == "worktree" && args[1] == "list")
            {
                var text = $"worktree {Main}\nbranch refs/heads/main\n\n" + string.Concat(Listed.Select(p => $"worktree {p}\nbranch refs/heads/b-{Path.GetFileName(p)}\n\n"));
                return Task.FromResult(new GitRun(0, text, ""));
            }
            if (Throws.Contains(cwd))
            {
                throw new InvalidOperationException("git blew up");
            }
            if (args[0] == "status")
            {
                return Task.FromResult(new GitRun(0, Dirty.Contains(cwd) ? " M file.cs\n" : "", ""));
            }
            if (args[0] == "worktree" && args[1] == "remove")
            {
                var path = args[^1];
                Listed.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
                Directory.Delete(path, true);
            }
            return Task.FromResult(new GitRun(0, "", ""));
        }
    }

    private (DiskSweep Sweep, ScriptedGit Git, FakeGitHub GitHub) WorktreeSweep(string prState = "MERGED")
    {
        Directory.CreateDirectory(Repo);
        var git = new ScriptedGit { Main = Repo };
        var github = new FakeGitHub { Pr = GhAnswers.PullRequestByBranch(state: prState.ToLowerInvariant(), number: 7, head: "sha", url: "https://example.invalid/pr/7") };
        var sweep = new DiskSweep(Jobs, Temp, _state, _time)
        {
            ScratchDays = () => 2, Planes = new Planes(git), GitHub = github, Repos = () => [Repo],
            FreeSpace = _ => (500L << 30, 1000L << 30, "D:"),
        };
        return (sweep, git, github);
    }

    private string MakeWt(ScriptedGit git, string name, bool create = true)
    {
        var path = Wt(name);
        if (create)
        {
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path, "a.bin"), new byte[300]);
        }
        git.Listed.Add(path);
        return path;
    }

    [Fact]
    public async Task AHandMadeWorktreeWhosePrMergedAndIsCleanIsRemovedWithAHandledLine()
    {
        var (sweep, git, _) = WorktreeSweep();
        var path = MakeWt(git, "hand");

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(path).ShouldBeFalse();
        var card = _state.Cards().Single(c => c.Kind == DiskSweep.WorktreeRemovedKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Title.ShouldContain("hand");
        card.Title.ShouldContain("#7");
    }

    [Fact]
    public async Task AClosedPrsCleanWorktreeGoesToo()
    {
        var (sweep, git, _) = WorktreeSweep("CLOSED");
        var path = MakeWt(git, "gone");

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(path).ShouldBeFalse();
    }

    [Fact]
    public async Task ADirtyHandMadeWorktreeIsKeptWithOneHandledLineAndNoSecondOnTheNextSweep()
    {
        var (sweep, git, _) = WorktreeSweep();
        var path = MakeWt(git, "dirty");
        git.Dirty.Add(path);

        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(path).ShouldBeTrue();
        var card = _state.Cards().Single(c => c.Kind == DiskSweep.WorktreeDirtyKind);
        // A Handled line (#797): nothing to press, so no For-you card whose only button would say the panel's Dismiss again.
        card.Bin.ShouldBe(CardBin.Handled);
        card.Subject.ShouldBe(path);
        card.Title.ShouldStartWith("Kept worktree ");
        card.Detail.ShouldNotBeNull().ShouldContain("Commit or discard them by hand");
        card.Choices.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWorktreeWithAnOpenPrOrNoPrIsLeft()
    {
        var (sweep, git, github) = WorktreeSweep();
        var open = MakeWt(git, "open");
        var none = MakeWt(git, "none");
        github.PrOf["b-open"] = GhAnswers.PullRequestByBranch(number: 8, head: "sha", url: "https://example.invalid/pr/8");
        // "b-none" has no PR scripted: a branch absent from PrOf falls back to Pr, which is null below.
        github.Pr = null;

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(open).ShouldBeTrue();
        Directory.Exists(none).ShouldBeTrue();
        _state.Cards().ShouldNotContain(c => c.Kind == DiskSweep.WorktreeRemovedKind);
    }

    [Fact]
    public async Task AFlightsPlaneAReviewsWorktreeABenchWorktreeAndOneWithALiveSessionAreLeft()
    {
        var (sweep, git, _) = WorktreeSweep();
        var plane = MakeWt(git, "plane");
        var review = MakeWt(git, "review");
        var bench = MakeWt(git, "b1");
        var busy = MakeWt(git, "busy");
        _state.PutFlight(new FlightRow
        {
            Code = "PIL9", Repo = "pilot", Issue = 1, Title = "t", RepoPath = Repo, Branch = "b-plane", Worktree = plane, Base = "origin/main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        _state.PutPrReview(new PrReviewRow
        {
            Repo = "x/pilot", Number = 3, Url = "https://example.invalid/pr/3", Base = "main", Head = "abc", ClonePath = Repo, Worktree = review,
            Reviewer = "r", Author = "ada", State = PrReviewState.Reviewing, StartedAt = Start,
        });
        _state.PutSession(new SessionRow
        {
            Id = "live0001", SessionId = "live0001-0000-4000-8000-000000000000", Name = "s-live", Kind = SessionKind.Background, Cwd = Path.Combine(busy, "src"),
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = Start,
        });

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        foreach (var kept in new[] { plane, review, bench, busy })
        {
            Directory.Exists(kept).ShouldBeTrue(kept);
        }
    }

    [Fact]
    public async Task AMissingFolderOrAGitFailureOnOneRowDoesNotStopTheRest()
    {
        var (sweep, git, _) = WorktreeSweep();
        MakeWt(git, "missing", create: false);
        var boom = MakeWt(git, "boom");
        git.Throws.Add(boom);
        var fine = MakeWt(git, "fine");

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(boom).ShouldBeTrue();
        Directory.Exists(fine).ShouldBeFalse();
    }

    [Fact]
    public async Task ALandedFlightsPlaneStillOnDiskIsDeletedAndOneThatCannotBeIsQueued()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a folder held open cannot be deleted on Windows only");
        var queue = new RemovalQueue(Path.Combine(_root, "pending.json"), _time);
        var (sweep, _, _) = WorktreeSweep();
        sweep = new DiskSweep(Jobs, Temp, _state, _time) { Queue = queue, FreeSpace = _ => null };
        var free = Wt("landed-free");
        var held = Wt("landed-held");
        Directory.CreateDirectory(free);
        Directory.CreateDirectory(held);
        File.WriteAllBytes(Path.Combine(held, "x.bin"), new byte[10]);
        foreach (var (code, path) in new[] { ("PIL1", free), ("PIL2", held) })
        {
            _state.PutFlight(new FlightRow
            {
                Code = code, Repo = "pilot", Issue = 1, Title = "t", RepoPath = Repo, Branch = "b", Worktree = path, Base = "origin/main",
                State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
            });
        }
        using var hold = new FileStream(Path.Combine(held, "x.bin"), FileMode.Open, FileAccess.Read, FileShare.None);

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(free).ShouldBeFalse();
        Directory.Exists(held).ShouldBeTrue();
        queue.Contains(held).ShouldBeTrue();
    }

    [Fact]
    public async Task FreeSpaceBelowTheThresholdRaisesOneRingNamingTheLargestItemsAndClosesWhenSpaceIsBack()
    {
        var free = 5L << 30;
        var (sweep, _, _) = WorktreeSweep();
        sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => 20, FreeSpace = _ => (free, 100L << 30, "D:"), Repos = () => [Repo], BigItem = 1000 };
        var big = Job("bbbbbbbb", TimeSpan.FromMinutes(5));
        File.WriteAllBytes(Path.Combine(big, "tmp", "more.bin"), new byte[9000]);
        Session("bbbbbbbb", "PIL1", SessionState.Working);
        Job("cccccccc", TimeSpan.FromMinutes(5));
        Session("cccccccc", "PIL1", SessionState.Working);

        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        var card = _state.Cards().Single(c => c.Kind == DiskSweep.DiskLowKind);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Title.ShouldContain("D:");
        card.Title.ShouldContain("5.0 GB");
        // The golden card (#797): the title says the drive is low, the first line what to do, one button.
        card.Summary.ShouldNotBeNull().ShouldStartWith("Free some space on D:, or lower the alert. Biggest items to reclaim");
        // The one button does what the node can: it lowers the alert, asking for the new one (#797: no button that only dismisses).
        var lower = card.Choices.ShouldHaveSingleItem();
        (lower.Label, lower.Verb, lower.Target).ShouldBe(("Lower the disk alert", Verbs.Set, Verbs.NodeTarget));
        lower.Args.ShouldBe([NodeSettings.DiskAlertGbKey]);
        lower.AsksFor.ShouldNotBeNull();
        card.Detail.ShouldNotBeNull().ShouldContain("job scratch bbbbbbbb");
        card.Detail.ShouldNotBeNull().IndexOf("bbbbbbbb", StringComparison.Ordinal).ShouldBeLessThan(card.Detail.ShouldNotBeNull().IndexOf("cccccccc", StringComparison.Ordinal));

        free = 50L << 30;
        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == DiskSweep.DiskLowKind);
    }

    [Fact]
    public async Task FreeSpaceBelowTheThresholdNamesNoItemUnderOneGbAndSaysNothingBigIsToReclaim()
    {
        // c3472 as SE1 had it: C: with 12.1 GB free of 476 GB, the alert at 20 GB, and a 721-byte job scratch the old card named.
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => 20, FreeSpace = _ => ((long)(12.1 * (1L << 30)), 476L << 30, "C:"), Repos = () => [Repo] };
        Session("bbbbbbbb", "PIL1", SessionState.Working);
        File.WriteAllBytes(Path.Combine(Job("bbbbbbbb", TimeSpan.FromMinutes(5)), "tmp", "more.bin"), new byte[721]);

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        var card = _state.Cards().Single(c => c.Kind == DiskSweep.DiskLowKind);
        CardsPanelFixture.ShouldMatch("c3472", card);
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain("Nothing big to reclaim here: the space is used outside pilot.");
        detail.ShouldNotContain("bbbbbbbb");
    }

    [Fact]
    public async Task TheDiskLowCardNamesTheLastMaintenanceRunWhenItRanWhatItFreedAndWhatItCouldNotTouch()
    {
        var run = new MaintenanceRun(new DateTimeOffset(2026, 11, 16, 3, 30, 0, TimeSpan.Zero), false,
            [new MaintenanceStepReport("packages", 8L << 30, null), new MaintenanceStepReport("git", 1L << 30, "worktree prune failed in tianwen")],
            "D:", 5L << 30, 14L << 30, false);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => 20, FreeSpace = _ => (5L << 30, 100L << 30, "D:"), Repos = () => [Repo], LastMaintenance = () => run };

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        var card = _state.Cards().Single(c => c.Kind == DiskSweep.DiskLowKind);
        const string said = "Last maintenance run 2026-11-16 03:30 UTC freed 9.0 GB (packages 8.0 GB, git 1.0 GB). Could not touch: git: worktree prune failed in tianwen.";
        card.Detail.ShouldNotBeNull().ShouldContain(said);
    }

    [Fact]
    public async Task TheDiskLowCardSaysNoMaintenanceRunYetAndNamesTheDryRun()
    {
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => 20, FreeSpace = _ => (5L << 30, 100L << 30, "D:"), Repos = () => [Repo], LastMaintenance = () => null };

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        var card = _state.Cards().Single(c => c.Kind == DiskSweep.DiskLowKind);
        card.Detail.ShouldNotBeNull().ShouldContain("No maintenance run yet; 'pilot node maintenance --dry-run' shows what one would free.");
    }

    [Fact]
    public async Task AFolderThatCannotBeRemovedDoesNotStopTheRest()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a folder held open cannot be deleted on Windows only");
        var held = Job("99999999", TimeSpan.FromDays(4));
        var free = Job("88888888", TimeSpan.FromDays(4));
        using var hold = new FileStream(Path.Combine(held, "tmp", "scratch.bin"), FileMode.Open, FileAccess.Read, FileShare.None);

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(free, "tmp")).ShouldBeFalse();
    }

    [Fact]
    public async Task AResumedSessionsJobFolderIsKeptWhileLiveAndGoesAtOnceOnceEndedInALandedFlight()
    {
        Flight("PIL1", FlightState.Landed);
        // Id is the first session's prefix; the job folder is named by the current session id, the old one is in EarlierSessionIds.
        _state.PutSession(new SessionRow
        {
            Id = "aaaa0001", SessionId = "bbbb0001-0000-4000-8000-000000000000", EarlierSessionIds = ["aaaa0001-0000-4000-8000-000000000000"],
            Name = "s-live", Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Worker, Flight = "PIL1",
            ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = Start,
        });
        _state.PutSession(new SessionRow
        {
            Id = "aaaa0002", SessionId = "bbbb0002-0000-4000-8000-000000000000", EarlierSessionIds = ["aaaa0002-0000-4000-8000-000000000000"],
            Name = "s-done", Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Worker, Flight = "PIL1",
            ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Ended, SpendWeighted = 0, StartedAt = Start,
        });
        var live = Job("bbbb0001", TimeSpan.FromDays(10));
        var ended = Job("bbbb0002", TimeSpan.FromMinutes(5));

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(live, "tmp")).ShouldBeTrue();
        Directory.Exists(Path.Combine(ended, "tmp")).ShouldBeFalse();
    }

    [Fact]
    public async Task ALandedPlaneQueuedAsHeldIsTriedAgainEachSweepAndDroppedOnceGone()
    {
        var queue = new RemovalQueue(Path.Combine(_root, "pending.json"), _time);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { Queue = queue, FreeSpace = _ => null };
        var plane = Wt("landed-queued");
        Directory.CreateDirectory(plane);
        File.WriteAllBytes(Path.Combine(plane, "x.bin"), new byte[10]);
        _state.PutFlight(new FlightRow
        {
            Code = "PIL3", Repo = "pilot", Issue = 1, Title = "t", RepoPath = Repo, Branch = "b", Worktree = plane, Base = "origin/main",
            State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        queue.Add(plane, RemovalQueue.PlaneKind, "PIL3", "held");

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(plane).ShouldBeFalse();
        queue.Contains(plane).ShouldBeFalse();
    }

    // ---- the scratch of sessions in the temp folder's claude (#2146) ----

    private string ProfileRoot => Path.Combine(_root, "profile");

    private (DiskSweep Sweep, SessionLedger Ledger) ScratchSweep()
    {
        var ledger = new SessionLedger(null, _time);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { ScratchDays = () => 2, Ledger = ledger, Profile = new ClaudeProfile(ProfileRoot) };
        return (sweep, ledger);
    }

    private static string Id(char c) => $"{new string(c, 8)}-0000-4000-8000-000000000000";

    private static void Pilot(SessionLedger ledger, char c, string? flight, bool ended = true)
    {
        ledger.Started(new string(c, 8), "s-" + c, new SessionRoleInfo(SessionRole.Worker, flight, "l", null), SessionStartReasons.LegLaunch, null);
        if (ended)
        {
            ledger.Stopped([Id(c)], SessionEndReasons.Finished, "tests");
        }
    }

    // A scratch folder under <temp>/claude holding 100 bytes, all last written that long ago.
    private string SessionFolder(TimeSpan age, params string[] parts)
    {
        var folder = Path.Combine([Temp, "claude", .. parts]);
        Directory.CreateDirectory(Path.Combine(folder, "scratchpad"));
        File.WriteAllBytes(Path.Combine(folder, "scratchpad", "x.bin"), new byte[100]);
        Age(folder, age);
        return folder;
    }

    private void Owns(char c, string digits) =>
        SessionScratchTests.Transcript(ProfileRoot, Id(c), SessionScratchTests.Environment(SessionScratchTests.Scratchpad(digits)));

    [Fact]
    public async Task AnEndedPilotSessionsScratchGoesWhenItsFlightLandedOrItIsOldInBothLayoutsAndTheCardCountsIt()
    {
        var (sweep, ledger) = ScratchSweep();
        Flight("PIL1", FlightState.Landed);
        Flight("PIL2", FlightState.Flying);
        Pilot(ledger, 'a', "PIL1");
        Pilot(ledger, 'b', "PIL2");
        var landed = SessionFolder(TimeSpan.FromMinutes(5), "proj", Id('a'));
        var landedNumbered = SessionFolder(TimeSpan.FromMinutes(5), "s", "111111111111");
        var old = SessionFolder(TimeSpan.FromDays(3), "proj", Id('b'));
        var oldNumbered = SessionFolder(TimeSpan.FromDays(3), "s", "222222222222");
        Owns('a', "111111111111");
        Owns('b', "222222222222");

        var (scratch, probes, bytes) = await sweep.SweepAsync(TestContext.Current.CancellationToken);

        foreach (var gone in new[] { landed, landedNumbered, old, oldNumbered })
        {
            Directory.Exists(gone).ShouldBeFalse(gone);
        }
        (scratch, probes, bytes).ShouldBe((0, 0, 400));
        _state.Cards().Single(c => c.Kind == "disk-swept").Detail.ShouldNotBeNull().ShouldContain("4 scratch folders of ended pilot sessions in the temp folder's claude");
    }

    [Fact]
    public async Task EveryOtherScratchInTheTempFoldersClaudeStays()
    {
        var (sweep, ledger) = ScratchSweep();
        Flight("PIL1", FlightState.Landed);
        Flight("PIL2", FlightState.Flying);
        var month = TimeSpan.FromDays(30);

        // Live: by its ledger entry, and by a row that is still at work though the ledger has it ended.
        Pilot(ledger, 'a', "PIL1", ended: false);
        Pilot(ledger, 'b', "PIL1");
        Session("bbbbbbbb", "PIL1", SessionState.Working);
        // Ended, but a person's (no entry) or only adopted.
        Session("cccccccc", null, SessionState.Ended);
        ledger.Adopt(new SessionRow
        {
            Id = "dddddddd", SessionId = Id('d'), Name = "s-d", Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Worker, Flight = "PIL1",
            ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Ended, SpendWeighted = 0, StartedAt = Start,
        });
        ledger.Stopped([Id('d')], SessionEndReasons.Finished, "tests");
        // Stopped by the node to be resumed, so not ended yet.
        Pilot(ledger, 'e', "PIL1", ended: false);
        ledger.ResumeBegun([Id('e')], "tests", "carry on");
        // Young, of a flight in the air.
        Pilot(ledger, 'f', "PIL2");
        Pilot(ledger, '1', "PIL1");

        var kept = new List<string>
        {
            SessionFolder(month, "proj", Id('a')),
            SessionFolder(month, "proj", Id('b')),
            SessionFolder(month, "proj", Id('c')),
            SessionFolder(month, "proj", Id('d')),
            SessionFolder(month, "proj", Id('e')),
            SessionFolder(TimeSpan.FromMinutes(5), "proj", Id('f')),
            // No transcript owns it; one only mentions it; two own it and one of them is live.
            SessionFolder(month, "s", "333333333333"),
            SessionFolder(month, "s", "444444444444"),
            SessionFolder(month, "s", "555555555555"),
            // Not one of the two layouts.
            SessionFolder(month, "proj", "probe"),
            SessionFolder(month, "bundled-skills"),
        };
        SessionScratchTests.Transcript(ProfileRoot, Id('1'),
            System.Text.Json.JsonSerializer.Serialize(new { type = "user", message = new { content = SessionScratchTests.Environment(SessionScratchTests.Scratchpad("444444444444")) } }),
            SessionScratchTests.Environment(SessionScratchTests.Scratchpad("555555555555")));
        Owns('a', "555555555555");

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        foreach (var folder in kept)
        {
            File.Exists(Path.Combine(folder, "scratchpad", "x.bin")).ShouldBeTrue(folder);
        }
        _state.Cards().ShouldNotContain(c => c.Kind == "disk-swept");
    }

    [Fact]
    public async Task WithNoLedgerOrProfileNothingInTheTempFoldersClaudeIsDeleted()
    {
        var folder = SessionFolder(TimeSpan.FromDays(30), "proj", Id('a'));

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(folder).ShouldBeTrue();
    }

    [Fact]
    public async Task ALinkInsideADeletedSessionFolderLeavesItsTargetUntouched()
    {
        var (sweep, ledger) = ScratchSweep();
        Flight("PIL1", FlightState.Landed);
        Pilot(ledger, 'a', "PIL1");
        var folder = SessionFolder(TimeSpan.FromMinutes(5), "proj", Id('a'));
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var keep = Path.Combine(elsewhere, "keep.bin");
        File.WriteAllBytes(keep, new byte[100]);
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(folder, "scratchpad", "link"), elsewhere);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("a symbolic link cannot be made here: " + ex.Message);
        }

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(folder).ShouldBeFalse();
        File.Exists(keep).ShouldBeTrue();
    }

    // ---- the disk-low card names the scratch in the temp folder's claude (#2146) ----

    private const long Alert = 20L << 30;

    // A drive below the alert holding the temp folder; an item of 1000 bytes is already big.
    private (DiskSweep Sweep, SessionLedger Ledger, List<string> Asked) LowScratchSweep(string claudeDrive = "C:")
    {
        var ledger = new SessionLedger(null, _time);
        var asked = new List<string>();
        var claude = Path.Combine(Temp, "claude");
        var sweep = new DiskSweep(Jobs, Temp, _state, _time)
        {
            ScratchDays = () => 2, Ledger = ledger, Profile = new ClaudeProfile(ProfileRoot), BigItem = 1000,
            DiskAlertGb = () => 20, Repos = () => [Repo],
            FreeSpace = path =>
            {
                asked.Add(path);
                return ((long)(18.3 * (1L << 30)), 476L << 30, path == claude ? claudeDrive : "C:");
            },
        };
        return (sweep, ledger, asked);
    }

    // A scratch folder as SessionFolder makes it, holding a file of that many bytes.
    private string BigFolder(int bytes, TimeSpan age, params string[] parts)
    {
        var folder = SessionFolder(age, parts);
        File.WriteAllBytes(Path.Combine(folder, "scratchpad", "x.bin"), new byte[bytes]);
        Age(folder, age);
        return folder;
    }

    private async Task<CardRow> DiskLowCard(DiskSweep sweep)
    {
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        return DiskCards().ShouldHaveSingleItem();
    }

    private const string NothingBig = "Nothing big to reclaim here: the space is used outside pilot.";
    private const string LeftOut = "Nothing big to reclaim here yet: the temp folder's claude holds big scratch of sessions still running or written too recently";

    [Fact]
    public async Task ABigFolderOfAnEndedSessionThePersonStartedIsNamedWithItsPathAndSizeInBothLayoutsAndStays()
    {
        var (sweep, _, _) = LowScratchSweep();
        Session("cccccccc", null, SessionState.Ended);
        var byId = BigFolder(3000, TimeSpan.FromMinutes(5), "proj", Id('c'));
        var numbered = BigFolder(9000, TimeSpan.FromMinutes(5), "s", "111111111111");
        Owns('c', "111111111111");

        var card = await DiskLowCard(sweep);

        card.Summary.ShouldBe("Free some space on C:, or lower the alert. Biggest items to reclaim, by unique bytes: scratch of your ended session cccccccc 8.8 KB; scratch of your ended session cccccccc 2.9 KB.");
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain($"scratch of your ended session cccccccc 8.8 KB ({numbered}); scratch of your ended session cccccccc 2.9 KB ({byId}).");
        detail.ShouldContain("The node never deletes the scratch of a session you started, so look inside and delete the folder by hand.");
        detail.ShouldNotContain("outside pilot");
        Directory.Exists(byId).ShouldBeTrue();
        Directory.Exists(numbered).ShouldBeTrue();
    }

    [Fact]
    public async Task ASessionWithNoRowCountsAsEndedOnlyOnceNothingWasWrittenForADay()
    {
        var (sweep, _, _) = LowScratchSweep();
        var quiet = BigFolder(3000, TimeSpan.FromHours(25), "proj", Id('c'));
        var fresh = BigFolder(3000, TimeSpan.FromHours(23), "proj", Id('d'));

        var detail = (await DiskLowCard(sweep)).Detail.ShouldNotBeNull();

        detail.ShouldContain(quiet);
        detail.ShouldNotContain(fresh);
    }

    [Fact]
    public async Task ALiveSessionsFolderIsNeitherNamedNorRemoved()
    {
        var (sweep, ledger, _) = LowScratchSweep();
        Session("bbbbbbbb", null, SessionState.Working);
        Pilot(ledger, 'e', "PIL1", ended: false);
        ledger.ResumeBegun([Id('e')], "tests", "carry on");
        var month = TimeSpan.FromDays(30);
        var working = BigFolder(3000, month, "proj", Id('b'));
        var resuming = BigFolder(3000, month, "proj", Id('e'));
        // Owned by an ended session and a live one.
        var shared = BigFolder(3000, month, "s", "555555555555");
        Owns('b', "555555555555");
        Owns('c', "555555555555");

        var card = await DiskLowCard(sweep);

        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain(LeftOut);
        detail.ShouldNotContain("outside pilot");
        foreach (var folder in new[] { working, resuming, shared })
        {
            detail.ShouldNotContain(folder);
            Directory.Exists(folder).ShouldBeTrue(folder);
        }
    }

    [Fact]
    public async Task ABigFolderTooYoungToCountAsEndedIsNotCalledSpaceUsedOutsidePilot()
    {
        var (sweep, _, _) = LowScratchSweep();
        var young = BigFolder(3000, TimeSpan.FromHours(1), "s", "333333333333");

        var detail = (await DiskLowCard(sweep)).Detail.ShouldNotBeNull();

        detail.ShouldContain(LeftOut);
        detail.ShouldNotContain("outside pilot");
        detail.ShouldNotContain(young);
    }

    [Fact]
    public async Task ANumberedFolderStaysWhileATranscriptCannotBeRead()
    {
        var (sweep, ledger) = ScratchSweep();
        Flight("PIL1", FlightState.Landed);
        Pilot(ledger, 'a', "PIL1");
        var byId = SessionFolder(TimeSpan.FromDays(3), "proj", Id('a'));
        var numbered = SessionFolder(TimeSpan.FromDays(3), "s", "111111111111");
        Owns('a', "111111111111");
        using (LockedTranscript('b'))
        {
            await sweep.SweepAsync(TestContext.Current.CancellationToken);
        }

        Directory.Exists(numbered).ShouldBeTrue();
        Directory.Exists(byId).ShouldBeFalse();

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(numbered).ShouldBeFalse();
    }

    [Fact]
    public async Task WithATranscriptUnreadTheCardNamesNoNumberedFolderAndSaysSoBesideItsList()
    {
        var (sweep, _, _) = LowScratchSweep();
        var byId = BigFolder(3000, TimeSpan.FromDays(3), "proj", Id('c'));
        var numbered = BigFolder(9000, TimeSpan.FromDays(3), "s", "333333333333");
        using var locked = LockedTranscript('b');

        var card = await DiskLowCard(sweep);

        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain(byId);
        detail.ShouldNotContain(numbered);
        detail.ShouldContain("The list may miss some: the temp folder's claude could not be read in full");
        card.Summary.ShouldNotBeNull().ShouldContain("The list may miss some");
    }

    // A transcript another process holds so that nobody else can open it.
    private FileStream LockedTranscript(char c) =>
        new(SessionScratchTests.Transcript(ProfileRoot, Id(c), "{}"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    [Fact]
    public async Task AFolderReadOnlyInPartIsStillNamedByWhatCouldBeReadAndTheCardSaysSo()
    {
        var (sweep, _, _) = LowScratchSweep();
        var folder = BigFolder(3000, TimeSpan.FromDays(3), "proj", Id('c'));
        var closed = Path.Combine(folder, "closed");
        Directory.CreateDirectory(closed);
        Age(folder, TimeSpan.FromDays(3));
        using var unlisted = Unlisted(closed);

        var detail = (await DiskLowCard(sweep)).Detail.ShouldNotBeNull();

        detail.ShouldContain($"scratch of your ended session cccccccc at least 2.9 KB ({folder}).");
        detail.ShouldContain("The list may miss some");
    }

    // Takes away the right to list a folder until disposed; skips the test where that cannot be done (root lists anything).
    private static Restore Unlisted(string folder)
    {
        Restore restore;
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(folder);
            var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("no user to deny"),
                FileSystemRights.ListDirectory, AccessControlType.Deny);
            var security = info.GetAccessControl();
            security.AddAccessRule(rule);
            info.SetAccessControl(security);
            restore = new Restore(() =>
            {
                if (OperatingSystem.IsWindows())
                {
                    security.RemoveAccessRule(rule);
                    info.SetAccessControl(security);
                }
            });
        }
        else
        {
            var mode = File.GetUnixFileMode(folder);
            File.SetUnixFileMode(folder, UnixFileMode.None);
            restore = new Restore(() =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(folder, mode);
                }
            });
        }
        try
        {
            _ = Directory.GetFileSystemEntries(folder);
        }
        catch (UnauthorizedAccessException)
        {
            return restore;
        }
        restore.Dispose();
        Assert.Skip("the right to list a folder cannot be taken away here");
        return restore;
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [Fact]
    public async Task ANumberedFolderWithNoKnownOwnerIsNamedOnlyAsSuchOnceOldAndIsNotRemoved()
    {
        var (sweep, _, _) = LowScratchSweep();
        var old = BigFolder(3000, TimeSpan.FromDays(3), "s", "333333333333");
        var young = BigFolder(9000, TimeSpan.FromHours(30), "s", "444444444444");

        var card = await DiskLowCard(sweep);

        card.Summary.ShouldNotBeNull().ShouldEndWith("by unique bytes: scratch of a session not known 2.9 KB.");
        card.Detail.ShouldNotBeNull().ShouldContain(old);
        card.Detail.ShouldNotBeNull().ShouldNotContain(young);
        Directory.Exists(old).ShouldBeTrue();
        Directory.Exists(young).ShouldBeTrue();
    }

    [Fact]
    public async Task AnEndedPilotSessionsScratchTheSweepKeepsIsNamedByItsName()
    {
        var (sweep, ledger, _) = LowScratchSweep();
        Flight("PIL2", FlightState.Flying);
        Pilot(ledger, 'f', "PIL2");
        var kept = BigFolder(3000, TimeSpan.FromMinutes(5), "proj", Id('f'));

        var card = await DiskLowCard(sweep);

        card.Summary.ShouldNotBeNull().ShouldEndWith("by unique bytes: scratch of ended session s-f 2.9 KB.");
        card.Detail.ShouldNotBeNull().ShouldContain(kept);
        card.Detail.ShouldNotBeNull().ShouldNotContain("by hand");
    }

    [Fact]
    public async Task SmallFoldersInTheTempFoldersClaudeLeaveTheCardsSentenceAsItIs()
    {
        var (sweep, _, _) = LowScratchSweep();
        BigFolder(500, TimeSpan.FromDays(30), "proj", Id('c'));
        BigFolder(500, TimeSpan.FromDays(30), "s", "333333333333");

        var card = await DiskLowCard(sweep);

        card.Summary.ShouldBe($"Free some space on C:, or lower the alert. {NothingBig}");
    }

    [Fact]
    public async Task ATempFoldersClaudeThatCannotBeReadIsSaidInsteadOfOutsidePilot()
    {
        var (sweep, _, _) = LowScratchSweep();
        File.WriteAllText(Path.Combine(Temp, "claude"), "not a folder");

        var card = await DiskLowCard(sweep);

        card.Detail.ShouldNotBeNull().ShouldContain("the temp folder's claude could not be read");
        card.Detail.ShouldNotBeNull().ShouldNotContain("outside pilot");
    }

    [Fact]
    public async Task ATempFolderOnAnotherDriveIsNotLookedAt()
    {
        var (sweep, _, _) = LowScratchSweep(claudeDrive: "D:");
        var folder = BigFolder(3000, TimeSpan.FromDays(30), "proj", Id('c'));

        var card = await DiskLowCard(sweep);

        card.Detail.ShouldNotBeNull().ShouldContain(NothingBig);
        card.Detail.ShouldNotBeNull().ShouldNotContain(folder);
    }

    [Fact]
    public async Task NothingInTheTempFoldersClaudeIsSizedAboveTheAlertOrForADismissedShortage()
    {
        var asked = new List<string>();
        var free = Gb(50);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time)
        {
            Profile = new ClaudeProfile(ProfileRoot), BigItem = 1000, DiskAlertGb = () => 20, Repos = () => [Repo],
            FreeSpace = path =>
            {
                asked.Add(path);
                return (free, 476L << 30, "C:");
            },
        };
        BigFolder(3000, TimeSpan.FromDays(30), "proj", Id('c'));
        var claude = Path.Combine(Temp, "claude");

        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        asked.ShouldNotContain(claude);

        free = Gb(18);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        asked.ShouldContain(claude);
        _state.CloseCard(DiskCards().Single().Id, "dismissed", "gui").ShouldBeTrue();
        asked.Clear();

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        asked.ShouldNotContain(claude);
        DiskCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task TheCardNamingTheFiveBiggestScratchFoldersReadsAsTheFixtureCard()
    {
        var (sweep, ledger, _) = LowScratchSweep();
        string Guid(string id) => id + "-0000-4000-8000-000000000000";
        var age = TimeSpan.FromDays(3);
        BigFolder(8600, age, "s", "199699936130");
        SessionScratchTests.Transcript(ProfileRoot, Guid("af2ec44b"), SessionScratchTests.Environment(SessionScratchTests.Scratchpad("199699936130")));
        BigFolder(2360, age, "C--Users-ada-source-repos-sharpastro-tianwen", Guid("af2ec44b"));
        BigFolder(2250, age, "C--Users-ada-source-repos-sharpastro-pilot", Guid("39c3ca01"));
        BigFolder(1540, age, "C--Users-ada-source-repos-sharpastro-pilot", Guid("232a1e58"));
        ledger.Started("d0ddf864", "se1-pil953-rotate-the-node-logs", new SessionRoleInfo(SessionRole.Worker, "PIL953", "l", null), SessionStartReasons.LegLaunch, null);
        ledger.Stopped([Guid("d0ddf864")], SessionEndReasons.Finished, "tests");
        Flight("PIL953", FlightState.Flying);
        BigFolder(1440, TimeSpan.FromHours(1), "C--Users-ada-source-repos-sharpastro-pilot", Guid("d0ddf864"));

        var card = await DiskLowCard(sweep);

        CardsPanelFixture.ShouldMatch("c26994", card, true, ("8.4 KB", "8.4 GB"), ("2.3 KB", "2.3 GB"), ("2.2 KB", "2.2 GB"), ("1.5 KB", "1.5 GB"), ("1.4 KB", "1.4 GB"));
    }

    // ---- obj folders of a flying flight's finished legs ----

    private string ObjPlane(string name, LegState[] legs)
    {
        var plane = Path.Combine(_root, "planes", name);
        foreach (var dir in new[] { "src/A/obj", "src/A/bin", "src/B/obj", ".git/obj", "models/obj" })
        {
            Directory.CreateDirectory(Path.Combine(plane, dir));
            File.WriteAllBytes(Path.Combine(plane, dir, "x.bin"), new byte[100]);
        }
        File.WriteAllText(Path.Combine(plane, "src/A/A.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(plane, "src/B/B.csproj"), "<Project />");
        FlyingFlight(name, plane, legs);
        return plane;
    }

    private void FlyingFlight(string name, string plane, LegState[] legs)
    {
        _state.PutFlight(new FlightRow
        {
            Code = name, Repo = "pilot", Issue = 1, Title = "t", RepoPath = "/r", Branch = "b", Worktree = plane, Base = "origin/main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        for (var i = 0; i < legs.Length; i++)
        {
            _state.PutLeg(new LegRow
            {
                Flight = name, Name = "l" + i, Order = i + 1, Goal = "g", DoneWhen = "d", State = legs[i],
                FinishedAt = legs[i] == LegState.Done ? Start : null,
            });
        }
    }

    [Fact]
    public async Task AFlyingFlightWithLegsDoneAndNothingRunningInItsPlaneLosesObjAndKeepsBinAndGit()
    {
        var plane = ObjPlane("PIL21", [LegState.Done, LegState.Planned]);

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(plane, "src/A/obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "src/B/obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "src/A/bin")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, ".git/obj")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, "models/obj")).ShouldBeTrue();
        _state.Cards().Single(c => c.Kind == "disk-swept").Detail.ShouldNotBeNull().ShouldContain("2 obj folders");
    }

    [Fact]
    public async Task ALiveWorkerOrARunningJobInThePlaneKeepsObj()
    {
        var withWorker = ObjPlane("PIL22", [LegState.Done]);
        var withJob = ObjPlane("PIL23", [LegState.Done]);
        var flying = ObjPlane("PIL24", [LegState.Done, LegState.Flying]);
        _state.PutSession(new SessionRow
        {
            Id = "wk000001", SessionId = "wk000001-0000-4000-8000-000000000000", Name = "s-wk", Kind = SessionKind.Background, Cwd = Path.Combine(withWorker, "src"),
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = Start,
        });
        _state.PutJob(new JobRow { Id = "j1", Command = "dotnet test", Cwd = withJob, State = JobState.Running, LogPath = "x.log", Timeout = TimeSpan.FromMinutes(5), StartedAt = Start });

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        foreach (var plane in new[] { withWorker, withJob, flying })
        {
            Directory.Exists(Path.Combine(plane, "src/A/obj")).ShouldBeTrue(plane);
        }
    }

    [Fact]
    public async Task APlaneAlreadySweptIsNotSweptAgainUntilAnotherLegIsDone()
    {
        var plane = ObjPlane("PIL25", [LegState.Done, LegState.Planned]);
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.CreateDirectory(Path.Combine(plane, "src/A/obj"));
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);
        Directory.Exists(Path.Combine(plane, "src/A/obj")).ShouldBeTrue();

        _state.PutLeg(new LegRow { Flight = "PIL25", Name = "l1", Order = 2, Goal = "g", DoneWhen = "d", State = LegState.Done, FinishedAt = Start.AddHours(1) });
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);
        Directory.Exists(Path.Combine(plane, "src/A/obj")).ShouldBeFalse();
    }

    // ---- a plane's artifacts folder (job-plane-output): obj and bin of its own and of sibling projects ----

    // One file of 100 bytes in each folder given, under the plane.
    private static void Write(string plane, params string[] folders)
    {
        foreach (var folder in folders)
        {
            var dir = Path.Combine(plane, folder);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, "x.bin"), new byte[100]);
        }
    }

    // The ObjPlane (own projects A and B) with what a node job built into <plane>/artifacts: obj of A and of the sibling Sib.Lib,
    // bin of A, B (own) and Sib.Lib, Other.Lib (siblings: no project file of theirs sits in the plane).
    private string ArtifactsPlane(string name, LegState[] legs)
    {
        var plane = ObjPlane(name, legs);
        Write(plane, "artifacts/obj/A/release", "artifacts/obj/Sib.Lib/release",
            "artifacts/bin/A/release", "artifacts/bin/B/release", "artifacts/bin/Sib.Lib/release", "artifacts/bin/Other.Lib/release");
        return plane;
    }

    [Fact]
    public async Task ADoneLegAndNothingRunningLosesArtifactsObjAndTheBinOfSiblingProjectsKeepsItsOwnBinAndCountsTheBytes()
    {
        var plane = ArtifactsPlane("PIL31", [LegState.Done, LegState.Planned]);

        var (_, _, bytes) = await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(plane, "artifacts/obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Sib.Lib")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Other.Lib")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/A/release")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/B/release")).ShouldBeTrue();
        // The usual obj sweep is unchanged beside it.
        Directory.Exists(Path.Combine(plane, "src/A/obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "src/A/bin")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, ".git/obj")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, "models/obj")).ShouldBeTrue();

        // 2 obj folders (200 B) + artifacts/obj (2 files) + the bin of 2 sibling projects (1 file each) = 600 B.
        bytes.ShouldBe(600);
        var card = _state.Cards().Single(c => c.Kind == "disk-swept");
        card.Detail.ShouldNotBeNull().ShouldContain("2 obj folders");
        card.Detail.ShouldNotBeNull().ShouldContain("3 artifacts folders");
        card.Title.ShouldContain("600 B");
        card.Detail.ShouldNotBeNull().ShouldContain("artifacts/obj");
        card.Detail.ShouldNotBeNull().ShouldContain("artifacts/bin");
    }

    [Fact]
    public async Task APlaneWithAFlyingLegALiveWorkerOrAJobInItKeepsAllOfItsArtifacts()
    {
        var flying = ArtifactsPlane("PIL32", [LegState.Done, LegState.Flying]);
        var withWorker = ArtifactsPlane("PIL33", [LegState.Done]);
        var running = ArtifactsPlane("PIL34", [LegState.Done]);
        var queued = ArtifactsPlane("PIL35", [LegState.Done]);
        _state.PutSession(new SessionRow
        {
            Id = "wk000002", SessionId = "wk000002-0000-4000-8000-000000000000", Name = "s-wk2", Kind = SessionKind.Background, Cwd = Path.Combine(withWorker, "src"),
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = Start,
        });
        _state.PutJob(new JobRow { Id = "j2", Command = "dotnet test", Cwd = running, State = JobState.Running, LogPath = "x.log", Timeout = TimeSpan.FromMinutes(5), StartedAt = Start });
        _state.PutJob(new JobRow { Id = "j3", Command = "dotnet build", Cwd = queued, State = JobState.Queued, LogPath = "y.log", Timeout = TimeSpan.FromMinutes(5), StartedAt = Start });

        var (_, _, bytes) = await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        foreach (var plane in new[] { flying, withWorker, running, queued })
        {
            Directory.Exists(Path.Combine(plane, "artifacts/obj/Sib.Lib/release")).ShouldBeTrue(plane);
            Directory.Exists(Path.Combine(plane, "artifacts/bin/Sib.Lib/release")).ShouldBeTrue(plane);
            Directory.Exists(Path.Combine(plane, "artifacts/bin/Other.Lib/release")).ShouldBeTrue(plane);
            Directory.Exists(Path.Combine(plane, "artifacts/bin/A/release")).ShouldBeTrue(plane);
        }
        bytes.ShouldBe(0);
        _state.Cards().ShouldNotContain(c => c.Kind == "disk-swept");
    }

    [Fact]
    public async Task APlaneWhoseOnlyLeftoverIsArtifactsStillRaisesTheLineAndNamesNoObj()
    {
        var plane = Path.Combine(_root, "planes", "PIL36");
        Directory.CreateDirectory(Path.Combine(plane, "src/A"));
        File.WriteAllText(Path.Combine(plane, "src/A/A.csproj"), "<Project />");
        Write(plane, "artifacts/bin/Sib.Lib/release", "artifacts/bin/A/release");
        FlyingFlight("PIL36", plane, [LegState.Done]);

        var (_, _, bytes) = await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        bytes.ShouldBe(100);
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Sib.Lib")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/A/release")).ShouldBeTrue();
        var card = _state.Cards().Single(c => c.Kind == "disk-swept");
        card.Detail.ShouldNotBeNull().ShouldContain("1 artifacts folders");
        card.Title.ShouldContain("100 B");
        card.Title.ShouldNotContain("obj folder");
    }

    [Fact]
    public async Task AProjectFileDeepInThePlaneIsItsOwnWhileOneOnlyInsideArtifactsOrGitIsNot()
    {
        // Lib's project file sits deep in the plane (not under artifacts or .git): its bin is the plane's own. Ghost and
        // Hidden have a project file only inside artifacts or .git, which are no place a project of the plane lives, so
        // their bin is a sibling's.
        var plane = Path.Combine(_root, "planes", "PIL37");
        Directory.CreateDirectory(Path.Combine(plane, "tools/deep/Lib"));
        File.WriteAllText(Path.Combine(plane, "tools/deep/Lib/Lib.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(plane, "artifacts/bin/Ghost"));
        File.WriteAllText(Path.Combine(plane, "artifacts/bin/Ghost/Ghost.csproj"), "<Project />");
        Directory.CreateDirectory(Path.Combine(plane, ".git/modules"));
        File.WriteAllText(Path.Combine(plane, ".git/modules/Hidden.csproj"), "<Project />");
        Write(plane, "artifacts/bin/Lib/release", "artifacts/bin/Ghost/release", "artifacts/bin/Hidden/release");
        FlyingFlight("PIL37", plane, [LegState.Done]);

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(Path.Combine(plane, "artifacts/bin/Lib/release")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Ghost")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Hidden")).ShouldBeFalse();
    }

    [Fact]
    public async Task AReparsePointInArtifactsBinIsNeitherEnteredNorFollowed()
    {
        var plane = ArtifactsPlane("PIL38", [LegState.Done]);
        var elsewhere = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllBytes(Path.Combine(elsewhere, "keep.bin"), new byte[100]);
        var link = Path.Combine(plane, "artifacts/bin/Linked.Lib");
        try
        {
            Directory.CreateSymbolicLink(link, elsewhere);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            Assert.Skip("a symbolic link cannot be made here: " + ex.Message);
        }

        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(link).ShouldBeTrue();
        File.Exists(Path.Combine(elsewhere, "keep.bin")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Sib.Lib")).ShouldBeFalse();
    }

    [Fact]
    public async Task APlaneSweptForItsArtifactsIsNotSweptAgainUntilAnotherLegIsDone()
    {
        var plane = ArtifactsPlane("PIL39", [LegState.Done, LegState.Planned]);
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);

        Write(plane, "artifacts/obj/A/release", "artifacts/bin/Sib.Lib/release");
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);
        Directory.Exists(Path.Combine(plane, "artifacts/obj")).ShouldBeTrue();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Sib.Lib")).ShouldBeTrue();

        _state.PutLeg(new LegRow { Flight = "PIL39", Name = "l1", Order = 2, Goal = "g", DoneWhen = "d", State = LegState.Done, FinishedAt = Start.AddHours(1) });
        await _sweep.SweepAsync(TestContext.Current.CancellationToken);
        Directory.Exists(Path.Combine(plane, "artifacts/obj")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/Sib.Lib")).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts/bin/A/release")).ShouldBeTrue();
    }

    [Fact]
    public async Task ALandedPlaneGoesWithItsArtifactsFolderWhole()
    {
        var queue = new RemovalQueue(Path.Combine(_root, "pending.json"), _time);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { Queue = queue, FreeSpace = _ => null };
        var plane = Path.Combine(_root, "planes", "PIL40");
        Directory.CreateDirectory(Path.Combine(plane, "src/A"));
        File.WriteAllText(Path.Combine(plane, "src/A/A.csproj"), "<Project />");
        Write(plane, "artifacts/obj/A/release", "artifacts/bin/A/release", "artifacts/bin/Sib.Lib/release");
        _state.PutFlight(new FlightRow
        {
            Code = "PIL40", Repo = "pilot", Issue = 1, Title = "t", RepoPath = "/r", Branch = "b", Worktree = plane, Base = "origin/main",
            State = FlightState.Landed, CreatedAt = DateTimeOffset.UnixEpoch,
        });

        await sweep.SweepAsync(TestContext.Current.CancellationToken);

        Directory.Exists(plane).ShouldBeFalse();
        Directory.Exists(Path.Combine(plane, "artifacts")).ShouldBeFalse();
    }

    private static long Gb(double gb) => (long)(gb * (1L << 30));

    private (DiskSweep Sweep, Action<double> Free) HoverSweep()
    {
        var free = Gb(12.6);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => 14, FreeSpace = _ => (free, 476L << 30, "C:"), Repos = () => [Repo] };
        return (sweep, gb => free = Gb(gb));
    }

    private async Task Sweep(DiskSweep sweep, Action<double> set, double gb)
    {
        set(gb);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
    }

    private CardRow[] DiskCards() => _state.CardsOf(DiskSweep.DiskLowKind, "C:");

    [Fact]
    public async Task ADriveHoveringAtTheAlertKeepsOneOpenCardAndNoRepeat()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        var id = DiskCards().Single().Id;
        foreach (var gb in new[] { 14.1, 13.7 })
        {
            await Sweep(sweep, set, gb);
            var card = DiskCards().ShouldHaveSingleItem();
            card.State.ShouldBe(CardState.Open);
            card.Id.ShouldBe(id);
        }
        new RepeatDetector(_state, new FailureLedger(), _time).Look().ShouldBeEmpty();
    }

    [Fact]
    public void TheCloseMarkIsTheAlertPlusATenthOrOneGbWhicheverIsMore()
    {
        DiskSweep.CloseMark(Gb(14)).ShouldBe(Gb(15.4));
        DiskSweep.CloseMark(Gb(5)).ShouldBe(Gb(6));
    }

    [Fact]
    public async Task FreeSpaceClearlyBackClosesTheCardByTheNode()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        await Sweep(sweep, set, 15.5);
        var card = DiskCards().ShouldHaveSingleItem();
        card.State.ShouldBe(CardState.Closed);
        card.ClosedBy.ShouldBe("node");
    }

    [Fact]
    public async Task ADipWithinADayOfTheNodeClosingTheCardReopensTheSameCardSayingSo()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        var id = DiskCards().Single().Id;
        await Sweep(sweep, set, 15.5);
        await Sweep(sweep, set, 13.7);
        var card = DiskCards().ShouldHaveSingleItem();
        card.Id.ShouldBe(id);
        card.State.ShouldBe(CardState.Open);
        card.Title.ShouldContain("13.7 GB");
        card.Detail.ShouldNotBeNull().ShouldContain("the same shortage");
        new RepeatDetector(_state, new FailureLedger(), _time).Look().ShouldBeEmpty();
    }

    [Fact]
    public async Task APersonsDismissalHoldsForTheDayWhateverTheFreeSize()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        _state.CloseCard(DiskCards().Single().Id, "dismissed", "gui").ShouldBeTrue();
        await Sweep(sweep, set, 13.7);
        DiskCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        _time.Advance(TimeSpan.FromHours(25));
        await Sweep(sweep, set, 13.7);
        DiskCards().Count(c => c.State == CardState.Open).ShouldBe(1);
    }

    [Fact]
    public async Task ACardTheNodeClosedMoreThanADayAgoGivesAFreshCard()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        var id = DiskCards().Single().Id;
        await Sweep(sweep, set, 15.5);
        _time.Advance(TimeSpan.FromHours(25));
        await Sweep(sweep, set, 13.7);
        var open = DiskCards().Single(c => c.State == CardState.Open);
        open.Id.ShouldNotBe(id);
    }

    private sealed class EventSink(List<NodeEvent> events) : INodeEventSink
    {
        public int Capacity => 1024;

        public bool TryWrite(byte[] message)
        {
            lock (events)
            {
                events.Add(System.Text.Json.JsonSerializer.Deserialize(message, PilotJsonContext.Default.NodeEvent).ShouldNotBeNull());
            }
            return true;
        }

        public void Overflowed()
        {
        }
    }

    [Fact]
    public async Task TheReopenIsOneCardEventCarryingTheNewTextAndTheWords()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        await Sweep(sweep, set, 15.5);
        var events = new List<NodeEvent>();
        using var subscription = _state.Subscribe(_state.Seq, _state.Stream, new EventSink(events));
        await Sweep(sweep, set, 13.7);
        var changed = events.OfType<CardChangedEvent>().Where(e => e.Card.Kind == DiskSweep.DiskLowKind).ShouldHaveSingleItem();
        changed.Card.State.ShouldBe(CardState.Open);
        changed.Card.Title.ShouldContain("13.7 GB");
        changed.Card.Detail.ShouldNotBeNull().ShouldContain("the same shortage");
    }

    [Fact]
    public async Task ADismissalMadeBeforeTheStableCauseStillHoldsForTheDay()
    {
        var (sweep, set) = HoverSweep();
        // As the earlier release raised it: no cause, the free size in the title, so its dismissal was kept by that title.
        var old = _state.RaiseCard(CardBin.ForYou, DiskSweep.DiskLowKind, "C:", "Drive C: has 12.9 GB free, below the 14.0 GB alert");
        _state.CloseCard(old.Id, "dismissed", "gui").ShouldBeTrue();
        await Sweep(sweep, set, 12.6);
        DiskCards().ShouldHaveSingleItem().State.ShouldBe(CardState.Closed);
        _time.Advance(TimeSpan.FromHours(25));
        await Sweep(sweep, set, 12.6);
        DiskCards().Count(c => c.State == CardState.Open).ShouldBe(1);
    }

    [Fact]
    public async Task ALegacyDismissalOfOneAlertDoesNotHoldBackACardForALoweredAlert()
    {
        var alert = 13;
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => alert, FreeSpace = _ => (Gb(11.5), 476L << 30, "C:"), Repos = () => [Repo] };
        // As the earlier release raised it: no cause, so the title names the 14.0 GB alert it was dismissed under (R3.1).
        var old = _state.RaiseCard(CardBin.ForYou, DiskSweep.DiskLowKind, "C:", "Drive C: has 12.9 GB free, below the 14.0 GB alert");
        _state.CloseCard(old.Id, "dismissed", "gui").ShouldBeTrue();
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        DiskCards().Count(c => c.State == CardState.Open).ShouldBe(1);
    }

    [Fact]
    public async Task ADismissalOfOneAlertDoesNotHoldBackACardForALoweredAlert()
    {
        var alert = 14;
        var free = Gb(12.6);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => alert, FreeSpace = _ => (free, 476L << 30, "C:"), Repos = () => [Repo] };
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        _state.CloseCard(DiskCards().Single().Id, "dismissed", "gui").ShouldBeTrue();
        // Same alert: held. A changed alert is a new cause (R2.1), so the shortage under it rings.
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        DiskCards().Count(c => c.State == CardState.Open).ShouldBe(0);
        alert = 13;
        free = Gb(11.5);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        DiskCards().Count(c => c.State == CardState.Open).ShouldBe(1);
    }

    [Fact]
    public async Task TheReopenKeepsTheWordsAnotherSenderPutOnTheCard()
    {
        var (sweep, set) = HoverSweep();
        await Sweep(sweep, set, 12.6);
        var id = DiskCards().Single().Id;
        _state.PutWordsOnCard(id, "alice", "look", "the drive is filling", null).ShouldBe(NodeState.RungWordsResult.Put);
        await Sweep(sweep, set, 15.5);
        await Sweep(sweep, set, 13.7);
        var card = DiskCards().ShouldHaveSingleItem();
        card.State.ShouldBe(CardState.Open);
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain("From alice: look.");
        detail.ShouldContain("the same shortage");
    }

    [Fact]
    public async Task TheReopenWindowIsItsOwnKnobNotTheDismissalHold()
    {
        var free = Gb(12.6);
        var sweep = new DiskSweep(Jobs, Temp, _state, _time) { DiskAlertGb = () => 14, FreeSpace = _ => (free, 476L << 30, "C:"), Repos = () => [Repo], ReopenWithin = TimeSpan.FromHours(2) };
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        var id = DiskCards().Single().Id;
        free = Gb(15.5);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        // Past the reopen window but well inside the dismissal hold: a fresh card, not the old one.
        _time.Advance(TimeSpan.FromHours(3));
        free = Gb(13.7);
        await sweep.SweepAsync(TestContext.Current.CancellationToken);
        DiskCards().Single(c => c.State == CardState.Open).Id.ShouldNotBe(id);
    }
}
