using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>session-interrupt</c> (#1848): the node stops the running turn of the watchtower's stream session, over a fake claude process
/// (no real process, the test's clock). The wire side (a session that is not a stream session, an unknown or ended one) runs on the in-memory node.
/// </summary>
public sealed class SessionInterruptTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private const string ResultLine = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private readonly TempProfile _profile = new();
    private readonly ManualTime _time = new(Start);
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-interrupt-" + Guid.NewGuid().ToString("N"));
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly Watchtower _tower;
    private readonly WatchtowerChat _chat;
    private readonly SendLog _sends;

    public SessionInterruptTests()
    {
        var state = CardSeeds.State(_time);
        var options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _tower = new Watchtower(state, new FakeWorkers(), (command, _) => Task.FromResult(state.Complete(command, null)), options, _time) { Pilot = "pilot", Streams = _launcher };
        _sends = new SendLog(_time);
        _chat = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile), _sends);
    }

    public void Dispose()
    {
        _profile.Dispose();
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    /// <summary>The watchtower's stream session, from <see cref="WorkingAsync"/> on.</summary>
    private StreamSession? _stream;

    private StreamSession Stream => _stream ?? throw new InvalidOperationException("no stream yet: call WorkingAsync first");

    /// <summary>
    /// Waits for <paramref name="condition"/> on the stream session's own <see cref="StreamSession.Changed"/> event: it is checked once
    /// subscribed (so no change is missed) and again after each change, never on a timer. The only deadline is a bounded cancellation, for a
    /// change that never comes.
    /// </summary>
    private async Task UntilAsync(Func<bool> condition, string what)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (true)
        {
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChange(StreamSessionChange _) => changed.TrySetResult();
            Stream.Changed += OnChange;
            try
            {
                if (condition())
                {
                    return;
                }
                await changed.Task.WaitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!Ct.IsCancellationRequested)
            {
                throw new TimeoutException("timed out waiting for " + what);
            }
            finally
            {
                Stream.Changed -= OnChange;
            }
        }
    }

    private static string Interrupts(WatchtowerStreamTests.FakeProcess process, out int count)
    {
        var lines = process.Lines.Where(l => l.Contains("\"interrupt\"", StringComparison.Ordinal)).ToArray();
        count = lines.Length;
        return lines.FirstOrDefault() ?? "";
    }

    private int InterruptCount(WatchtowerStreamTests.FakeProcess process)
    {
        Interrupts(process, out var count);
        return count;
    }

    /// <summary>A stream watchtower on the turn of its brief.</summary>
    private async Task<WatchtowerStreamTests.FakeProcess> WorkingAsync()
    {
        (await _tower.RestartAsync("start", Ct)).ShouldBeNull();
        var process = _launcher.Process(0);
        _stream = _tower.CurrentStream().ShouldNotBeNull("the restart starts a stream session");
        process.Emit($$"""{"type":"system","subtype":"init","session_id":"{{_launcher.SessionOf(0)}}","model":"sonnet"}""");
        await UntilAsync(() => Stream.Working, "its first turn");
        return process;
    }

    private async Task<WatchtowerStreamTests.FakeProcess> IdleAsync()
    {
        var process = await WorkingAsync();
        process.Emit(ResultLine);
        await UntilAsync(() => !Stream.Working, "the brief's answer to leave it idle");
        return process;
    }

    [Fact]
    public async Task AStopWritesExactlyOneInterruptForARunningTurnAndNothingForASecondStopOfTheSameTurn()
    {
        var process = await WorkingAsync();

        (await _chat.StopTurnAsync("you", Ct)).ShouldBeNull();
        InterruptCount(process).ShouldBe(1);
        (await _chat.StopTurnAsync("you", Ct)).ShouldNotBeNull().ShouldContain("already being stopped");
        (await _chat.StopTurnAsync("someone", Ct)).ShouldNotBeNull().ShouldContain("already being stopped");
        InterruptCount(process).ShouldBe(1);
    }

    [Fact]
    public async Task AStopIsRefusedWithItsReasonWhenTheWatchtowerIsDownOrIdle()
    {
        (await _chat.StopTurnAsync("you", Ct)).ShouldNotBeNull().ShouldStartWith("nothing is running");

        var process = await IdleAsync();
        (await _chat.StopTurnAsync("you", Ct)).ShouldNotBeNull().ShouldStartWith("nothing is running");
        InterruptCount(process).ShouldBe(0);
    }

    [Fact]
    public async Task ThePageSaysStoppingAfterTheCommandAndStoppedWithWhoOnlyOnceTheTurnsResultArrived()
    {
        var process = await WorkingAsync();
        _chat.Page(-1).ShouldSatisfyAllConditions(p => p.Stopping.ShouldBeNull(), p => p.Stopped.ShouldBeNull());

        _time.Advance(TimeSpan.FromSeconds(2));
        (await _chat.StopTurnAsync("you", Ct)).ShouldBeNull();
        var stopping = _chat.Page(-1);
        stopping.Stopping.ShouldBe(true);
        stopping.Stopped.ShouldBeNull("the turn still runs: not stopped before its result");
        stopping.Working.ShouldBeTrue();

        process.Emit(ResultLine);
        await UntilAsync(() => _chat.Page(-1).Stopped is not null, "the stopped turn's result");
        var stopped = _chat.Page(-1);
        stopped.Stopping.ShouldBeNull();
        stopped.Working.ShouldBeFalse();
        stopped.Stopped.ShouldNotBeNull().By.ShouldBe("you");
        stopped.Stopped.At.ShouldBe(Start.AddSeconds(2));
        _tower.CurrentStream().ShouldNotBeNull().Timings.Single().StoppedBy.ShouldBe("you");
    }

    [Fact]
    public async Task AMessageWrittenMidTurnIsTheNextTurnAfterTheStoppedTurnsResultAndStoppedStaysUntilThatTurnEnds()
    {
        var process = await WorkingAsync();
        _sends.Record("s1", "next please", _time.GetUtcNow());
        await _tower.SendAsync(_tower.Current().ShouldNotBeNull(), "next please", compact: false, Ct);
        (await _chat.StopTurnAsync("you", Ct)).ShouldBeNull();

        process.Emit(ResultLine);
        await UntilAsync(() => Stream is { Working: true, Timings.Count: 1 }, "the queued message to be the next turn");
        var page = _chat.Page(-1);
        page.Queued.ShouldBeNull();
        page.Stopping.ShouldBeNull("the stop was of the turn before");
        page.Stopped.ShouldNotBeNull().By.ShouldBe("you");
        process.Said.Last().ShouldBe("next please");

        // The next turn is its own: a stop of it is allowed once, and the turn after an unstopped one clears the mark.
        process.Emit(ResultLine);
        await UntilAsync(() => Stream is { Working: false, Timings.Count: 2 }, "the next turn to end");
        _chat.Page(-1).Stopped.ShouldBeNull();
    }

    [Fact]
    public async Task AnswerNowsInterruptMarksNoStop()
    {
        var process = await WorkingAsync();
        _sends.Record("s1", "now", _time.GetUtcNow());
        await _tower.SendAsync(_tower.Current().ShouldNotBeNull(), "now", compact: false, Ct);

        (await _chat.AnswerNowAsync("s1", Ct)).ShouldBeNull();
        InterruptCount(process).ShouldBe(1);
        _chat.Page(-1).Stopping.ShouldBeNull();

        process.Emit(ResultLine);
        await UntilAsync(() => Stream.Timings.Count == 1, "the cancelled turn's result");
        _chat.Page(-1).Stopped.ShouldBeNull();
        _tower.CurrentStream().ShouldNotBeNull().Timings.Single().StoppedBy.ShouldBeNull();
    }

    [Fact]
    public async Task AStopIsRefusedOnceTheWatchtowersProcessHasEnded()
    {
        var process = await WorkingAsync();
        process.Exit(0);
        await UntilAsync(() => Stream.ExitCode is not null, "the stream to end");
        _tower.CurrentStream().ShouldBeNull();

        (await _chat.StopTurnAsync("you", Ct)).ShouldNotBeNull().ShouldStartWith("nothing is running");
    }

    [Fact]
    public async Task TheWireRefusesASessionThatIsNotAStreamSessionAnUnknownOneAndAnEndedOne()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        node.State.PutSession(Row("bg000001", SessionState.Working));
        node.State.PutSession(Row("bg000002", SessionState.Ended));

        async Task<string?> Stop(string target) =>
            (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.SessionInterrupt, Target = target, Who = "you" }, Ct)).Response?.Error;

        (await Stop(Verbs.SessionTarget("bg000001"))).ShouldNotBeNull().ShouldContain("is not a stream session");
        (await Stop(Verbs.SessionTarget("nope"))).ShouldNotBeNull().ShouldContain("not a session the node knows");
        (await Stop(Verbs.SessionTarget("bg000002"))).ShouldNotBeNull().ShouldContain("has ended");
        (await Stop(Verbs.WatchtowerTarget)).ShouldNotBeNull().ShouldStartWith("nothing is running");
    }

    private static SessionRow Row(string id, SessionState state) => new()
    {
        Id = id, SessionId = $"{id}-0000-4000-8000-000000000000", Name = "bg-" + id, Kind = SessionKind.Background, Cwd = "/w",
        Role = SessionRole.AdHoc, ContextTokens = 0, ContextWindow = 1, State = state, SpendWeighted = 0, StartedAt = Start,
    };
}
