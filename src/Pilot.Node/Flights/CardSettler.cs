using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Closes an open card once the node sees the fact that settles it, without anybody asking (pilot #2220): the fact its raiser said
/// (<see cref="CardRow.SettledBy"/>), else what <see cref="StaleCards"/> can check for a flight's or a PR's card. It looks when something changed,
/// from what the node holds alone, and once a minute, when GitHub and the peers are asked too: at most every <see cref="AskEvery"/> for a card and
/// not while <see cref="OutsideHeld"/>. A held card is left alone until it is to be shown (<see cref="ShowHeld"/>).
/// </summary>
/// <remarks>
/// A sink on <see cref="NodeState.Subscribe"/> only signals a channel (the state calls it under its lock); one consumer awaits it off that lock,
/// as <see cref="Toasts.Toaster"/> does. <see cref="LookAsync"/> is one look, public so a test drives it with no timing at all.
/// </remarks>
public sealed class CardSettler(NodeState state, StaleCards stale, CardFacts facts, TimeProvider time) : IHostedService, IAsyncDisposable
{
    /// <summary>How often the slow look runs.</summary>
    public static readonly TimeSpan SlowEvery = TimeSpan.FromMinutes(1);

    /// <summary>The least time between two asks of GitHub or a peer for one card.</summary>
    public static readonly TimeSpan AskEvery = TimeSpan.FromMinutes(5);

    /// <summary>How long changes gather before the look that follows them.</summary>
    public static readonly TimeSpan DefaultGather = TimeSpan.FromSeconds(1);

    /// <summary>How long changes gather before the look that follows them; <see cref="DefaultGather"/> unless a test says otherwise.</summary>
    public TimeSpan Gather { get; init; } = DefaultGather;

    private const string Saw = "the node saw the fact that settles it";

    /// <summary>Whether GitHub and the peers are not to be asked now (the GitHub budget or an outage); never when unset.</summary>
    public Func<bool> OutsideHeld { get; init; } = () => false;

    /// <summary>Where a failed look is said.</summary>
    public Action<string>? Log { get; init; }

    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly SemaphoreSlim _look = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _asked = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly Dictionary<string, Task> _showing = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private IDisposable? _subscription;
    private Task? _run;
    private int _disposed;

    /// <summary>
    /// One look at the open cards: closes each whose fact holds, one Handled line each. With <paramref name="slow"/>, GitHub and the peers are asked
    /// too, for a card not asked within <see cref="AskEvery"/>.
    /// </summary>
    public async Task LookAsync(bool slow, CancellationToken cancellationToken = default)
    {
        await _look.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var open = state.Cards(openOnly: true).Where(c => c.Held is null or { By: CardHeld.Retry }).OrderBy(c => c.At).ToList();
            var live = open.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var gone in _asked.Keys.Where(id => !live.Contains(id)).ToList())
            {
                _asked.Remove(gone);
            }
            state.Retries?.Forget(live);
            lock (_lock)
            {
                foreach (var gone in _showing.Where(s => s.Value.IsCompleted && !live.Contains(s.Key)).Select(s => s.Key).ToList())
                {
                    _showing.Remove(gone);
                }
            }
            var scanned = facts.Scan();
            foreach (var card in open)
            {
                var now = time.GetUtcNow();
                var ask = slow && !OutsideHeld() && !(_asked.TryGetValue(card.Id, out var last) && now - last < AskEvery);
                if (ask)
                {
                    _asked[card.Id] = now;
                }
                if (await SettleAsync(card, ask, scanned, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }
                if (card.Held is not null)
                {
                    LookAtRetry(card);
                }
                else
                {
                    HoldAgain(card);
                }
            }
        }
        finally
        {
            _look.Release();
        }
    }

    // A card held for a retry: closed when the retry settled it, held while one goes on (up to PrReviews.WaitEscalateAfter), else shown.
    private void LookAtRetry(CardRow card)
    {
        if (state.Retries is not { } retries)
        {
            state.ReleaseRetry(card.Id, "nothing tries it any more");
        }
        else if (retries.Settled(card) is { } said)
        {
            stale.Close(card, new StaleCards.Found("", "A card", said, null), Saw);
        }
        else if (retries.Trying(card.Kind, card.Subject, card.Detail, card.Choices, card) is not { } trying)
        {
            state.ReleaseRetry(card.Id, "nothing tries it any more");
        }
        else if (time.GetUtcNow() - card.At >= PrReviews.WaitEscalateAfter)
        {
            state.ReleaseRetry(card.Id, $"held {PrReviews.WaitEscalateAfter.TotalHours:0} hours, and still: {trying}");
        }
    }

    // A shown card of a merge queue is held again once another try goes, such as a fix sent round or reviewed.
    private void HoldAgain(CardRow card)
    {
        if (state.Retries is { } retries && CardRetries.HoldsAgain(card.Kind) && time.GetUtcNow() - card.At < PrReviews.WaitEscalateAfter
            && retries.Trying(card.Kind, card.Subject, card.Detail, card.Choices, card) is { } trying)
        {
            state.HoldForRetry(card.Id, trying);
        }
    }

    // Closes the card when its fact holds; false when it stays.
    private async Task<bool> SettleAsync(CardRow card, bool askOutside, Lazy<RepoInfo[]>? scanned, CancellationToken cancellationToken)
    {
        if (card.SettledBy is { } fact)
        {
            return await facts.HoldsAsync(fact, card.At, askOutside, cancellationToken, scanned).ConfigureAwait(false) is { } said
                && stale.Close(card, new StaleCards.Found("", "A card", said, null), Saw);
        }
        var (found, _) = await stale.CheckAsync(card, askOutside, cancellationToken, unasked: true).ConfigureAwait(false);
        return found is not null && stale.Close(card, found, Saw);
    }

    /// <summary>
    /// Shows a held card (<see cref="NodeState.ShowHeldCard"/>), unless the fact it says settles it holds already: then it closes with its one line.
    /// A card with no fact is shown at once.
    /// </summary>
    public void ShowHeld(string id, string why)
    {
        if (state.FindCard(id) is not { State: CardState.Open, Held: not null, SettledBy: not null } card)
        {
            state.ShowHeldCard(id, why);
            return;
        }
        lock (_lock)
        {
            if (_showing.TryGetValue(id, out var running) && !running.IsCompleted)
            {
                return;
            }
            _showing[id] = SettleOrShowAsync(card, why);
        }
    }

    private async Task SettleOrShowAsync(CardRow card, string why)
    {
        try
        {
            if (await SettleAsync(card, !OutsideHeld(), null, _stop.Token).ConfigureAwait(false))
            {
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Unknown is never a yes: what could not be checked is shown.
            Log?.Invoke($"card settler: {card.Id} could not be checked ({ex.Message})");
        }
        state.ShowHeldCard(card.Id, why);
    }

    /// <summary>Waits for every held card asked to be shown so far.</summary>
    public Task SettledAsync()
    {
        lock (_lock)
        {
            return Task.WhenAll(_showing.Values.ToArray());
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _subscription = state.Subscribe(since: null, stream: null, new Sink(this));
        _run = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => DisposeAsync().AsTask();

    private async Task RunAsync(CancellationToken cancel)
    {
        using var minute = new PeriodicTimer(SlowEvery, time);
        var tick = minute.WaitForNextTickAsync(cancel).AsTask();
        var changed = _signal.Reader.ReadAsync(cancel).AsTask();
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                var first = await Task.WhenAny(tick, changed).ConfigureAwait(false);
                var slow = first == tick;
                if (slow)
                {
                    await tick.ConfigureAwait(false);
                    tick = minute.WaitForNextTickAsync(cancel).AsTask();
                }
                else
                {
                    await changed.ConfigureAwait(false);
                    await Task.Delay(Gather, time, cancel).ConfigureAwait(false);
                    _signal.Reader.TryRead(out _);
                    changed = _signal.Reader.ReadAsync(cancel).AsTask();
                }
                try
                {
                    await LookAsync(slow, cancel).ConfigureAwait(false);
                }
                // Only this settler's own stop leaves the loop: a look cancelled by a time limit of its own is a failed look.
                catch (Exception ex) when (ex is not OutOfMemoryException && (ex is not OperationCanceledException || !cancel.IsCancellationRequested))
                {
                    Log?.Invoke($"card settler: a look failed ({ex.Message})");
                }
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _subscription?.Dispose();
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_run is { } run)
        {
            await run.ConfigureAwait(false);
        }
        _stop.Dispose();
        _look.Dispose();
    }

    private sealed class Sink(CardSettler owner) : INodeEventSink
    {
        public int Capacity => int.MaxValue;

        public bool TryWrite(byte[] message)
        {
            owner._signal.Writer.TryWrite(true);
            return true;
        }

        bool INodeEventSink.TryWriteSnapshot(SnapshotEvent snapshot)
        {
            owner._signal.Writer.TryWrite(true);
            return true;
        }

        public void Overflowed()
        {
        }
    }
}
