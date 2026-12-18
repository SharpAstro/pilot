using System.Collections.Concurrent;
using System.Threading.Channels;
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

    // A failure bound, not a wait: a lost wake-up ends the test with a timeout at once instead of hanging the run.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    private static readonly string[] Spending = ["pr", "list"];

    private sealed class Runs
    {
        private int _inside;

        public int Inside => Volatile.Read(ref _inside);

        /// <summary>How many were inside as each one got in; the test takes the most of them.</summary>
        public ConcurrentQueue<int> Seen { get; } = new();

        public int Most => Seen.IsEmpty ? 0 : Seen.Max();

        /// <summary>The ids in the order they got in: which ones the pool starts first is not the test's to assume.</summary>
        public Channel<int> Order { get; } = Channel.CreateUnbounded<int>();

        public ConcurrentDictionary<int, TaskCompletionSource> Entered { get; } = new();

        public ConcurrentDictionary<int, TaskCompletionSource> Let { get; } = new();

        public TaskCompletionSource EnteredOf(int id) => Entered.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public TaskCompletionSource LetOf(int id) => Let.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

        /// <summary>One fake gh run: takes a slot as the callers do, holds it until the test lets it go, gives it back on every exit.</summary>
        public async Task RunAsync(GhCallGate gate, int id, IReadOnlyList<string> args, CancellationToken cancellationToken)
        {
            using var slot = await gate.EnterAsync(args, cancellationToken);
            Seen.Enqueue(Interlocked.Increment(ref _inside));
            Order.Writer.TryWrite(id);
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

        var inside = new Queue<int>();
        inside.Enqueue(await runs.Order.Reader.ReadAsync(Ct).AsTask().WaitAsync(Bound, Ct));
        inside.Enqueue(await runs.Order.Reader.ReadAsync(Ct).AsTask().WaitAsync(Bound, Ct));
        runs.Inside.ShouldBe(2);
        gate.Free.ShouldBe(0);

        for (var done = 0; done < 4; done++)
        {
            // Let the longest-inside one go: exactly the next waiter comes in, never two over the cap.
            runs.LetOf(inside.Dequeue()).TrySetResult();
            inside.Enqueue(await runs.Order.Reader.ReadAsync(Ct).AsTask().WaitAsync(Bound, Ct));
            runs.Inside.ShouldBeLessThanOrEqualTo(2);
        }
        foreach (var id in inside)
        {
            runs.LetOf(id).TrySetResult();
        }
        await Task.WhenAll(tasks).WaitAsync(Bound, Ct);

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
        await runs.EnteredOf(0).Task.WaitAsync(Bound, Ct);
        await runs.EnteredOf(1).Task.WaitAsync(Bound, Ct);
        gate.Free.ShouldBe(0);

        Task command;
        using (ProcessGate.Foreground())
        {
            command = runs.RunAsync(gate, 2, Spending, Ct);
        }
        await runs.EnteredOf(2).Task.WaitAsync(Bound, Ct);
        runs.Inside.ShouldBe(3);
        gate.Free.ShouldBe(0);

        foreach (var id in new[] { 0, 1, 2 })
        {
            runs.LetOf(id).TrySetResult();
        }
        await Task.WhenAll(background.Append(command)).WaitAsync(Bound, Ct);
        gate.Free.ShouldBe(2);
    }

    [Fact]
    public async Task ACallCancelledWhileWaitingTakesNoSlotAndLeavesNoneTaken()
    {
        var gate = new GhCallGate(1);
        var runs = new Runs();
        var holder = ProcessGate.Run(() => runs.RunAsync(gate, 0, Spending, Ct));
        await runs.EnteredOf(0).Task.WaitAsync(Bound, Ct);

        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var waiter = ProcessGate.Run(() => runs.RunAsync(gate, 1, Spending, cancel.Token));
        waiter.IsCompleted.ShouldBeFalse();
        cancel.Cancel();
        await Should.ThrowAsync<OperationCanceledException>(() => waiter.WaitAsync(Bound, Ct));
        runs.Entered.ContainsKey(1).ShouldBeFalse();
        gate.Free.ShouldBe(0);

        runs.LetOf(0).TrySetResult();
        await holder.WaitAsync(Bound, Ct);
        gate.Free.ShouldBe(1);

        // The slot still works for the next call: the cancelled one left nothing behind.
        var next = ProcessGate.Run(() => runs.RunAsync(gate, 2, Spending, Ct));
        await runs.EnteredOf(2).Task.WaitAsync(Bound, Ct);
        runs.LetOf(2).TrySetResult();
        await next.WaitAsync(Bound, Ct);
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
        await runs.EnteredOf(0).Task.WaitAsync(Bound, Ct);
        gate.Free.ShouldBe(0);

        var probe = ProcessGate.Run(() => runs.RunAsync(gate, 1, GhBudget.ProbeArgs, Ct));
        var rest = ProcessGate.Run(() => runs.RunAsync(gate, 2, ["api", "repos/o/r/releases"], Ct));
        await runs.EnteredOf(1).Task.WaitAsync(Bound, Ct);
        await runs.EnteredOf(2).Task.WaitAsync(Bound, Ct);
        gate.Free.ShouldBe(0);

        foreach (var id in new[] { 0, 1, 2 })
        {
            runs.LetOf(id).TrySetResult();
        }
        await Task.WhenAll(holder, probe, rest).WaitAsync(Bound, Ct);
        gate.Free.ShouldBe(1);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task AWaiterQueuedWhenGitHubRefusesIsAnsweredAsRefusedAndTakesNoSlot()
    {
        var gate = new GhCallGate(1);
        var budget = new GhBudget(new Clock(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero)));
        var holder = await gate.EnterAsync(Spending, budget, Ct);
        holder.Held.ShouldBeNull();
        gate.Free.ShouldBe(0);

        // A second call passed the budget's check and waits behind the full cap (called here, not on the pool, so it is waiting
        // on the semaphore before the next line: the refusal below comes after its first check).
        var waiter = gate.EnterAsync(Spending, budget, Ct);
        waiter.IsCompleted.ShouldBeFalse();

        // The running call is refused: the budget holds, and the slot comes free.
        budget.Saw(Spending, 1, "You have exceeded a secondary rate limit").ShouldBeTrue();
        holder.Dispose();

        using var entry = await waiter.WaitAsync(Bound, Ct);
        entry.Held.ShouldNotBeNull().ShouldContain("secondary rate limit");
        gate.Free.ShouldBe(1);

        // A call that comes now is answered at once, with no wait for a slot.
        using var later = await gate.EnterAsync(Spending, budget, Ct);
        later.Held.ShouldNotBeNull();
        gate.Free.ShouldBe(1);
    }

    /// <summary>
    /// The two gh runners go through the gate with the budget, and before gh starts: deleting the gate from either leaves every
    /// in-memory test green, so this scan pins it (#1503).
    /// </summary>
    [Theory]
    [Trait("Category", "Invariant")]
    [InlineData("Pilot.Node/Flights/LegTools.GhRun.cs", "RunAsync")]
    [InlineData("Pilot.Node/Flights/GhCli.Ideas.cs", "RunBytesAsync")]
    public void TheGhRunnersEnterTheGateWithTheBudgetBeforeGhStarts(string file, string method)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Pilot.slnx")))
        {
            dir = dir.Parent;
        }
        var root = dir ?? throw new InvalidOperationException("no folder above the test's holds Pilot.slnx");
        var text = File.ReadAllText(Path.Combine(root.FullName, file));
        var at = text.IndexOf($"> {method}(", StringComparison.Ordinal);
        at.ShouldBeGreaterThan(-1, $"{file} has no {method}");
        var gate = text.IndexOf("GhGate.EnterAsync(args, NodeTraffic.Shared.GhBudget,", at, StringComparison.Ordinal);
        var start = text.IndexOf("NodeTraffic.Shared.StartAsync(\"gh\"", at, StringComparison.Ordinal);
        gate.ShouldBeGreaterThan(-1, $"{method} in {file} does not enter GhGate with the budget");
        start.ShouldBeGreaterThan(gate, $"{method} in {file} starts gh before it enters GhGate");
    }

    [Fact]
    public void ANodeHoldsTheGateWithTheDefaultCapOfTwo()
    {
        new NodeTraffic().GhGate.Cap.ShouldBe(GhCallGate.DefaultCap);
        GhCallGate.DefaultCap.ShouldBe(2);
    }
}
