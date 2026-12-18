using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1503, its timing half: each quiet repo's GitHub half is read on its own stable phase of the QuietPasses cycle, so a pass reads about a
/// third of them; a restart serves the repos not due from the restored row (aged from when GitHub was last read); and the sweeps wait until the
/// watch has read every tracked repo. FakeRepoGit and FakeGitHub, a frozen clock moved by the test: no real git, no wall clock.
/// </summary>
public sealed class RepoWatchSpreadTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Cycle = 3;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;
    private readonly PrFixClock _clock = new();
    private readonly FakeGitHub _github = new();
    private readonly NodeState _state;

    public RepoWatchSpreadTests()
    {
        _repos = new SeededRepos(_root);
        _clock.Freeze();
        _state = new NodeState(new InMemoryJournal(), _clock);
    }

    public void Dispose() => _repos.Dispose();

    // Two repos on each phase of the cycle, found by the same hash the watch uses, so the test does not hang on how names happen to hash.
    private string[] SeedSix()
    {
        var names = new List<string>();
        for (var phase = 0; phase < Cycle; phase++)
        {
            names.AddRange(Enumerable.Range(0, 1000).Select(i => $"repo{i}").Where(n => RepoWatch.PhaseOf($"SharpAstro/{n}", Cycle) == phase && !names.Contains(n)).Take(2));
        }
        foreach (var name in names)
        {
            _repos.Seed(name, remoteUrl: $"https://github.com/SharpAstro/{name}.git", files: new Dictionary<string, string> { [RepoCatalog.MarkerFile] = "# PILOT.md\n" });
            _github.OpenPrs[Path.Combine(_root, name)] = [GhAnswers.OpenPullRequest(number: 11, title: $"PR of {name}", head: "feat/x")];
        }
        return [.. names];
    }

    private RepoWatch Watch(NodeState? state = null) =>
        new(state ?? _state, new RepoCatalog(state ?? _state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root])), _repos.Planes(), _github, _clock)
        {
            IssuesOff = new(_clock),
            Machine = "DE1",
            Parallelism = 1,
        };

    private string PathOf(string name) => Path.Combine(_root, name);

    // One background pass; the repos whose PR list gh was asked for in it, and then the clock moved a pass on.
    private async Task<string[]> PassAsync(RepoWatch watch)
    {
        var before = _github.OpenPrCallsByRepo.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        await watch.RefreshAsync(Ct);
        _clock.Advance(watch.Interval);
        return [.. _github.OpenPrCallsByRepo.Where(kv => kv.Value > before.GetValueOrDefault(kv.Key)).Select(kv => Path.GetFileName(kv.Key)).Order()];
    }

    private static FlightRow Flying(string repoPath, string name) => new()
    {
        Code = "SPR1", Repo = name, RepoPath = repoPath, Issue = 1, Branch = "flight/spr1",
        Worktree = Path.Combine(repoPath, ".claude", "worktrees", "spr1"), Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public async Task OverTheQuietPassesEachRepoIsReadOnceAndNoPassReadsThemAll()
    {
        var names = SeedSix();
        var watch = Watch();

        (await PassAsync(watch)).ShouldBe([.. names.Order()], "a node with nothing kept reads every repo once, the first pass");

        var reads = new List<string[]>();
        for (var i = 0; i < Cycle; i++)
        {
            reads.Add(await PassAsync(watch));
        }

        reads.SelectMany(r => r).Order().ToArray().ShouldBe([.. names.Order()], "each repo is read once over the cycle");
        reads.ShouldAllBe(r => r.Length > 0 && r.Length < names.Length, "a pass reads some of them, never all");
        reads.ShouldAllBe(r => r.Length == 2, "two repos on each phase");
    }

    [Fact]
    public async Task APhaseIsTheSameOnEveryPassAndRestart()
    {
        var names = SeedSix();
        foreach (var name in names)
        {
            RepoWatch.PhaseOf($"SharpAstro/{name}", Cycle).ShouldBe(RepoWatch.PhaseOf($"sharpastro/{name.ToUpperInvariant()}", Cycle), "the name's case does not move it");
            RepoWatch.PhaseOf($"SharpAstro/{name}", Cycle).ShouldBeInRange(0, Cycle - 1);
        }

        var first = Watch();
        await PassAsync(first);
        var cycleOne = new List<string[]>();
        var cycleTwo = new List<string[]>();
        for (var i = 0; i < Cycle; i++)
        {
            cycleOne.Add(await PassAsync(first));
        }
        for (var i = 0; i < Cycle; i++)
        {
            cycleTwo.Add(await PassAsync(first));
        }
        cycleTwo.ShouldBe(cycleOne, "the same repos are read on the same pass of every cycle");

        // A restart: a new watch on the state the first left, its passes counted from 0 again, reads each repo on the same pass of its cycle.
        var restarted = Watch();
        var afterRestart = new List<string[]>();
        for (var i = 0; i < Cycle; i++)
        {
            afterRestart.Add(await PassAsync(restarted));
        }
        // The first watch's pass n (n counted from 0) read the repos of phase n % 3 from its second pass on; the cycle lists above start at pass 1.
        afterRestart.SelectMany(r => r).Order().ShouldBe([.. names.Order()]);
        var byPhase = names.GroupBy(n => RepoWatch.PhaseOf($"SharpAstro/{n}", Cycle)).ToDictionary(g => g.Key, g => g.Order().ToArray());
        for (var i = 0; i < Cycle; i++)
        {
            afterRestart[i].ShouldBe(byPhase[i], $"pass {i} of a restarted watch reads phase {i}");
        }
    }

    [Fact]
    public async Task ARepoWithAFlightFlyingIsReadEveryPassAndAnExplicitRefreshReadsEveryRepo()
    {
        var names = SeedSix();
        var flying = names[0];
        _github.Issues[1] = "flying";
        _state.PutFlight(Flying(PathOf(flying), flying));
        var watch = Watch();
        await PassAsync(watch);

        for (var i = 0; i < Cycle * 2; i++)
        {
            (await PassAsync(watch)).ShouldContain(flying, $"pass {i + 2}");
        }

        var before = _github.OpenPrCalls;
        await watch.RefreshAsync(Ct, strict: true);
        (_github.OpenPrCalls - before).ShouldBe(names.Length, "an explicit refresh reads every repo");
    }

    [Fact]
    public async Task AWatchStartedOnARestoredRowReadsOnItsFirstPassOnlyTheReposDueAndServesTheOthersFromTheRow()
    {
        var names = SeedSix();
        await Watch().RefreshAsync(Ct);
        _clock.Advance(TimeSpan.FromMinutes(2));
        var written = _state.Repos().ShouldNotBeNull().Repos;
        written.ShouldAllBe(r => r.GitHubReadAt != null, "a whole read is stamped on the row");

        // The restart: the same state (the restored row), a new watch, and a GitHub whose PRs have changed since.
        _github.OpenPrs.Clear();
        var restarted = Watch();
        var reads = await PassAsync(restarted);

        var due = names.Where(n => RepoWatch.PhaseOf($"SharpAstro/{n}", Cycle) == 0).Order().ToArray();
        reads.ShouldBe(due, "only the repos due on pass 0 are read");
        var row = _state.Repos().ShouldNotBeNull().Repos;
        foreach (var name in names.Except(due))
        {
            row.Single(r => r.Name == name).PullRequests.Select(p => p.Title).ShouldBe([$"PR of {name}"], "the others' PRs are the restored row's");
        }
        foreach (var name in due)
        {
            row.Single(r => r.Name == name).PullRequests.ShouldBeEmpty("a repo read again shows what GitHub says now");
        }
    }

    [Fact]
    public async Task TheKeptReadsAgeIsTakenFromWhenGitHubWasReadNeverFromTheRowsUpdatedAtSoTheCapStillHolds()
    {
        var names = SeedSix();
        var notDue = names.Where(n => RepoWatch.PhaseOf($"SharpAstro/{n}", Cycle) != 0).Order().ToArray();
        var recent = notDue.First(n => RepoWatch.PhaseOf($"SharpAstro/{n}", Cycle) == 2);
        var others = notDue.Where(n => n != recent).ToArray();
        var stale = others[0];
        var oldRow = others[1];
        var now = _clock.GetUtcNow();
        var interval = TimeSpan.FromMinutes(3);
        // The row was written a moment ago (UpdatedAt), but one repo's GitHub read is past the cap (3 min x 3 x 2 = 18 min), one is 10 minutes old,
        // and one comes from a row that has no such time (an older node's).
        _state.PutRepos(new ReposRow
        {
            ReadAt = now,
            Repos = [.. names.Select(n => new RepoStatus
            {
                Name = n, Path = PathOf(n), GitHub = $"SharpAstro/{n}", Tracked = true, UpdatedAt = now,
                PullRequests = [new PullRequestStatus { Number = 7, Title = $"restored {n}", Head = "feat/r" }],
                GitHubReadAt = n == stale ? now - interval * 7 : n == oldRow ? null : now - TimeSpan.FromMinutes(10),
            })],
        });
        var watch = Watch();

        var reads = await PassAsync(watch);

        reads.ShouldContain(stale, "a read past the cap is made again whatever the row's UpdatedAt says");
        reads.ShouldContain(oldRow, "a row with no GitHub read time is not seeded, so it is read");
        reads.ShouldNotContain(recent, "a 10 minute old read is within the cap and not on its phase");
        _state.Repos().ShouldNotBeNull().Repos.Single(r => r.Name == recent).PullRequests.Single().Title.ShouldBe($"restored {recent}");

        // Its age keeps counting from the GitHub read: 10 minutes old at the start, 13 after the pass, past the 18 minute cap after 6 more, so pass 1
        // reads it though pass 1 is not its phase (2).
        _clock.Advance(TimeSpan.FromMinutes(6));
        (await PassAsync(watch)).ShouldContain(recent);
    }

    [Fact]
    public async Task TheSweepsWaitUntilTheWatchHasReadEveryTrackedRepoOnceAndNeverMoreThanTheCycle()
    {
        var names = SeedSix();
        await Watch().RefreshAsync(Ct);
        var restarted = Watch();
        restarted.ReadEveryRepo.IsCompleted.ShouldBeFalse();
        restarted.OpenIssuesOf(PathOf(names[0])).ShouldBeNull();

        await PassAsync(restarted);
        restarted.ReadEveryRepo.IsCompleted.ShouldBeFalse("pass 0 reads only the repos of phase 0, so the sweeps still wait");
        names.Count(n => restarted.OpenIssuesOf(PathOf(n)) is not null).ShouldBe(2);

        await PassAsync(restarted);
        restarted.ReadEveryRepo.IsCompleted.ShouldBeFalse();
        await PassAsync(restarted);
        restarted.ReadEveryRepo.IsCompleted.ShouldBeTrue("every tracked repo has now been read once");
        names.ShouldAllBe(n => restarted.OpenIssuesOf(PathOf(n)) != null, "so the sweeps never list a repo the watch is about to read");
    }

    [Fact]
    public async Task TheSweepsWaitEndsEvenWhenARepoReadFailed()
    {
        var names = SeedSix();
        _github.OpenPrsFail.Add(PathOf(names[0]));
        var watch = Watch();

        await PassAsync(watch);

        watch.ReadEveryRepo.IsCompleted.ShouldBeTrue("a failed read counts as tried, so the sweeps are not held for it");
    }
}
