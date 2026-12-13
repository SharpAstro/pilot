using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The live read also covers the repos this node flies in (#1810), each again once its stamp is older than RepoWatch's interval, in the same
/// one search as the live sessions' repos; RepoWatch then takes those repos' PRs from the watch's row and lists nothing itself. The clock is
/// the pace tests' <see cref="PaceTime"/>, GitHub is the fake, RepoWatch is driven by RefreshAsync over the same NodeState. Slow: RepoWatch's
/// git half runs real git on the clones.
/// </summary>
[Trait("Category", "Slow")]
public sealed class PullRequestWatchFlyingTests : IDisposable
{
    private const string A = "SharpAstro/alpha";
    private const string B = "SharpAstro/beta";
    private const string C = "SharpAstro/gamma";
    private const string FullCaller = "PullRequestWatch > GhCli.OpenPullRequestsInAsync";
    private const string LiveCaller = "PullRequestWatch.LiveSessions > GhCli.OpenPullRequestsInAsync";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2f-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    private sealed record Rig(PullRequestWatch Watch, RepoWatch Repos, PaceTime Time, FakeGitHub GitHub, StringWriter Log, NodeState State)
    {
        public string[] Callers => [.. GitHub.SearchCallers];

        public string[][] Live => [.. GitHub.Searches.Zip(GitHub.SearchCallers).Where(p => p.Second == LiveCaller).Select(p => p.First)];

        public string Lines => Log.ToString().ReplaceLineEndings("\n");

        public async Task SettledAsync(int reads) => await Until(() => GitHub.Searches.Count == reads && Time.Waiting == 1);

        // A minute passes and the watch settles; every `every` minutes RepoWatch makes its pass too.
        public async Task MinuteAsync(int searches)
        {
            Time.Advance(TimeSpan.FromMinutes(1));
            await Until(() => GitHub.Searches.Count == searches && Time.Waiting == 1);
        }
    }

    private string Clone(string repo)
    {
        var name = repo.Split('/')[1];
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        File.WriteAllText(Path.Combine(dir, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllText(Path.Combine(dir, ".git", "config"), $"[remote \"origin\"]\n\turl = https://github.com/{repo}.git\n");
        File.WriteAllText(Path.Combine(dir, RepoCatalog.MarkerFile), "rules");
        return dir;
    }

    private static FlightRow Flight(string repoPath, string code, FlightState state = FlightState.Flying) => new()
    {
        Code = code, Repo = Path.GetFileName(repoPath), RepoPath = repoPath, Issue = 1, Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = Path.Combine(repoPath, ".claude", "worktrees", code.ToLowerInvariant()), Base = "origin/main", State = state, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static PullRequestRow Row(string repo, int number) => PullRequestSearch
        .Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "PullRequests", "ready.json"))).PullRequests.Single() with { Repo = repo, Number = number, Head = $"feature/{number}" };

    private Rig NewRig(params string[] repos)
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var github = new FakeGitHub();
        var n = 1;
        foreach (var repo in repos)
        {
            Clone(repo);
            github.PutPullRequest(Row(repo, n++));
        }
        var time = new PaceTime(Noon);
        var catalog = new RepoCatalog(state, new NodeOptions("/tmp/n.sock", "/tmp/data", RepoRootsGiven: [_root]));
        var repoWatch = new RepoWatch(state, catalog, new Planes(new GitCli()), github, time) { IssuesOff = new(time), Machine = "DE1", Parallelism = 1 };
        var log = new StringWriter();
        var watch = new PullRequestWatch(state, catalog, github, time)
        {
            Budget = new GhBudget(time),
            Views = new PageViews(),
            Idle = () => NodeSettings.DefaultPrWatchIdle,
            Machine = "DE1",
            FlyingInterval = repoWatch.Interval,
        };
        watch.Error = TextWriter.Synchronized(log);
        return new Rig(watch, repoWatch, time, github, log, state);
    }

    private static async Task Until(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            DateTime.UtcNow.ShouldBeLessThan(until, "the watch did not get there");
            await Task.Delay(10, Ct);
        }
    }

    private string PathOf(string repo) => Path.Combine(_root, repo.Split('/')[1]);

    [Fact]
    public async Task AFlightInRepoASearchesAOnceEveryRepoWatchIntervalAndRepoWatchListsNeitherAnorB()
    {
        var rig = NewRig(A, B);
        rig.State.PutFlight(Flight(PathOf(A), "ALP1"));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            var first = await rig.Repos.RefreshAsync(Ct);
            var searches = 1;
            for (var minute = 1; minute <= 12; minute++)
            {
                // Live reads fall due at 3, 6, 9 and 12 minutes: A's stamp is then as old as RepoWatch's interval.
                var due = minute % 3 == 0;
                if (due)
                {
                    searches++;
                }
                await rig.MinuteAsync(searches);
                if (due)
                {
                    first = await rig.Repos.RefreshAsync(Ct);
                }
            }

            // RepoWatch did reach its GitHub half: each repo's PR is the watch's row.
            first.Single(r => r.GitHub == A).PullRequests.Select(p => p.Number).ShouldBe([1]);
            first.Single(r => r.GitHub == B).PullRequests.Select(p => p.Number).ShouldBe([2]);

            rig.Live.Length.ShouldBe(4);
            rig.Live.ShouldAllBe(s => s.SequenceEqual(new[] { A }));
            rig.Callers.Count(c => c == FullCaller).ShouldBe(1, "B is read by the full read alone");
            rig.GitHub.OpenPrCalls.ShouldBe(0, "RepoWatch takes A and B from the watch's row");
            rig.Lines.ShouldContain("(live: ; flying: SharpAstro/alpha)");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task TwoFlyingReposAreOneSearchAReadAndALandedFlightTakesItsRepoOutOfTheSet()
    {
        var rig = NewRig(A, B, C);
        rig.State.PutFlight(Flight(PathOf(A), "ALP1"));
        rig.State.PutFlight(Flight(PathOf(B), "BET1"));
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            await rig.MinuteAsync(1);
            await rig.MinuteAsync(1);
            await rig.MinuteAsync(2);

            rig.Live.Length.ShouldBe(1);
            rig.Live[0].Order().ShouldBe([A, B]);

            // B's flight lands: from the next due read on only A is searched.
            rig.State.PutFlight(Flight(PathOf(B), "BET1", FlightState.Landed));
            await rig.MinuteAsync(2);
            await rig.MinuteAsync(2);
            await rig.MinuteAsync(3);

            rig.Live.Length.ShouldBe(2);
            rig.Live[1].ShouldBe([A]);
            rig.Lines.ShouldContain("(live: ; flying: SharpAstro/alpha, SharpAstro/beta)");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALiveSessionsRepoIsStillReadEveryMinuteWhileAFlyingRepoIsReadEveryRepoWatchInterval()
    {
        var rig = NewRig(A, B);
        rig.State.PutFlight(Flight(PathOf(A), "ALP1"));
        rig.State.PutSession(new SessionRow
        {
            Id = "s", SessionId = "s", Name = "s", Kind = SessionKind.Interactive, Cwd = PathOf(B), Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 1,
            State = SessionState.Working, SpendWeighted = 0, StartedAt = Noon, LastResponseAt = Noon,
        });
        await rig.Watch.StartAsync(Ct);
        try
        {
            await rig.SettledAsync(1);
            // Minute 1 and 2: B is due, and a read that falls due searches the whole set, A too.
            await rig.MinuteAsync(2);
            await rig.MinuteAsync(3);

            rig.Live.Length.ShouldBe(2);
            rig.Live.ShouldAllBe(s => s.Order().SequenceEqual(new[] { A, B }));
            rig.Lines.ShouldContain("(live: SharpAstro/beta; flying: SharpAstro/alpha)");
        }
        finally
        {
            await rig.Watch.StopAsync(CancellationToken.None);
        }
    }
}
