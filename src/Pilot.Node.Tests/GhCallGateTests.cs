using System.Collections.Concurrent;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The node keeps the background gh calls that spend GraphQL points to a small number running at once (#1503): GitHub's secondary
/// limit punishes concurrency. Fake runs held by TaskCompletionSource stand in for gh; nothing real starts and nothing waits on the clock.
/// </summary>
public sealed class GhCallGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Spending = ["pr", "list"];

    private sealed class Runs
    {
        private int _inside;
        private int _most;

        public int Inside => Volatile.Read(ref _inside);

        public int Most => Volatile.Read(ref _most);

        public ConcurrentDictionary<int, TaskCompletionSource> Entered { get; } = new();

        public ConcurrentDictionary<int, TaskCompletionSource> Let { get; } = new();

        public TaskCompletionSource EnteredOf(int id) => Entered.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public TaskCompletionSource LetOf(int id) => Let.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        /// <summary>One fake gh run: takes a slot as the callers do, holds it until the test lets it go, gives it back on every exit.</summary>
        public async Task RunAsync(GhCallGate gate, int id, IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            using var slot = await gate.EnterAsync(args, cancellationToken);
            var now = Interlocked.Increment(ref _inside);
            int most;
            while (now > (most = Volatile.Read(ref _most)) && Interlocked.CompareExchange(ref _most, now, most) != most)
            {
            }
            EnteredOf(id).TrySetResult();
            try
            {
                await LetOf(id).Task;
            }
            finally
            {
                Interlocked.Decrement(ref _inside);
            }
        }
    }

    [Fact]
    public async Task ManyBackgroundCallsNeverExceedTheCapAndEachWaiterGoesInAsASlotFrees()
    {
        var gate = new GhCallGate();
        gate.Cap.ShouldBe(2);
        var runs = new Runs();
        var tasks = Enumerable.Range(0, 6).Select(id => ProcessGate.Run(() => runs.RunAsync(gate, id, Spending, Ct))).ToArray();

        await runs.EnteredOf(0).Task.WaitAsync(Ct);
        await runs.EnteredOf(1).Task.WaitAsync(Ct);
        runs.Inside.ShouldBe(2);
        gate.Free.ShouldBe(0);

        for (var done = 0; done < 4; done++)
        {
            // Let one of the two inside go: exactly the next waiter comes in, never two over the cap.
            runs.LetOf(done).TrySetResult();
            await runs.EnteredOf(done + 2).Task.WaitAsync(Ct);
            runs.Inside.ShouldBeLessThanOrEqualTo(2);
        }
        runs.LetOf(4).TrySetResult();
        runs.LetOf(5).TrySetResult();
        await Task.WhenAll(tasks).WaitAsync(Ct);

        runs.Most.ShouldBe(2);
        gate.Free.ShouldBe(2);
    }

    [Fact]
    public async Task AForegroundCallGoesInAtOnceWhileTheCapIsFull()
    {
        var gate = new GhCallGate();
        var runs = new Runs();
        var background = new[]
        {
            ProcessGate.Run(() => runs.RunAsync(gate, 0, Spending, Ct)),
            ProcessGate.Run(() => runs.RunAsync(gate, 1, Spending, Ct)),
        };
        await runs.EnteredOf(0).Task.WaitAsync(Ct);
        await runs.EnteredOf(1).Task.WaitAsync(Ct);
        gate.Free.ShouldBe(0);

        Task command;
        using (ProcessGate.Foreground())
        {
            command = runs.RunAsync(gate, 2, Spending, Ct);
        }
        await runs.EnteredOf(2).Task.WaitAsync(Ct);
        runs.Inside.ShouldBe(3);
        gate.Free.ShouldBe(0);

        foreach (var id in new[] { 0, 1, 2 })
        {
            runs.LetOf(id).TrySetResult();
        }
        await Task.WhenAll(background.Append(command)).WaitAsync(Ct);
        gate.Free.ShouldBe(2);
    }

    [Fact]
    public async Task ACallCancelledWhileWaitingTakesNoSlotAndLeavesNoneTaken()
    {
        var gate = new GhCallGate(1);
        var runs = new Runs();
        var holder = ProcessGate.Run(() => runs.RunAsync(gate, 0, Spending, Ct));
        await runs.EnteredOf(0).Task.WaitAsync(Ct);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiter = ProcessGate.Run(() => runs.RunAsync(gate, 1, Spending, cancel.Token));
        waiter.IsCompleted.ShouldBeFalse();
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => waiter.WaitAsync(Ct));
        runs.Entered.ContainsKey(1).ShouldBeFalse();
        gate.Free.ShouldBe(0);

        runs.LetOf(0).TrySetResult();
        await holder.WaitAsync(Ct);
        gate.Free.ShouldBe(1);

        // The slot still works for the next call: the cancelled one left nothing behind.
        var next = ProcessGate.Run(() => runs.RunAsync(gate, 2, Spending, Ct));
        await runs.EnteredOf(2).Task.WaitAsync(Ct);
        runs.LetOf(2).TrySetResult();
        await next.WaitAsync(Ct);
        gate.Free.ShouldBe(1);
    }

    [Fact]
    public async Task ASlotIsGivenBackWhenTheRunThrows()
    {
        var gate = new GhCallGate(1);
        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var slot = await gate.EnterAsync(Spending, Ct);
            gate.Free.ShouldBe(0);
            throw new InvalidOperationException("gh failed");
        });
        gate.Free.ShouldBe(1);
    }

    [Fact]
    public async Task TheProbeAndCallsThatSpendNothingPassTheGateWhileTheCapIsFull()
    {
        var gate = new GhCallGate(1);
        var runs = new Runs();
        var holder = ProcessGate.Run(() => runs.RunAsync(gate, 0, Spending, Ct));
        await runs.EnteredOf(0).Task.WaitAsync(Ct);
        gate.Free.ShouldBe(0);

        var probe = ProcessGate.Run(() => runs.RunAsync(gate, 1, GhBudget.ProbeArgs, Ct));
        var rest = ProcessGate.Run(() => runs.RunAsync(gate, 2, ["api", "repos/o/r/releases"], Ct));
        await runs.EnteredOf(1).Task.WaitAsync(Ct);
        await runs.EnteredOf(2).Task.WaitAsync(Ct);
        gate.Free.ShouldBe(0);

        foreach (var id in new[] { 0, 1, 2 })
        {
            runs.LetOf(id).TrySetResult();
        }
        await Task.WhenAll(holder, probe, rest).WaitAsync(Ct);
        gate.Free.ShouldBe(1);
    }

    [Fact]
    public void ANodeHoldsTheGateWithTheDefaultCapOfTwo()
    {
        new NodeTraffic().GhGate.Cap.ShouldBe(GhCallGate.DefaultCap);
        GhCallGate.DefaultCap.ShouldBe(2);
    }
}
