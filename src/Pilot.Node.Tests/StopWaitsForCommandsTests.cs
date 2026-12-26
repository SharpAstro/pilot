using System.Globalization;
using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #2126: an update or a restart of the node waits for the commands that are running, 2 minutes at most, so a flight create that
/// is making its worktree finishes first. A node in memory on fakes: git held in <c>worktree add</c>, a fake lifetime, a fake clock.
/// </summary>
public sealed class StopWaitsForCommandsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string NodeBinary = "/opt/pilot/pilot-node";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _install;
    private readonly SeededRepos _repos;
    private readonly HoldingGit _git;
    private readonly FakeLifetime _lifetime = new();
    private readonly TimerTime _clock = new(new DateTimeOffset(2026, 12, 24, 10, 0, 0, TimeSpan.Zero));
    private readonly Lines<RunningCommands> _log = new();
    private readonly Lines<NodeRestarter> _restarts = new();
    private readonly List<string> _successors = [];
    private bool _successorStarts = true;
    private int _issue;

    public StopWaitsForCommandsTests()
    {
        _install = Path.Combine(_folder, "install");
        _repos = new SeededRepos(_folder);
        _git = new HoldingGit(_repos.Git);
    }

    public void Dispose() => _repos.Dispose();

    [Fact]
    public async Task AnUpdateDuringACreateStartsNothingUntilTheFlightIsMadeAndTheNextNodeHasIt()
    {
        var node = await StartAsync();
        var repo = _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var (create, held) = await HeldCreateAsync(node, repo, "Moons");

        var update = Run(node, Verbs.Update, Verbs.NodeTarget, UpdateArgs.Install);
        await _log.UntilAsync("waiting for create-flight");

        _successors.ShouldBeEmpty();
        _lifetime.Stopped.ShouldBeFalse();
        update.IsCompleted.ShouldBeFalse();

        held.SetResult();
        (await create).Ok.ShouldBeTrue();
        var updated = await update;
        updated.Ok.ShouldBeTrue(updated.Error);
        _successors.ShouldHaveSingleItem();
        _lifetime.Stopped.ShouldBeTrue();

        await node.StopKeepingFolderAsync();
        await using var next = await StartAsync();
        next.State.Flights().ShouldHaveSingleItem().Title.ShouldBe("Moons");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARestartDuringACreateAnswersAtOnceAndStopsOnceTheCreateIsDone(bool bySetting)
    {
        var node = await StartAsync();
        var repo = _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var (create, held) = await HeldCreateAsync(node, repo, "Rings");

        var restart = bySetting
            ? await Run(node, Verbs.Set, Verbs.NodeTarget, NodeSettings.UpdatePolicyKey, "ask")
            : await Run(node, Verbs.RestartNode, Verbs.NodeTarget);

        restart.Ok.ShouldBeTrue(restart.Error);
        restart.Way.ShouldNotBeNull().ShouldContain("once create-flight ");
        restart.Way.ShouldContain("2 minutes at most");
        _successors.ShouldBeEmpty();
        _lifetime.Stopped.ShouldBeFalse();

        held.SetResult();
        (await create).Ok.ShouldBeTrue();
        await _lifetime.Stop.WaitAsync(Ct);
        _successors.ShouldHaveSingleItem();

        await node.StopKeepingFolderAsync();
        await using var next = await StartAsync();
        next.State.Flights().ShouldHaveSingleItem().Title.ShouldBe("Rings");
    }

    [Fact]
    public async Task ACommandStartedDuringTheWaitRunsAsUsualAndIsWaitedForToo()
    {
        await using var node = await StartAsync();
        var repo = _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var (first, firstHeld) = await HeldCreateAsync(node, repo, "First");
        (await Run(node, Verbs.RestartNode, Verbs.NodeTarget)).Ok.ShouldBeTrue();

        // It takes its turn behind the first, as creates do, and is waited for from the moment it arrived.
        var other = _repos.Seed("lalr", "https://github.com/SharpAstro/LALR.CC.git", withOrigin: true);
        var (reached, secondHeld) = _git.HoldNextWorktreeAdd();
        var second = Run(node, Verbs.CreateFlight, Verbs.RepoTarget(other), "22", "Second");
        firstHeld.SetResult();
        (await first).Ok.ShouldBeTrue();
        await reached.WaitAsync(Ct);

        _lifetime.Stopped.ShouldBeFalse();
        secondHeld.SetResult();
        (await second).Ok.ShouldBeTrue();
        await _lifetime.Stop.WaitAsync(Ct);
        _successors.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task PastTheLimitTheNodeStopsAnywayAndTheLogNamesWhatItGaveUpOn()
    {
        await using var node = await StartAsync();
        var repo = _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var (create, held) = await HeldCreateAsync(node, repo, "Slow");
        (await Run(node, Verbs.RestartNode, Verbs.NodeTarget)).Ok.ShouldBeTrue();
        await _clock.WhenWaiting(1).WaitAsync(Ct);

        _clock.Advance(TimeSpan.FromSeconds(119));
        _lifetime.Stopped.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromSeconds(1));

        await _lifetime.Stop.WaitAsync(Ct);
        _successors.ShouldHaveSingleItem();
        _log.All.ShouldContain(l => l.Contains("gave up on create-flight ", StringComparison.Ordinal));
        held.SetResult();
        await create;
    }

    [Theory]
    [InlineData(Verbs.FinishLeg)]
    [InlineData(Verbs.Merge)]
    public async Task ARunningFinishLegOrMergeIsNotWaitedFor(string verb)
    {
        await using var node = await StartAsync();
        // Entered from a flow of its own, as a command is: entered from the test's, it would be the one that asks.
        using var running = await Task.Run(() => Running(node).Enter(verb, "flight/TIA1", "cli"), Ct);

        var restart = await Run(node, Verbs.RestartNode, Verbs.NodeTarget);

        restart.Way.ShouldBe("the node restarts for cli");
        _lifetime.Stopped.ShouldBeTrue();
    }

    [Fact]
    public async Task WithNothingRunningARestartIsAtOnceAndSaysWhatItDid()
    {
        await using var node = await StartAsync();

        var restart = await Run(node, Verbs.RestartNode, Verbs.NodeTarget, "new", "settings");

        restart.Way.ShouldBe("the node restarts for cli: new settings");
        _successors.ShouldHaveSingleItem();
        _lifetime.Stopped.ShouldBeTrue();
        node.State.Cards().ShouldContain(c => c.Kind == "restart" && c.Title == restart.Way);
    }

    [Theory]
    [InlineData(Verbs.RestartNode)]
    [InlineData(Verbs.Update)]
    public async Task APressOnACardDoesNotWaitForItself(string verb)
    {
        await using var node = await StartAsync();
        var card = node.State.RaiseCard(CardBin.ForYou, "restart", Verbs.NodeTarget, "restart it", null,
            [new CardChoice { Label = "Do it", Verb = verb, Target = Verbs.NodeTarget, Args = verb == Verbs.Update ? [UpdateArgs.Install] : [] }]);

        // No clock moves: an answer that waited for its own command would not come back.
        var answered = await Run(node, Verbs.Answer, Verbs.CardTarget(card.Id), "Do it");

        answered.Ok.ShouldBeTrue(answered.Error);
        _successors.ShouldHaveSingleItem();
        _lifetime.Stopped.ShouldBeTrue();
    }

    [Theory]
    [InlineData(Verbs.RestartNode, Verbs.RestartNode)]
    [InlineData(Verbs.RestartNode, Verbs.Update)]
    [InlineData(Verbs.Update, Verbs.RestartNode)]
    public async Task TwoStopsShareTheWaitAndStartOneSuccessor(string first, string second)
    {
        await using var node = await StartAsync();
        var repo = _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var (create, held) = await HeldCreateAsync(node, repo, "Held");
        Task<CommandResult> Stop(string verb) => Run(node, verb, Verbs.NodeTarget, verb == Verbs.Update ? [UpdateArgs.Install] : []);

        var one = Stop(first);
        await _log.UntilAsync("waiting for create-flight");
        var two = await Stop(second);

        (two.Way ?? two.Error).ShouldNotBeNull().ShouldContain(NodeRestarter.AlreadyRestarting);
        _successors.ShouldBeEmpty();
        held.SetResult();
        await create;
        (await one).Ok.ShouldBeTrue();
        await _lifetime.Stop.WaitAsync(Ct);
        _successors.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ASuccessorThatDoesNotStartAfterTheWaitIsACard()
    {
        _successorStarts = false;
        await using var node = await StartAsync();
        var repo = _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        var (create, held) = await HeldCreateAsync(node, repo, "Held");
        (await Run(node, Verbs.RestartNode, Verbs.NodeTarget)).Ok.ShouldBeTrue();

        held.SetResult();
        await create;
        // Either line: the restart that failed for another reason says so too, and the assert then shows it.
        await _restarts.UntilAsync("this node runs on");
        _restarts.All.ShouldContain(l => l.Contains("did not start", StringComparison.Ordinal), string.Join(" | ", _restarts.All));

        var card = node.State.Cards().Single(c => c.Kind == NodeRestarter.FailedKind);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldBe($"the node did not restart: {NodeBinary} did not start");
        _lifetime.Stopped.ShouldBeFalse();
        Running(node).Stopping.ShouldBeFalse();

        // Restarted another way, which answers it.
        _successorStarts = true;
        (await Run(node, Verbs.RestartNode, Verbs.NodeTarget)).Ok.ShouldBeTrue();
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task ASettingSavedDuringAStopThatDoesNotHappenRestartsTheNodeItself()
    {
        var running = new RunningCommands(_clock, _log);
        var restarter = new NodeRestarter(_lifetime, _restarts, running) { NodePath = NodeBinary, RestartedBySystemd = _ => false, StartSuccessor = Successor };
        running.TryClaimStop().ShouldBeTrue();

        restarter.Request("max-jobs = 3").Already.ShouldBeTrue();
        _successors.ShouldBeEmpty();
        // The update could not go in.
        running.ReleaseStop();
        await _lifetime.Stop.WaitAsync(Ct);

        _successors.ShouldHaveSingleItem();
        _restarts.All.ShouldContain(l => l.Contains("restart: for max-jobs = 3", StringComparison.Ordinal));
    }

    private static RunningCommands Running(NodeHarness node) => node.App.Services.GetRequiredService<RunningCommands>();

    private static Task<CommandResult> Run(NodeHarness node, string verb, string target, params string[] args) =>
        node.App.Services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = "cli" }, Ct);

    // A create held in git worktree add, once it has got there.
    private async Task<(Task<CommandResult> Create, TaskCompletionSource Release)> HeldCreateAsync(NodeHarness node, string repo, string title)
    {
        var (reached, release) = _git.HoldNextWorktreeAdd();
        var create = Run(node, Verbs.CreateFlight, Verbs.RepoTarget(repo), (++_issue).ToString(CultureInfo.InvariantCulture), title);
        // A create that ends without getting there is said, not waited for.
        if (await Task.WhenAny(reached, create).WaitAsync(Ct) == create)
        {
            var ended = await create;
            throw new InvalidOperationException($"the create ended before git worktree add: ok={ended.Ok} {ended.Error} {ended.Way} {ended.Waiting}");
        }
        return (create, release);
    }

    private Task<NodeHarness> StartAsync() => NodeHarness.StartAsync(Ct, folder: _folder, git: _git, services: services =>
    {
        services.AddSingleton(_ => new RunningCommands(_clock, _log));
        services.AddSingleton(sp => new NodeRestarter(_lifetime, _restarts, sp.GetRequiredService<RunningCommands>(), sp.GetRequiredService<NodeState>())
        {
            NodePath = NodeBinary,
            RestartedBySystemd = _ => false,
            StartSuccessor = Successor,
        });
        Install("2.0.1", "old");
        var feed = Feed("2.0.2");
        services.AddSingleton(sp => new NodeUpdater(sp.GetRequiredService<NodeState>(), sp.GetRequiredService<NodeOptions>(), feed, TimeProvider.System, _lifetime,
            NullLogger<NodeUpdater>.Instance, sp.GetRequiredService<RunningCommands>())
        {
            InstallFolder = _install,
            Version = "2.0.1",
            RestartedBySystemd = _ => false,
            StartSuccessor = Successor,
            Smoke = (_, _, _) => Task.FromResult<string?>(null),
        });
    });

    private bool Successor(string path)
    {
        _successors.Add(path);
        return _successorStarts;
    }

    private const string Rid = "test-rid";

    private static Dictionary<string, string> Files(string which) => NodeUpdater.Layout.Required.ToDictionary(n => n, n => $"{which} {n}");

    private static string Marker(string version) =>
        string.Join('\n', [$"{version} {Rid}", .. Files("").Keys.Append(ReleaseInstall.MarkerName).Order(StringComparer.Ordinal)]) + "\n";

    // An installed release, once: a node started again on the folder keeps what is there.
    private void Install(string version, string which)
    {
        if (Directory.Exists(_install))
        {
            return;
        }
        Directory.CreateDirectory(_install);
        foreach (var (name, text) in Files(which))
        {
            File.WriteAllText(Path.Combine(_install, name), text);
        }
        File.WriteAllText(Path.Combine(_install, ReleaseInstall.MarkerName), Marker(version));
    }

    private IReleaseFeed Feed(string version)
    {
        var name = NodeUpdater.Layout.AssetName(version, Rid);
        var zip = Path.Combine(_folder, name);
        Directory.CreateDirectory(_folder);
        File.Delete(zip);
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            foreach (var (file, text) in Files("new").Append(new(ReleaseInstall.MarkerName, Marker(version))))
            {
                using var entry = archive.CreateEntry(file).Open();
                entry.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        return new ZipFeed(new Release(version, "v" + version, "https://example.test/release")
        {
            Assets = [new ReleaseAsset(name, "https://example.test/" + name, ReleaseInstall.Sha256Of(zip))],
        }, zip);
    }

    private sealed class ZipFeed(Release release, string zip) : IReleaseFeed
    {
        public Task<Release?> LatestAsync(CancellationToken cancellationToken) => Task.FromResult<Release?>(release);

        public Task DownloadAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken)
        {
            File.Copy(zip, file, overwrite: true);
            return Task.CompletedTask;
        }

        public Task VerifyBuilderAsync(Release release, ReleaseAsset asset, string file, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        private readonly TaskCompletionSource _stop = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Stop => _stop.Task;

        public bool Stopped => _stop.Task.IsCompleted;

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication() => _stop.TrySetResult();
    }

    /// <summary>Git that can hold the next <c>worktree add</c> until it is let go.</summary>
    private sealed class HoldingGit(IGit inner) : IGit
    {
        private readonly Lock _gate = new();
        private readonly Queue<(TaskCompletionSource Reached, TaskCompletionSource Release)> _holds = new();

        public (Task Reached, TaskCompletionSource Release) HoldNextWorktreeAdd()
        {
            var hold = (Reached: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                Release: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            lock (_gate)
            {
                _holds.Enqueue(hold);
            }
            return (hold.Reached.Task, hold.Release);
        }

        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (args is ["worktree", "add", ..])
            {
                (TaskCompletionSource Reached, TaskCompletionSource Release)? hold = null;
                lock (_gate)
                {
                    if (_holds.Count > 0)
                    {
                        hold = _holds.Dequeue();
                    }
                }
                if (hold is var (reached, release))
                {
                    reached.SetResult();
                    await release.Task.WaitAsync(cancellationToken);
                }
            }
            return await inner.RunAsync(args, cwd, cancellationToken);
        }
    }

    /// <summary>The lines the wait logs; a test waits for one.</summary>
    internal sealed class Lines<T> : ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _lines = [];
        private readonly List<(string Part, TaskCompletionSource Said)> _waiting = [];

        public IReadOnlyList<string> All
        {
            get
            {
                lock (_gate)
                {
                    return [.. _lines];
                }
            }
        }

        private bool Saying(string part) => _lines.Any(l => l.Contains(part, StringComparison.Ordinal));

        public Task UntilAsync(string part)
        {
            lock (_gate)
            {
                if (Saying(part))
                {
                    return Task.CompletedTask;
                }
                var said = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Add((part, said));
                return said.Task.WaitAsync(Ct);
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var line = formatter(state, exception);
            List<TaskCompletionSource> said;
            lock (_gate)
            {
                _lines.Add(line);
                said = [.. _waiting.Where(w => Saying(w.Part)).Select(w => w.Said)];
            }
            said.ForEach(s => s.TrySetResult());
        }
    }
}
