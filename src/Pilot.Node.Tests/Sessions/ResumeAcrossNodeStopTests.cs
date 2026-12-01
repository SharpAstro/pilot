using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>A node stop never cuts a say's stop-and-resume of a background session in half (PIL1543).</summary>
public sealed class ResumeAcrossNodeStopTests : IDisposable
{
    /// <summary>A clock whose timers fire only when the test advances it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, _now + dueTime);
            lock (_timers)
            {
                _timers.Add(timer);
            }
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            ManualTimer[] due;
            lock (_timers)
            {
                due = [.. _timers.Where(t => !t.Done && t.Due <= _now)];
            }
            foreach (var timer in due)
            {
                timer.Fire();
            }
        }
    }

    private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset due) : ITimer
    {
        public DateTimeOffset Due { get; } = due;
        public bool Done { get; private set; }

        public void Fire()
        {
            Done = true;
            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => false;
        public void Dispose() => Done = true;
        public ValueTask DisposeAsync()
        {
            Done = true;
            return ValueTask.CompletedTask;
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly SessionTracker _tracker;
    private readonly FakeSessionDelivery _delivery;
    private readonly SynchronizedLog _log = new SynchronizedLog();
    private readonly ManualClock _clock = new();
    private readonly SessionMessenger _messenger;

    public ResumeAcrossNodeStopTests()
    {
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        _delivery = new FakeSessionDelivery(_agents);
        _messenger = new SessionMessenger(_state, _tracker, _delivery, _log) { Clock = _clock };
    }

    public void Dispose() => _profile.Dispose();

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private static CommandRequest Say(string text) => new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget("b2c3d4e5"), Args = [text], Who = "tests" };

    private async Task IdleWorkerAsync()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
    }

    [Fact]
    public async Task ACancelAfterTheStopBeganStillResumesAndTheSayReturnsItsResult()
    {
        await IdleWorkerAsync();
        using var cts = new CancellationTokenSource();
        _delivery.DuringStop = () =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        };

        var result = await _messenger.SayAsync(Say("the marker"), cts.Token);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Resumed);
        _delivery.Calls.ShouldBe([$"stop {AgentRows.SessionB}", $"resume {AgentRows.SessionB}"]);
        _delivery.AnyTokenCancelled.ShouldBeFalse();
        _log.ToString().ShouldContain("delivered");
    }

    [Fact]
    public async Task ACancelBeforeTheStopStopsNothingAndResumesNothing()
    {
        await IdleWorkerAsync();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => _messenger.SayAsync(Say("late"), cts.Token));

        _delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelWhileTheSayWaitsOnTheGateStopsNothingAndResumesNothingMore()
    {
        await IdleWorkerAsync();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _delivery.DuringResume = () =>
        {
            entered.SetResult();
            return release.Task;
        };
        var first = _messenger.SayAsync(Say("first"), Ct);
        await entered.Task.WaitAsync(Ct);
        using var cts = new CancellationTokenSource();
        var second = _messenger.SayAsync(Say("second"), cts.Token);
        second.IsCompleted.ShouldBeFalse();

        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => second);
        release.SetResult();
        (await first).Ok.ShouldBeTrue();

        _delivery.Calls.ShouldBe([$"stop {AgentRows.SessionB}", $"resume {AgentRows.SessionB}"]);
    }

    [Fact]
    public async Task ACancelWhileTheSayLooksAtTheTargetStopsNothingAndResumesNothing()
    {
        await IdleWorkerAsync();
        var stuck = new TaskCompletionSource();
        _agents.Stuck = stuck;
        using var cts = new CancellationTokenSource();
        var say = _messenger.SayAsync(Say("looking"), cts.Token);
        say.IsCompleted.ShouldBeFalse();

        await cts.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => say);

        _delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheDrainReturnsAsSoonAsAResumeInFlightEnds()
    {
        await IdleWorkerAsync();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _delivery.DuringResume = () =>
        {
            entered.SetResult();
            return release.Task;
        };
        var say = _messenger.SayAsync(Say("held"), Ct);
        await entered.Task.WaitAsync(Ct);

        var drain = _messenger.DrainResumesAsync(TimeSpan.FromSeconds(20), Ct);
        drain.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await drain.WaitAsync(Ct);

        (await say).Ok.ShouldBeTrue();
        _log.ToString().ShouldContain("waited for the resume of pil5-say-bg");
    }

    [Fact]
    public async Task TheDrainGivesUpAtItsBudgetAndNamesTheSession()
    {
        await IdleWorkerAsync();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _delivery.DuringResume = () =>
        {
            entered.SetResult();
            return release.Task;
        };
        var say = _messenger.SayAsync(Say("held"), Ct);
        await entered.Task.WaitAsync(Ct);

        var drain = _messenger.DrainResumesAsync(TimeSpan.FromSeconds(20), Ct);
        _clock.Advance(TimeSpan.FromSeconds(21));
        await drain.WaitAsync(Ct);

        _log.ToString().ShouldContain("gave up on the resume of pil5-say-bg");
        _log.ToString().ShouldContain("the next node takes it up");
        release.SetResult();
        await say;
    }
}
