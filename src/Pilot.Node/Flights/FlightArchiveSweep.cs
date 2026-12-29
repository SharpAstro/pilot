using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Archives landed flights on its own (PIL1083): every <see cref="Interval"/> each flight landed longer ago than the
/// <see cref="NodeSettings.ArchiveLandedAfterKey"/> setting is archived when <see cref="FlightArchiver.WhyNotAsync"/> says nothing holds it,
/// a few at a time with the state's lock released between flights and a pause between batches, so a store with hundreds of landed flights
/// never holds startup or the stream. A flight held back gets one Handled line naming why, repeated only when the reason changes. The summary
/// line of a sweep says what it archived, and the held part ('held back N: ...') only when it is due (#1701): it differs from the held part last
/// said, or a day has passed since it was said, so a long-lived hold-back is said once a day at most, not with every flight archived. After a sweep
/// archived something the connection release runs, so a flight held on one is let go.
/// </summary>
public sealed class FlightArchiveSweep(NodeState state, FlightArchiver archiver, FlightCommander flights, TimeProvider time) : BackgroundService
{
    /// <summary>What the Handled line is.</summary>
    public const string HeldKind = "archive-held";

    /// <summary>What the one summary Handled line of a sweep is.</summary>
    public const string SummaryKind = "archive-sweep";

    /// <summary>How often the node sweeps.</summary>
    public TimeSpan Interval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>How long after the start the first sweep waits, so starting never competes with it.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How many flights one batch archives before the sweep pauses.</summary>
    public int Batch { get; init; } = 10;

    /// <summary>The pause between batches.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>How long a flight stays landed before it is archived, read at each sweep; null is off.</summary>
    public Func<TimeSpan?> After { get; init; } = () => NodeSettings.DefaultArchiveLandedAfter;

    /// <summary>Told after a batch archived flights, so the node's row (its archived count) follows at once.</summary>
    public Action? Archived { get; init; }

    public TextWriter Error { get; set; } = TextWriter.Null;

    // What each held-back flight was last told, so a sweep repeats a line only when its reason changes.
    private string? _lastHeld;
    private DateTimeOffset _lastHeldAt;
    private bool _heldSeeded;
    private static readonly TimeSpan HeldSaidAgainAfter = TimeSpan.FromDays(1);
    private readonly Dictionary<string, string> _told = new(StringComparer.OrdinalIgnoreCase);

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            await Task.Delay(StartDelay, time, stopping);
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    await SweepAsync(stopping);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
                {
                    await Error.WriteLineAsync($"flight archive sweep failed: {ex.Message}");
                }
                await Task.Delay(Interval, time, stopping);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    /// <summary>One sweep; returns how many flights it archived.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        // A landed row stored with a merge-queue note (older nodes left it) is healed first, so it is not refused for ever.
        foreach (var stale in state.Flights().Where(f => f.State == FlightState.Landed && f.MergeQueue is not null).Select(f => f.Code).ToList())
        {
            state.UpdateFlight(stale, f => f with { MergeQueue = null });
        }
        if (After() is not { } after)
        {
            return 0;
        }
        var cutoff = time.GetUtcNow() - after;
        var due = state.Flights()
            .Where(f => f.State == FlightState.Landed && AgeFrom(f) <= cutoff)
            .OrderBy(AgeFrom)
            .Select(f => f.Code)
            .ToList();
        // A flight that left without being archived (reopened, removed) is no longer one the sweep holds back, so its told line goes.
        var landed = state.Flights().Where(f => f.State == FlightState.Landed).Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var gone in _told.Keys.Where(k => !landed.Contains(k)).ToList())
        {
            _told.Remove(gone);
        }
        var archived = 0;
        var heldBy = new Dictionary<string, int>(StringComparer.Ordinal);
        var inBatch = 0;
        foreach (var code in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Looked up again: it may have moved or been archived since the list was made.
            if (state.Flights().FirstOrDefault(f => f.Code == code) is not { State: FlightState.Landed } flight)
            {
                continue;
            }
            try
            {
                if (await archiver.WhyNotGroupedAsync(flight, cancellationToken) is var (group, why))
                {
                    heldBy[group] = heldBy.GetValueOrDefault(group) + 1;
                    Say(flight, why);
                    continue;
                }
                state.ArchiveFlight(code);
                _told.Remove(code);
                archived++;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // One flight that cannot be judged or archived (a vanished repo folder, a store fault) never stops the ones after it.
                await Error.WriteLineAsync($"flight archive sweep: {code} not archived: {ex.Message}");
                heldBy["an error"] = heldBy.GetValueOrDefault("an error") + 1;
                continue;
            }
            if (++inBatch >= Batch)
            {
                inBatch = 0;
                Archived?.Invoke();
                if (Pause > TimeSpan.Zero)
                {
                    await Task.Delay(Pause, time, cancellationToken);
                }
                else
                {
                    await Task.Yield();
                }
            }
        }
        if (archived > 0)
        {
            Archived?.Invoke();
            await flights.ReleaseLandedConnectionsAsync(cancellationToken);
        }
        var held = heldBy.Values.Sum();
        SeedHeld();
        string? heldPart = null;
        var heldDue = false;
        if (held > 0)
        {
            var groups = string.Join(", ", heldBy.OrderByDescending(g => g.Value).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Value} {g.Key}"));
            heldPart = $"{HeldLead} {held}: {groups}";
            var now = time.GetUtcNow();
            heldDue = _lastHeld != heldPart || now - _lastHeldAt >= HeldSaidAgainAfter;
            if (heldDue)
            {
                _lastHeld = heldPart;
                _lastHeldAt = now;
            }
        }
        else
        {
            // Nothing held any more: a later hold is said at once.
            _lastHeld = null;
        }
        if (archived > 0 || heldDue)
        {
            var title = $"archived {archived}";
            if (heldDue)
            {
                title += ", " + heldPart;
            }
            // A held part not due rides in the detail, so a restart can tell a hold it did not repeat from nothing held.
            state.RaiseCard(CardBin.Handled, SummaryKind, "archive", title, detail: !heldDue ? heldPart : null);
        }
        return archived;
    }

    // At the first sweep, what was last said of the held part is read from the store, so a restart does not say it again within the day. The newest
    // summary card says whether a hold stood when it was raised: in its title when it was said, in its detail when it was not due and so kept
    // out of the title; a newest card with neither means nothing was held, so a hold after it is said at once. When it was said is the At of
    // the newest summary card whose title carries the held part.
    private void SeedHeld()
    {
        if (_heldSeeded)
        {
            return;
        }
        _heldSeeded = true;
        var cards = state.Cards().Where(c => c.Kind == SummaryKind).OrderByDescending(c => c.At).ToList();
        if (cards.FirstOrDefault() is not { } newest)
        {
            return;
        }
        var standing = HeldPartOf(newest.Title) ?? (newest.Detail is { } detail && detail.StartsWith(HeldLead, StringComparison.Ordinal) ? detail : null);
        if (standing is null || cards.FirstOrDefault(c => HeldPartOf(c.Title) is not null) is not { } said)
        {
            return;
        }
        _lastHeld = standing;
        _lastHeldAt = said.At;
    }

    private const string HeldLead = "held back";

    private static string? HeldPartOf(string title) =>
        title.IndexOf(HeldLead, StringComparison.Ordinal) is var at and >= 0 ? title[at..] : null;

    // A brought-back flight is as old as its restoring, so the sweep does not take it away again at the next tick.
    private static DateTimeOffset AgeFrom(FlightRow f) =>
        f.RestoredAt is { } restored && restored > (f.LandedAt ?? DateTimeOffset.MinValue) ? restored : f.LandedAt ?? DateTimeOffset.MinValue;

    private void Say(FlightRow flight, string why)
    {
        var title = $"{flight.Code} is not archived yet: {why}";
        if (_told.TryGetValue(flight.Code, out var last) ? last == title
            : state.Cards().Any(c => c.Kind == HeldKind && c.Subject == Verbs.FlightTarget(flight.Code) && c.Title == title))
        {
            _told[flight.Code] = title;
            return;
        }
        _told[flight.Code] = title;
        state.RaiseCard(CardBin.Handled, HeldKind, Verbs.FlightTarget(flight.Code), title);
    }
}
