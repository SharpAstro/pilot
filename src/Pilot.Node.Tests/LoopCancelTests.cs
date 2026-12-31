using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Node.Designs;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2240: a cancellation that is not the node's own stop (gh's time limit throws <see cref="OperationCanceledException"/>) ends no background loop and
/// stops no host. Each loop's round is made to throw with the stopping token not cancelled, twice, so the second round shows it went on. Fakes and a
/// clock the test moves: no process, no wall-clock wait. A loop that ends instead fails at once, as its task completes before the round is said.
/// </summary>
public sealed class LoopCancelTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2lc-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TimerTime _time = new(Start);
    private readonly NodeState _state;
    private readonly Lines _lines = new();

    public LoopCancelTests()
    {
        Directory.CreateDirectory(_root);
        _state = new NodeState(new InMemoryJournal(), _time);
    }

    public void Dispose() => TestDirs.DeleteTree(_root);

    /// <summary>What a loop says, a line per failed round, for the test to await.</summary>
    private sealed class Lines : TextWriter
    {
        private readonly Channel<string> _channel = Channel.CreateUnbounded<string>();

        public ChannelReader<string> Reader => _channel.Reader;

        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value) => _channel.Writer.TryWrite(value ?? "");

        public override Task WriteLineAsync(string? value)
        {
            WriteLine(value);
            return Task.CompletedTask;
        }
    }

    private sealed class LinesLogger<T>(Lines lines) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                lines.WriteLine($"{formatter(state, exception)}: {exception?.Message}");
            }
        }
    }

    private const string TimedOut = "gh took too long";

    private static OperationCanceledException Cancelled() => new(TimedOut);

    private async Task<string> RoundAsync(BackgroundService loop)
    {
        var line = _lines.Reader.ReadAsync(Ct).AsTask();
        var ended = loop.ExecuteTask.ShouldNotBeNull();
        (await Task.WhenAny(line, ended)).ShouldBe(line, $"the loop ended instead of going on: {ended.Status} {ended.Exception?.GetBaseException().Message}");
        return await line;
    }

    /// <summary>
    /// Starts <paramref name="loop"/> and sees two rounds fail and be said. <paramref name="first"/> is what the clock moves before the first round
    /// (null for a loop that runs one at once), <paramref name="next"/> between the two; <paramref name="arm"/> runs before each move.
    /// </summary>
    private async Task GoesOnAsync(BackgroundService loop, TimeSpan? first, TimeSpan next, Action? arm = null)
    {
        await loop.StartAsync(Ct);
        if (first is { } wait)
        {
            await _time.WhenWaiting(1);
            arm?.Invoke();
            _time.Advance(wait);
        }
        (await RoundAsync(loop)).ShouldContain(TimedOut);
        await _time.WhenWaiting(1);
        arm?.Invoke();
        _time.Advance(next);
        (await RoundAsync(loop)).ShouldContain(TimedOut);
        await loop.StopAsync(Ct);
        loop.ExecuteTask.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
    }

    private static readonly TimeSpan Delay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);

    private void FlightOn(string repo, int issue, string code, FlightState state = FlightState.Flying, params CrossRepoFollowUp[] followUps) =>
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = repo, RepoPath = Path.Combine(_root, repo[(repo.IndexOf('/') + 1)..]), Issue = issue, Branch = "flight/" + code.ToLowerInvariant(),
            Worktree = Path.Combine(_root, code), Base = "main", State = state, CreatedAt = Start, RepoFollowUps = followUps,
        });

    private void FollowUpIssue(FakeGitHub github, string repo)
    {
        github.IdeaClock = Start;
        var issue = github.AddIssue(Path.Combine(_root, repo), "Follow-up of PIL1: points left", null);
        github.IssueLabels.GetOrAdd(issue.Number, _ => [])[DeferredRoutes.FollowUpLabel] = 0;
    }

    [Fact]
    public async Task AFollowUpSweepWhoseGhCallIsCancelledKeepsThatRepoReadsTheOtherAndRunsAgain()
    {
        var github = new FakeGitHub();
        FlightOn("o/alpha", 901, "AAA1");
        FlightOn("o/beta", 902, "BBB1");
        FollowUpIssue(github, "beta");
        _state.PutFollowUps(new FollowUpsRow { ReadAt = Start, Repos = [new FollowUpRepoRow { Repo = "o/alpha", Open = 5, NoFlight = [] }] });
        var calls = 0;
        // The repos are read by name, one labelled list each: every other call is alpha's.
        github.OnDesignCall = _ => ++calls % 2 == 1 ? throw Cancelled() : Task.CompletedTask;
        var sweep = new FollowUpSweep(_state, github, _time) { IssuesOff = new(_time), StartDelay = Delay, Interval = Interval, Error = _lines };

        await sweep.StartAsync(Ct);
        await _time.WhenWaiting(1);
        _time.Advance(Delay);
        (await RoundAsync(sweep)).ShouldContain("o/alpha not read");
        await _time.WhenWaiting(1);
        var rows = _state.FollowUps().ShouldNotBeNull().Repos;
        rows.Select(r => (r.Repo, r.Open)).ShouldBe([("o/alpha", 5), ("o/beta", 1)]);
        _time.Advance(Interval);
        (await RoundAsync(sweep)).ShouldContain("o/alpha not read");
        await _time.WhenWaiting(1);
        calls.ShouldBe(4);
        _state.FollowUps().ShouldNotBeNull().Repos.Select(r => r.Open).ShouldBe([5, 1]);
        await sweep.StopAsync(Ct);
    }

    [Fact]
    public async Task ACancelledEnsureStepOfOneFlightLeavesTheOthersAndTheReadsToGoOn()
    {
        var github = new FakeGitHub();
        CrossRepoFollowUp Wait(bool package) => new() { Repo = "o/dep", Issue = 7, Title = "dep", Package = package };
        FlightOn("o/alpha", 901, "AAA1", FlightState.Flying, Wait(package: true));
        FlightOn("o/alpha", 902, "AAA2", FlightState.Landed, Wait(package: false));
        var made = new List<string>();
        var sweep = new FollowUpSweep(_state, github, _time)
        {
            IssuesOff = new(_time), Error = _lines,
            EnsureFlights = (code, _) =>
            {
                made.Add(code);
                throw Cancelled();
            },
        };

        (await sweep.SweepAsync(Ct)).ShouldNotBeNull();

        made.ShouldBe(["AAA1", "AAA2"]);
    }

    [Fact]
    public async Task ARealStopStillEndsTheSweepQuietly()
    {
        var github = new FakeGitHub();
        FlightOn("o/alpha", 901, "AAA1");
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        github.OnDesignCall = async token =>
        {
            reading.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
        };
        var sweep = new FollowUpSweep(_state, github, _time) { IssuesOff = new(_time), StartDelay = Delay, Error = _lines };
        await sweep.StartAsync(Ct);
        await _time.WhenWaiting(1);
        _time.Advance(Delay);
        await reading.Task;

        await sweep.StopAsync(Ct);

        sweep.ExecuteTask.ShouldNotBeNull().IsCompletedSuccessfully.ShouldBeTrue();
        _lines.Reader.TryRead(out var said).ShouldBeFalse(said);
    }

    // Not a BackgroundService: its own consumer task, seen by what it logs. The slow look asks OutsideHeld, which is where the round throws.
    [Fact]
    public async Task TheCardSettlerGoesOn()
    {
        _state.RaiseCard(CardBin.ForYou, Watchtower.RaisedKind, Verbs.NodeTarget, "A card for the slow look to ask about");
        var settler = new CardSettler(_state, new StaleCards(_state, new FakeGitHub()), new CardFacts(_state, new FakeGitHub(), () => []), _time)
        {
            Gather = TimeSpan.Zero, Log = _lines.WriteLine, OutsideHeld = () => throw Cancelled(),
        };
        await using (settler)
        {
            await settler.StartAsync(Ct);
            for (var round = 0; round < 2; round++)
            {
                await _time.WhenWaiting(1);
                _time.Advance(CardSettler.SlowEvery);
                (await _lines.Reader.ReadAsync(Ct)).ShouldContain(TimedOut);
            }
        }
    }

    [Fact]
    public Task TheFlightArchiveSweepGoesOn()
    {
        var flights = new FlightCommander(_state, new Planes(new FakeRepoGit(Path.Combine(_root, "git"))), _time);
        return GoesOnAsync(new FlightArchiveSweep(_state, new FlightArchiver(_state), flights, _time)
        {
            StartDelay = Delay, Interval = Interval, Error = _lines, After = () => throw Cancelled(),
        }, Delay, Interval);
    }

    [Fact]
    public Task TheCardRetentionSweepGoesOn() =>
        GoesOnAsync(new CardRetentionSweep(_state, _time) { StartDelay = Delay, Interval = Interval, Error = _lines, After = () => throw Cancelled() }, Delay, Interval);

    [Fact]
    public Task TheJobRetentionSweepGoesOn() =>
        GoesOnAsync(new JobRetentionSweep(_state, _time) { StartDelay = Delay, Interval = Interval, Error = _lines, After = () => throw Cancelled() }, Delay, Interval);

    [Fact]
    public Task ThePrReviewRetentionSweepGoesOn() =>
        GoesOnAsync(new PrReviewRetentionSweep(_state, _time) { StartDelay = Delay, Interval = Interval, Error = _lines, After = () => throw Cancelled() }, Delay, Interval);

    [Fact]
    public Task TheLandedBranchSweepGoesOn() =>
        GoesOnAsync(new LandedBranchSweep(_state, new LandedBranches(new FakeRepoGit(Path.Combine(_root, "git"))), new FakeGitHub(), _time)
        {
            StartDelay = Delay, Interval = Interval, Error = _lines, Enabled = () => throw Cancelled(),
        }, Delay, Interval);

    [Fact]
    public Task TheNodePressGoesOn() =>
        GoesOnAsync(new NodePress(_state, (command, _) => Task.FromResult(_state.Complete(command, null)), _time)
        {
            Interval = Interval, Error = _lines, Held = () => throw Cancelled(),
        }, null, Interval);

    [Fact]
    public Task ThePollerSweepGoesOn()
    {
        var table = new FakeProcessTable();
        var sweep = new PollerSweep(_state, new CommandCallers(table, _time), table, _time) { Error = _lines };
        // Once a move: the loop reads the clock itself too, between its rounds.
        return GoesOnAsync(sweep, TimeSpan.FromHours(2), TimeSpan.FromHours(2), () => _time.Reading = () =>
        {
            _time.Reading = null;
            throw Cancelled();
        });
    }

    [Fact]
    public Task TheStraySweepGoesOn()
    {
        var sweep = new StraySweep(_state, new FakeProcessTable(), _time) { FirstAfter = Delay, Interval = Interval, Error = _lines };
        _time.Reading = () => throw Cancelled();
        return GoesOnAsync(sweep, Delay, Interval);
    }

    [Fact]
    public Task TheDesignSyncSweepGoesOn()
    {
        var options = new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data"), RepoRootsGiven: [Path.Combine(_root, "repos")]);
        var sync = new DesignSync(new DesignStore(Path.Combine(_root, "data"), _time), new RepoCatalog(_state, options), new FakeGitHub(), _time, "DE1")
        {
            IssuesOff = new(_time), Error = _lines, WatchRead = () => throw Cancelled(),
        };
        return GoesOnAsync(new DesignSyncSweep(sync) { Time = _time }, null, DesignSyncSweep.Every);
    }

    [Fact]
    public Task TheInvestigatorSweepGoesOn()
    {
        var reading = new TimerTime(Start) { Reading = () => throw Cancelled() };
        var investigator = new Investigator(_state, new FakeWorkers(), new RoleModels(null), new StartGate(_state, _time), new FailureLedger(), reading)
        {
            Log = _lines.WriteLine,
        };
        return GoesOnAsync(new InvestigatorSweep(investigator) { Time = _time }, InvestigatorSweep.Every, InvestigatorSweep.Every);
    }

    [Fact]
    public async Task TheRebootPrepGoesOn()
    {
        var prep = new RebootPrep(_state, _time, Path.Combine(_root, "reboot")) { Tick = Delay, Error = _lines };
        await prep.RequestAsync("seb", "kernel update", Ct);
        prep.BootedAfter = _ => throw Cancelled();

        await GoesOnAsync(prep, Delay, Delay);
    }

    [Fact]
    public async Task TheJobRunnersTickGoesOn()
    {
        _state.PutSession(new SessionRow
        {
            Id = "a1", SessionId = "a1000000-0000-4000-8000-000000000000", Name = "de1-pil1-worker", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = Start,
        });
        // Told, failed and not acted on: each tick looks at it again and asks when its owner last sent a command.
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = _root, Owner = "a1", OwnerName = "de1-pil1-worker", State = JobState.Failed, LogPath = "x.log",
            Timeout = JobRunner.DefaultTimeout, StartedAt = Start, EndedAt = Start, Told = true, ToldAt = Start,
        });
        var jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), _time)
        {
            PumpEvery = Delay, Log = _lines, FreeMemory = () => null,
            Say = (command, _) => Task.FromResult(_state.Complete(command, null)),
            LastCommandAt = _ => throw Cancelled(),
        };
        await jobs.StartAsync(Ct);
        await jobs.Recovered.WaitAsync(Ct);
        for (var round = 0; round < 2; round++)
        {
            await _time.WhenWaiting(1);
            _time.Advance(Delay);
            var line = await _lines.Reader.ReadAsync(Ct);
            while (!line.Contains("one tick failed", StringComparison.Ordinal))
            {
                line = await _lines.Reader.ReadAsync(Ct);
            }
            line.ShouldContain(TimedOut);
        }
        await jobs.StopAsync(Ct);
    }

    private sealed class CancellingFeed : IReleaseFeed
    {
        public Task<Release?> LatestAsync(CancellationToken cancellationToken) => throw Cancelled();

        public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    [Fact]
    public Task TheNodeUpdaterGoesOn()
    {
        File.WriteAllText(Path.Combine(_root, ReleaseInstall.MarkerName), "2.0.0 win-x64\n");
        var updater = new NodeUpdater(_state, new NodeOptions(Path.Combine(_root, "n.sock"), _root, UpdatePolicy: UpdatePolicy.Ask), new CancellingFeed(), _time,
            new Lifetime(), new LinesLogger<NodeUpdater>(_lines))
        {
            InstallFolder = _root, Version = "2.0.0", FirstCheckAfter = Delay, CheckEvery = Interval, BetaCheckEvery = Interval,
        };
        return GoesOnAsync(updater, Delay, Interval);
    }
}
