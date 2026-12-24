using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #2126: a command the node's stop cuts off is answered and recorded as cut off, never ok and never still running; one answered
/// "still running" or queued behind a lock before the stop gets the same outcome, once; one that ends while the node stops keeps its own.
/// A real node in memory, its stop begun by its own lifetime.
/// </summary>
public sealed class CommandCutOffTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(4);

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }
    private bool _stopped;
    private readonly HoldingGit _git = new();

    private string Repo => Path.Combine(_node.Folder, "tianwen");

    public async ValueTask InitializeAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        var repos = new SeededRepos(folder);
        _git.Inner = repos.Git;
        _node = await NodeHarness.StartAsync(Ct, folder: folder, git: _git);
        _repos = repos;
        SeedRepo.MakeOn(repos, folder);
        Running.CutOffGrace = TimeSpan.FromMilliseconds(100);
    }

    private SeededRepos? _repos;

    public async ValueTask DisposeAsync()
    {
        if (!_stopped)
        {
            await _node.DisposeAsync();
        }
        _repos?.Dispose();
    }

    private RunningCommands Running => _node.App.Services.GetRequiredService<RunningCommands>();

    private void BeginStop() => _node.App.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

    private async Task StopAsync()
    {
        _stopped = true;
        await _node.StopKeepingFolderAsync();
    }

    private CommandRequest CreateIssue() => new() { Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(Repo), Args = ["Planets"], Who = "gui" };

    private BlackBoxLine[] Recorded(string verb) => [.. AutopilotTests.BlackBox(_node).Where(l => l.Verb == verb)];

    private static void ShouldBeCutOff(BlackBoxLine line, string verb, string target)
    {
        line.Ok.ShouldBeFalse();
        line.Waiting.ShouldBeNull();
        line.Error.ShouldBe($"the node restarted while {verb} {target} ran, so it was cut off: run it again");
    }

    [Fact]
    public async Task ACommandThatOutlastsTheStopsWaitIsRefusedAsCutOff()
    {
        var release = new TaskCompletionSource();
        _node.GitHub.CreateIssueHold = release.Task;
        var sent = _node.Client.SendAsync(CreateIssue(), Ct);
        await _node.GitHub.CreateIssueHoldReached.Task.WaitAsync(Ceiling, Ct);

        BeginStop();
        var envelope = await sent.WaitAsync(Ceiling, Ct);

        envelope.Success.ShouldBeFalse();
        envelope.StatusCode.ShouldBe(503);
        envelope.Response.ShouldNotBeNull().Way.ShouldBe(RefusalWays.CutOff);
        envelope.Error.ShouldNotBeNull().ShouldContain("the node restarted while");
        envelope.Error.ShouldContain("run it again");
        ShouldBeCutOff(Recorded(Verbs.CreateIssue).ShouldHaveSingleItem(), Verbs.CreateIssue, CreateIssue().Target);
    }

    [Fact]
    public async Task ACommandTheStopCancelsIsCutOffTooNotAFailureOfItsOwn()
    {
        var target = Verbs.RepoTarget(Repo);
        var reached = _git.HoldWorktreeAdd();
        var sent = _node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = target, Args = ["22", "Moons"], Who = "gui" }, Ct);
        await reached.WaitAsync(Ceiling, Ct);

        BeginStop();
        var envelope = await sent.WaitAsync(Ceiling, Ct);

        envelope.StatusCode.ShouldBe(503);
        envelope.Error.ShouldNotBeNull().ShouldContain("so it was cut off: run it again");
        ShouldBeCutOff(Recorded(Verbs.CreateFlight).ShouldHaveSingleItem(), Verbs.CreateFlight, target);
    }

    [Fact]
    public async Task ACommandAnsweredStillRunningIsRecordedAsCutOffOnce()
    {
        _node.GitHub.CreateIssueHold = new TaskCompletionSource().Task;
        _node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline = TimeSpan.Zero;
        (await _node.Client.SendAsync(CreateIssue(), Ct)).Response.ShouldNotBeNull().Waiting.ShouldNotBeNull().ShouldContain("still running");

        await StopAsync();

        var lines = Recorded(Verbs.CreateIssue);
        lines.Length.ShouldBe(2);
        lines[0].Waiting.ShouldNotBeNull();
        ShouldBeCutOff(lines[1], Verbs.CreateIssue, CreateIssue().Target);
    }

    [Fact]
    public async Task AStillRunningCommandTheStopCancelsIsRecordedAsCutOffOnce()
    {
        var target = Verbs.RepoTarget(Repo);
        var reached = _git.HoldWorktreeAdd();
        _node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline = TimeSpan.Zero;
        var envelope = await _node.Client.SendAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = target, Args = ["22", "Moons"], Who = "gui" }, Ct);
        envelope.Response.ShouldNotBeNull().Waiting.ShouldNotBeNull();
        await reached.WaitAsync(Ceiling, Ct);

        await StopAsync();

        var lines = Recorded(Verbs.CreateFlight);
        lines.Length.ShouldBe(2, string.Join(" | ", lines.Select(l => l.Error ?? l.Waiting)));
        ShouldBeCutOff(lines[1], Verbs.CreateFlight, target);
    }

    [Fact]
    public async Task ACommandQueuedBehindALockIsRecordedAsCutOffWithoutWaitingForIt()
    {
        var legs = _node.App.Services.GetRequiredService<LegCommander>();
        legs.LockPatience = TimeSpan.Zero;
        await legs.Lock.WaitAsync(Verbs.Merge, "flight/TIA1", Ct);
        var check = new CommandRequest { Verb = Verbs.Check, Target = "flight/TIA1/parser", Args = ["1"], Who = "gui" };
        (await _node.Client.SendAsync(check, Ct)).Response.ShouldNotBeNull().Waiting.ShouldNotBeNull().ShouldStartWith("waiting for merge flight/TIA1");

        await StopAsync();

        var lines = Recorded(Verbs.Check);
        lines.Length.ShouldBe(2, string.Join(" | ", lines.Select(l => l.Error ?? l.Waiting)));
        ShouldBeCutOff(lines[1], Verbs.Check, check.Target);
    }

    [Fact]
    public async Task ACommandThatEndsWhileTheNodeStopsIsAnsweredWithItsOwnResult()
    {
        Running.CutOffGrace = Ceiling;
        var release = new TaskCompletionSource();
        _node.GitHub.CreateIssueHold = release.Task;
        var sent = _node.Client.SendAsync(CreateIssue(), Ct);
        await _node.GitHub.CreateIssueHoldReached.Task.WaitAsync(Ceiling, Ct);

        BeginStop();
        release.SetResult();
        var envelope = await sent.WaitAsync(Ceiling, Ct);
        await StopAsync();

        envelope.Success.ShouldBeTrue(envelope.Error);
        envelope.Response.ShouldNotBeNull().Waiting.ShouldBeNull();
        var line = Recorded(Verbs.CreateIssue).ShouldHaveSingleItem();
        (line.Ok, line.Error).ShouldBe((true, null));
    }

    [Fact]
    public async Task AFinishWhoseCheckTheNextNodeCarriesOnIsNotToldToRunAgain()
    {
        _node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = Repo, Issue = 1, Title = "One", Branch = "flight/tia1", Worktree = Path.Combine(_node.Folder, "plane"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
        });
        _node.State.PutLeg(new LegRow
        {
            Flight = "TIA1", Name = "parser", Order = 1, Goal = "goal", DoneWhen = "done", State = LegState.Flying,
            Recheck = new LegRecheck { Check = "dotnet build", Since = DateTimeOffset.UnixEpoch },
        });
        var legs = _node.App.Services.GetRequiredService<LegCommander>();
        // Held, so the finish is still running at the stop without a check to run.
        legs.LockPatience = Ceiling;
        await legs.Lock.WaitAsync(Verbs.Merge, "flight/TIA1", Ct);
        var finish = new CommandRequest { Verb = Verbs.FinishLeg, Target = "flight/TIA1/parser", Args = ["done", "parser in"], Who = "gui" };
        var sent = _node.Client.SendAsync(finish, Ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(Ceiling);
        while (legs.Lock.Waiting == 0)
        {
            await Task.Delay(10, deadline.Token);
        }

        BeginStop();
        var envelope = await sent.WaitAsync(Ceiling, Ct);

        envelope.Success.ShouldBeTrue(envelope.Error);
        var waiting = envelope.Response.ShouldNotBeNull().Waiting.ShouldNotBeNull();
        waiting.ShouldContain("its check carries on under the next node");
        waiting.ShouldContain("end your turn");
        waiting.ShouldNotContain("run it again");
        Recorded(Verbs.FinishLeg).ShouldHaveSingleItem().Waiting.ShouldBe(waiting);
    }

    /// <summary>Git that holds the next <c>worktree add</c> until its caller gives up.</summary>
    private sealed class HoldingGit : IGit
    {
        private TaskCompletionSource? _reached;

        public IGit? Inner { get; set; }

        public Task HoldWorktreeAdd() => (_reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public async Task<GitRun> RunAsync(IReadOnlyList<string> args, string cwd, CancellationToken cancellationToken)
        {
            if (args is ["worktree", "add", ..] && Interlocked.Exchange(ref _reached, null) is { } reached)
            {
                reached.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            return await (Inner ?? throw new InvalidOperationException("no git behind the hold")).RunAsync(args, cwd, cancellationToken);
        }
    }
}
