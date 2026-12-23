using System.Diagnostics;
using System.Net.Sockets;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The wait a command makes for a node that refuses the connect (#1470): which failures it waits on, how long, and that a restart on record stretches it.</summary>
public sealed class NodeWaitTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]);

    public NodeWaitTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string Socket => Path.Combine(_folder, "node.sock");

    /// <summary>A clock whose timers fire at once and move it by their due time: a wait of minutes takes no time, and its length reads off <see cref="Elapsed"/>. CliTests runs a whole command's wait on it too.</summary>
    internal sealed class JumpingClock : TimeProvider
    {
        private long _ticks;

        public TimeSpan Elapsed => TimeSpan.FromTicks(Interlocked.Read(ref _ticks));

        public override DateTimeOffset GetUtcNow() => Start + Elapsed;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks) * Stopwatch.Frequency / TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime > TimeSpan.Zero && dueTime != Timeout.InfiniteTimeSpan)
            {
                Interlocked.Add(ref _ticks, dueTime.Ticks);
            }
            var timer = new Fired();
            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return timer;
        }

        private sealed class Fired : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private static SocketException Refused() => new((int)SocketError.ConnectionRefused);

    private void WriteRun(string? exitReason, DateTimeOffset? endedAt)
    {
        var members = new List<string> { "\"pid\": 1", $"\"startedAt\": \"{Start.AddHours(-1):O}\"" };
        if (endedAt is { } ended)
        {
            members.Add($"\"endedAt\": \"{ended:O}\"");
        }
        if (exitReason is not null)
        {
            members.Add($"\"exitReason\": \"{exitReason}\"");
        }
        File.WriteAllText(Path.Combine(_folder, "node-run.json"), "{" + string.Join(", ", members) + "}");
    }

    /// <summary>How long (on the jumping clock) a wait on a node that always refuses lasts, and how many tries it made.</summary>
    private async Task<(TimeSpan Waited, int Tries, string? Said)> WaitOnARefusingNode(NodeWait wait, JumpingClock clock, bool remote = false)
    {
        var tries = 0;
        string? said = null;
        await Should.ThrowAsync<SocketException>(() => wait.RunAsync<int>(Socket, remote, _ => { tries++; throw Refused(); }, line => { said ??= line; return Task.CompletedTask; }, Ct));
        return (clock.Elapsed, tries, said);
    }

    [Fact]
    public void ARefusedConnectIsToldFromADropMidRequest()
    {
        NodeWait.IsRefused(Refused()).ShouldBeTrue();
        NodeWait.IsRefused(new HttpRequestException(HttpRequestError.ConnectionError, "connect", Refused())).ShouldBeTrue();
        NodeWait.IsRefused(new HttpRequestException("wrapped", new IOException("x", Refused()))).ShouldBeTrue();
        NodeWait.IsRefused(new FileNotFoundException("the socket file is not there")).ShouldBeTrue();

        // Once the request left, the node may have run it: its request-id dedupe is in memory and does not outlive a restart.
        NodeWait.IsRefused(new IOException("The response ended prematurely")).ShouldBeFalse();
        NodeWait.IsRefused(new HttpRequestException(HttpRequestError.ResponseEnded, "ended")).ShouldBeFalse();
        NodeWait.IsRefused(new SocketException((int)SocketError.ConnectionReset)).ShouldBeFalse();
        NodeWait.IsRefused(new HttpRequestException("reset", new IOException("reset", new SocketException((int)SocketError.ConnectionReset)))).ShouldBeFalse();
        NodeWait.IsRefused(new InvalidOperationException("other")).ShouldBeFalse();

        // A machine that is not the paired one answers, and a connection a second later is told the same.
        NodeWait.IsRefused(new HttpRequestException(HttpRequestError.ConnectionError, "connect", new SealedRefusedException("SE1 answered without encryption"))).ShouldBeFalse();
    }

    [Fact]
    public async Task ADropMidRequestIsNotRetried()
    {
        var wait = new NodeWait(TimeSpan.FromSeconds(60), time: new JumpingClock());
        var tries = 0;

        await Should.ThrowAsync<IOException>(() => wait.RunAsync<int>(Socket, false, _ => { tries++; throw new IOException("The response ended prematurely"); }, _ => Task.CompletedTask, Ct));

        tries.ShouldBe(1);
    }

    [Fact]
    public async Task ARefusedConnectIsTriedAgainUntilTheNodeAnswers_SayingSoOnce()
    {
        var clock = new JumpingClock();
        var wait = new NodeWait(NodeWait.DefaultBudget, time: clock);
        var tries = 0;
        var said = new List<string>();

        var result = await wait.RunAsync(Socket, false, _ => ++tries < 4 ? throw Refused() : Task.FromResult(7), line => { said.Add(line); return Task.CompletedTask; }, Ct);

        result.ShouldBe(7);
        tries.ShouldBe(4);
        said.ShouldHaveSingleItem().ShouldContain("waiting for it");
        // 250 ms, then 500, then 1000: the backoff grows.
        clock.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(1750));
    }

    [Fact]
    public async Task TheWaitEndsAtItsDeadlineOnAFakeClock_AndTheBackoffStopsGrowingAtTwoSeconds()
    {
        var clock = new JumpingClock();

        var (waited, tries, said) = await WaitOnARefusingNode(new NodeWait(NodeWait.DefaultBudget, time: clock), clock);

        waited.ShouldBeGreaterThan(TimeSpan.FromSeconds(57));
        waited.ShouldBeLessThanOrEqualTo(NodeWait.DefaultBudget);
        // 250 + 500 + 1000, then 2 s steps: a spin would be thousands.
        tries.ShouldBeInRange(30, 35);
        said.ShouldNotBeNull();
        said.ShouldContain("no node answers on");
        said.ShouldNotContain("restarting");
    }

    [Fact]
    public async Task AZeroBudgetDoesNotWaitAtAll()
    {
        var clock = new JumpingClock();

        var (waited, tries, said) = await WaitOnARefusingNode(new NodeWait(TimeSpan.Zero, time: clock), clock);

        (waited, tries, said).ShouldBe((TimeSpan.Zero, 1, null));
    }

    [Fact]
    public async Task ARestartOnRecordStretchesTheBudget_AStopAHandedOverNodeOrAnOldRestartDoesNot()
    {
        var short1 = TimeSpan.FromSeconds(1);

        var clock = new JumpingClock();
        WriteRun("restart: the settings changed", Start);
        var (restarting, _, said) = await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock);
        restarting.ShouldBeGreaterThan(TimeSpan.FromMinutes(2.5));
        restarting.ShouldBeLessThanOrEqualTo(TimeSpan.FromMinutes(3));
        said.ShouldNotBeNull().ShouldContain("it is restarting (restart: the settings changed)");

        clock = new JumpingClock();
        WriteRun("update swap: 2.0.13", Start);
        (await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock)).Waited.ShouldBeGreaterThan(TimeSpan.FromMinutes(2.5));

        // A person's stop, a closed console: nobody is starting a successor.
        foreach (var reason in new[] { "stop: the person pressed Ctrl+C", "signal CTRL_CLOSE" })
        {
            clock = new JumpingClock();
            WriteRun(reason, Start);
            (await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock)).Waited.ShouldBeLessThanOrEqualTo(short1);
        }

        // The successor's record (no reason) replaced the restart's: it is up, or vanished, and the wait is the plain one.
        clock = new JumpingClock();
        WriteRun(null, null);
        (await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock)).Waited.ShouldBeLessThanOrEqualTo(short1);

        // A restart that ended an hour ago and never got a successor is a node that did not come back.
        clock = new JumpingClock();
        WriteRun("restart: the settings changed", Start.AddHours(-1));
        (await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock)).Waited.ShouldBeLessThanOrEqualTo(short1);

        // No record, or one that is not JSON.
        clock = new JumpingClock();
        File.Delete(Path.Combine(_folder, "node-run.json"));
        (await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock)).Waited.ShouldBeLessThanOrEqualTo(short1);
        File.WriteAllText(Path.Combine(_folder, "node-run.json"), "not json");
        clock = new JumpingClock();
        (await WaitOnARefusingNode(new NodeWait(short1, time: clock), clock)).Waited.ShouldBeLessThanOrEqualTo(short1);
    }

    [Fact]
    public async Task ARemoteNodeGetsThePlainBudget_ItsDiskIsNotRead()
    {
        var clock = new JumpingClock();
        WriteRun("restart: the settings changed", Start);

        var (waited, _, said) = await WaitOnARefusingNode(new NodeWait(TimeSpan.FromSeconds(1), time: clock), clock, remote: true);

        waited.ShouldBeLessThanOrEqualTo(TimeSpan.FromSeconds(1));
        said.ShouldNotBeNull().ShouldNotContain("restarting");
    }

    [Fact]
    public async Task ACancelledWaitEndsWithItsCaller()
    {
        var wait = new NodeWait(NodeWait.DefaultBudget);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(() => wait.RunAsync<int>(Socket, false, _ => throw Refused(), _ => Task.CompletedTask, stop.Token));
    }
}
