using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// A small cap on the background gh calls that spend GraphQL points running at once (#1503, cause 2).
/// </summary>
/// <remarks>
/// <para>
/// GitHub's secondary limit punishes concurrency, not only volume: on 2026-11-30 the node was refused with 3,308 and 4,213 of 5,000
/// points left, by bursts of calls in flight together. <see cref="ProcessGate"/> cannot help, since it holds a slot only for the
/// <c>Process.Start</c> call; this gate holds its slot for the <b>whole</b> gh run, from before gh starts until it has ended.
/// </para>
/// <para>
/// Who takes a slot: a call whose flow is not <see cref="ProcessGate.InForeground"/> and whose arguments
/// <see cref="GhBudget.Spends"/> takes. A command's own call is never held behind the cap, and the budget probe (which
/// <see cref="GhBudget.Spends"/> does not take) never waits, since a hold learns its real reset from it. A call
/// <see cref="GhBudget.Holds"/> answers as refused starts nothing, so it is checked before this gate and takes no slot.
/// </para>
/// <para>
/// Left out on purpose: <c>ReleaseFeed</c>'s gh calls read releases over REST, which spend no GraphQL points, so they are not
/// <see cref="GhBudget.Spends"/> and never pass through here.
/// </para>
/// <para>
/// The wait is a <see cref="SemaphoreSlim"/> (no spin, no polling) and honours the caller's cancellation token; the slot is given
/// back by disposing the lease, which the callers do in a <c>using</c>, so a throw, a timeout or a cancel never leaks one.
/// </para>
/// </remarks>
public sealed class GhCallGate
{
    /// <summary>How many background GraphQL gh calls may run at once.</summary>
    public const int DefaultCap = 2;

    private readonly SemaphoreSlim _slots;

    public GhCallGate(int cap = DefaultCap)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(cap, 1);
        Cap = cap;
        _slots = new SemaphoreSlim(cap, cap);
    }

    /// <summary>How many background GraphQL calls may be inside at once.</summary>
    public int Cap { get; }

    /// <summary>How many slots are free now (a test reads it; the node does not).</summary>
    public int Free => _slots.CurrentCount;

    /// <summary>
    /// Waits for a slot when <paramref name="args"/> spend GraphQL points and the flow is a background one; otherwise returns at once with
    /// nothing held. Dispose the lease when the gh run has ended. A cancelled wait throws and takes no slot.
    /// </summary>
    public async Task<IDisposable> EnterAsync(IReadOnlyList<string> args, CancellationToken cancellationToken = default)
    {
        if (ProcessGate.InForeground || !GhBudget.Spends(args))
        {
            return Lease.None;
        }
        await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new Lease(_slots);
    }

    private sealed class Lease(SemaphoreSlim? slots) : IDisposable
    {
        public static readonly Lease None = new(null);

        private SemaphoreSlim? _slots = slots;

        public void Dispose() => Interlocked.Exchange(ref _slots, null)?.Release();
    }
}
