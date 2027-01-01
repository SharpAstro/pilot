using System.Collections.Concurrent;
using System.Globalization;
using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// What holds a session the node starts by itself (a leg's worker, a planner, a reviewer, the watchtower, a compaction's
/// resume): the account's 5-hour window spent past a limit, which a start waits out, saying until when. One gate for every
/// such start, so the limit means the same everywhere (<see cref="RoleModels.StartLimitFor"/>). No figures, or stale ones,
/// hold nothing: a node that cannot see the window must not stop work on a guess.
/// <para>
/// The 7-day window is softer: past <see cref="RoleModels.WeekLimit"/> it rings once per window and holds nothing, as a
/// week spent is the controller's to weigh (SE1 read 99 % on 23 Oct, 2026), not a wait of days the node could end for them.
/// </para>
/// <para>
/// An open <see cref="TurnOutage"/> (<see cref="Outage"/>) holds a start too, with a Handled card saying it waits for sessions to take turns
/// again, so the sweep starts it once the outage ends. One start, the oldest asking, is let through every <see cref="TurnOutage.ProbeEvery"/>
/// as a probe: the node has no other way to find out that turns are back than a session taking one (PIL791).
/// </para>
/// <para>
/// A session that ran a moment before (a watchtower that ended with nobody asking) is held by less (<see cref="HoldComeBack"/>, #2301).
/// </para>
/// </summary>
public sealed class StartGate(NodeState state, TimeProvider time)
{
    /// <summary>The card that says the 7-day window is nearly spent.</summary>
    public const string WeekKind = "usage-week";

    /// <summary>How old the figures may be and still count: a status line that wrote nothing for longer says nothing.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(30);

    // By what waits: the identity of the hold last said for it (unix seconds of its window's reset, a limit's until, an outage's start)
    // and the highest rank said within that identity (blind 0 < projection 1 < plain 2). The line is kept per start and window across
    // sweeps, later guards that let the start go for a sweep, and restarts: a call that finds no hold forgets nothing, and a key with
    // no entry reads the Handled cards the journal restores (their Cause is "key:identity:rank"). An entry goes once its window has
    // reset (an outage's once that outage ended or another opened); dropping one early costs only the card read, never a second line.
    private readonly ConcurrentDictionary<string, Said> _said = new(StringComparer.Ordinal);

    // By key: the Handled cards that said it, so a start taken can mark them without reading the whole card store (index built once from the
    // cards, which covers lines said before a restart, then kept as lines are raised). Entries go with Taken, or once a week's window is
    // surely over.
    private readonly Dictionary<string, Rung> _rung = new(StringComparer.Ordinal);
    private bool _indexed;
    private readonly object _rungLock = new();

    private sealed class Rung
    {
        public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset Newest { get; set; }
    }

    /// <summary>The outcome a Handled line gets when its start was taken: later holds of the same key in the same window are new waits, and a restart reads that back.</summary>
    public const string TakenOutcome = "start taken";

    private static readonly TimeSpan RungKeptFor = TimeSpan.FromDays(8);

    private readonly record struct Said(long Identity, int Rank, DateTimeOffset Ends, bool Outage, bool Reboot = false);
    private DateTimeOffset? _weekRung;

    /// <summary>Whether sessions take turns at all (PIL791): while an outage is open every start waits but one probe per <see cref="TurnOutage.ProbeEvery"/>. Null holds nothing on it.</summary>
    public TurnOutage? Outage { get; set; }

    /// <summary>
    /// Why an open turn outage holds the start asking under <paramref name="key"/>: nothing takes a turn, so a fresh session would show none either.
    /// Null when no outage is open, or when this start is the probe the outage lets through to find out whether turns are back. The reset is the
    /// outage's start, so a hold says itself once per outage.
    /// </summary>
    public StartHeld? CheckOutage(string key) =>
        OutageHold() is { } held && Outage is { } outage && !outage.Probe(key, time.GetUtcNow()) ? held : null;

    /// <summary>
    /// What an open turn outage says to a start that is not its probe; null when none is open. Only reads the outage, so a page can ask it as often
    /// as it likes: <see cref="CheckOutage"/> would count each read as a start asking and spend the probe on it.
    /// </summary>
    public StartHeld? OutageHold() =>
        Outage is { Since: { } since }
            ? new StartHeld($"sessions are not taking turns since {since.ToLocalTime():HH:mm}, so it waits until they take turns again", since)
            : null;

    /// <summary>The <see cref="HoldRow.Kind"/> of the 5-hour hold the gate puts on the snapshot.</summary>
    public const string GateHoldKind = "start gate";

    /// <summary>The 5-hour share at which <see cref="CurrentHold"/> says the gate holds; the node sets the start limit of normal repos.</summary>
    public double StatusLimit { get; init; } = 90;

    /// <summary>
    /// The hold in force for the snapshot, from live state: an open account limit, else the 5-hour window at <see cref="StatusLimit"/>; null when
    /// none holds. The same whichever start asks, so the snapshot's hold never flips with a caller's own limit.
    /// </summary>
    public HoldRow? CurrentHold() =>
        Outage is { LimitUntil: { } until } o && o.LimitSayAt(time.GetUtcNow()) is { } say ? new HoldRow { Kind = TurnOutage.LimitHoldKind, Until = until, Why = say }
        : Check(StatusLimit) is { } five ? new HoldRow { Kind = GateHoldKind, Until = five.Resets, Why = five.Say, Projected = five.Projected ? true : null } : null;

    /// <summary>The reboot request that, while it stands, holds every start (#916); null holds nothing on it.</summary>
    public RebootHold? Reboot { get; set; }

    /// <summary>Why a known account limit (<see cref="TurnOutage.OpenLimit"/>) holds every start until its reset, keyed on that reset so it is said once; null when none is open.</summary>
    public StartHeld? CheckLimit(string? model = null)
    {
        // A reboot request that stands holds every start, asked first and spending no outage probe (#916).
        if (Reboot?.Held is { } reboot)
        {
            return reboot;
        }
        if (Outage is { LimitUntil: { } until } o && o.LimitSayAt(time.GetUtcNow()) is { } say)
        {
            return new StartHeld(say, until);
        }
        // A model's own cap (PIL1510) holds only a start on the capped family; a start that names no model is held by no cap.
        return model is not null && Outage?.CapOf(Verbs.ModelFamily(model), time.GetUtcNow()) is { } cap ? new StartHeld(cap.Say, cap.Until) : null;
    }

    /// <summary>
    /// How far back the burn rate looks: the oldest reading of the same window in this span to the newest. Long enough to smooth the status line's
    /// whole-percent steps, short enough that a pace that has dropped stops holding starts within a quarter of an hour.
    /// </summary>
    public static readonly TimeSpan RateLooksBack = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The least the two readings of a rate may be apart: a percent step over a minute or two is no pace, so a node just started with no readings kept (a restart reads them back from its data folder, #1459) holds on the current figure alone until it has this much.
    /// </summary>
    public static readonly TimeSpan RateNeedsSpan = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The least the window may have risen between the two readings of a rate, in points: the status line reads whole percents, so one step
    /// of a point is a rounding, not a pace, and near the top of a window it alone would project past the limit.
    /// </summary>
    public const double RateNeedsRise = 2;

    /// <summary>
    /// Whether the window's pace holds a start (<see cref="NodeSettings.FiveHourPaceKey"/>), read at each check so a change of the setting is in force at once.
    /// False holds a start only once the window is spent to the limit: neither the projection of its recent pace nor the blind hold of a node with no
    /// pace yet holds one. The owner, 2026-12-21: a 15-minute burst at 10 % of a fresh window projected 118 % and held every start for hours.
    /// </summary>
    public Func<bool> Pace { get; init; } = () => NodeSettings.FiveHourPaceDefault;

    /// <summary>When the node started, so a gate with no pace of the window yet holds starts for <see cref="BlindFor"/> (#1459); null holds no blind start.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>How long after <see cref="StartedAt"/> the gate holds for want of a pace: the usage is read every 2 minutes, so 5 minutes of readings come at about the 6-minute read; 10 leaves room for a missed one and bounds the hold if reads fail.</summary>
    public static readonly TimeSpan BlindFor = TimeSpan.FromMinutes(10);

    /// <summary>How many points under the limit the blind hold starts: the restarts of 2026-11-28 that released held starts were at 78 % and 94 to 96 %, inside 65 % for a 90 % limit and 73 % for 98 %.</summary>
    public const double BlindMargin = 25;

    /// <summary>The 5-hour window's length: it began this long before its reset.</summary>
    public static readonly TimeSpan FiveHourLength = TimeSpan.FromHours(5);

    /// <summary>
    /// How far into the 5-hour window its own average has a say (the owner, 2026-12-15). From here the average since the window began is a steady
    /// guide, and a burst over the last quarter of an hour holds a start only if the average heads past the limit too: SE1 at 09:22 was 48 %
    /// spent with 3 h 12 min of the window gone (the status line green, under an even pace), and an investigator's two-minute burst read as
    /// 0.5 % a minute held the node's starts as heading for 100 %. The average holds nothing alone: a window spent ahead of pace with nothing
    /// running lately (94 % with 2 h left) goes on as it did.
    /// </summary>
    public static readonly TimeSpan AverageFrom = TimeSpan.FromMinutes(150);

    /// <summary>The window's end game: in its last hour the recent rate (<see cref="RateLooksBack"/>) holds alone again, as there is no room left to take a burst.</summary>
    public static readonly TimeSpan EndGameWithin = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Why the 5-hour window holds a start at <paramref name="limit"/> percent, now or at its pace before its reset, and until when; null when it does
    /// not. The pace is the recent rate; between the window's first <see cref="AverageFrom"/> and its last <see cref="EndGameWithin"/> its own
    /// average since it began must head past the limit as well.
    /// </summary>
    public StartHeld? Check(double limit)
    {
        var now = time.GetUtcNow();
        if (state.Usage() is not { FiveHour: { } window } usage || now - usage.ReadAt >= FreshFor || window.ResetsAt is not { } resets || resets <= now)
        {
            return null;
        }
        if (window.UsedPercent >= limit)
        {
            return new StartHeld(
                string.Create(CultureInfo.InvariantCulture, $"the 5-hour window is {window.UsedPercent:0} % spent (the limit is {limit:0} %); it goes on after {resets.ToLocalTime():HH:mm}"),
                resets);
        }
        // With the pace off (five-hour-pace off), only the plain limit above holds: no projection, and no blind hold for want of one.
        if (!Pace())
        {
            return null;
        }
        var readings = state.FiveHourReadings();
        FiveHourReading? from = null;
        var span = TimeSpan.Zero;
        if (readings.Count > 0)
        {
            var newest = readings[^1];
            from = readings.Where(r => newest.At - r.At <= RateLooksBack && (r.ResetsAt - resets).Duration() <= TurnOutage.WindowTolerance)
                .Cast<FiveHourReading?>().FirstOrDefault();
            span = from is { } first ? newest.At - first.At : TimeSpan.Zero;
        }
        if (span < RateNeedsSpan)
        {
            // No pace yet. A node just started, with the window near its limit, holds until the readings give one, for BlindFor at most.
            return StartedAt is { } started && now - started < BlindFor && window.UsedPercent >= limit - BlindMargin
                ? new StartHeld(
                    string.Create(CultureInfo.InvariantCulture, $"the node started at {started.ToLocalTime():HH:mm} and has no pace of the 5-hour window yet ({window.UsedPercent:0} % spent, the limit is {limit:0} %); it goes on once it has {RateNeedsSpan.TotalMinutes:0} minutes of readings, by {(started + BlindFor).ToLocalTime():HH:mm} at the latest"),
                    started + BlindFor,
                    Projected: true,
                    Window: resets,
                    Blind: true)
                : null;
        }
        var newestReading = readings[^1];
        if (from is not { } begin || newestReading.UsedPercent - begin.UsedPercent < RateNeedsRise)
        {
            return null;
        }
        var rate = Math.Max(0, (newestReading.UsedPercent - begin.UsedPercent) / span.TotalMinutes);
        var projected = window.UsedPercent + rate * Math.Max(0, (resets - now).TotalMinutes);
        if (projected < limit)
        {
            return null;
        }
        // Past AverageFrom and before the end game, the window's own average must head past the limit too, or the burst holds nothing.
        var began = resets - FiveHourLength;
        var gone = now - began;
        var left = resets - now;
        var onAverage = "";
        if (gone >= AverageFrom && left > EndGameWithin)
        {
            var average = window.UsedPercent / gone.TotalMinutes;
            if (window.UsedPercent + average * left.TotalMinutes < limit)
            {
                return null;
            }
            onAverage = string.Create(CultureInfo.InvariantCulture, $", and {average:0.0} % a minute on average since {began.ToLocalTime():HH:mm}");
        }
        return new StartHeld(
            string.Create(CultureInfo.InvariantCulture, $"the 5-hour window is {window.UsedPercent:0} % spent and heading for {Math.Min(projected, 100):0} % before {resets.ToLocalTime():HH:mm} at {rate:0.0} % a minute{onAverage} (the limit is {limit:0} %); it goes on when the pace drops, or after {resets.ToLocalTime():HH:mm}"),
            resets,
            Projected: true);
    }

    /// <summary>
    /// Why the 7-day window holds a start: it is spent faster than an even pace, used % above elapsed % plus <paramref name="margin"/>
    /// points. Null when the margin is null (off or exempt), the figures are missing or stale, or the pace has been caught up with.
    /// <see cref="StartHeld.Resets"/> is the window's reset (what a hold says itself once per); the words say when an idle account catches up.
    /// </summary>
    public StartHeld? CheckPace(double? margin)
    {
        var now = time.GetUtcNow();
        if (margin is not { } points || state.Usage() is not { SevenDay: { } week } usage || now - usage.ReadAt >= FreshFor
            || week.ResetsAt is not { } resets || resets <= now)
        {
            return null;
        }
        var length = TimeSpan.FromDays(7);
        var begun = resets - length;
        var elapsed = Math.Clamp((now - begun) / length * 100, 0, 100);
        if (week.UsedPercent <= elapsed + points)
        {
            return null;
        }
        var lifts = begun + length * ((week.UsedPercent - points) / 100);
        // Resets is the window's own reset, not the lift time: the lift moves with every point spent, and a hold says itself once.
        return new StartHeld(
            string.Create(CultureInfo.InvariantCulture, $"the 7-day window is {week.UsedPercent:0} % spent but only {elapsed:0} % elapsed (the pace margin is {points:0} points); it goes on once the pace catches up, about {lifts.ToLocalTime():ddd HH:mm}"),
            resets);
    }

    /// <summary>
    /// Whether a start waits: false lets it go. Held, one Handled card of <paramref name="kind"/> says
    /// <paramref name="what"/> (<c>TIA1 waits to start its reviewer</c>) and why, with until when, once per start and window however
    /// often it is asked, whether the hold flickers off between asks, a later guard lets the start go for a sweep, or the node restarts
    /// (the line is read back from the Handled cards); the start is the caller's to take again once the window has reset. The week's ring is rung either way.
    /// </summary>
    public bool Hold(string key, double limit, double weekLimit, string kind, string subject, string what, double? paceMargin = null, string? model = null) =>
        HoldBecause(key, limit, weekLimit, kind, subject, what, paceMargin, model) is not null;

    /// <summary>
    /// What <see cref="HoldBecause"/> would hold a start on right now, in its order, read-only: for a reader that must not take or say a start (#2075).
    /// It rings no week, refreshes no hold, prunes nothing, raises no card, writes no said line, and never asks <see cref="CheckOutage"/>, which
    /// would spend the outage's probe; an open outage answers with <see cref="OutageHold"/>'s words instead.
    /// </summary>
    public StartHeld? WouldHold(double limit, double? paceMargin = null, string? model = null) =>
        CheckLimit(model) ?? Check(limit) ?? CheckPace(paceMargin) ?? OutageHold();

    /// <summary>
    /// <see cref="Hold"/> that says why: the <see cref="StartHeld"/> that holds the start, or null when it goes ahead. The Handled card is
    /// raised once per start and window as for <see cref="Hold"/>: a hold of the same identity says itself again only when it rises in rank
    /// (blind, then projection, then plain), and a start is taken only when the caller says so (<see cref="Taken"/>), as a later guard may still hold what the gate let through.
    /// </summary>
    public StartHeld? HoldBecause(string key, double limit, double weekLimit, string kind, string subject, string what, double? paceMargin = null, string? model = null)
    {
        RingWeek(weekLimit);
        // The windows first: they say a time they end; the outage is asked last so its probe is only used up by a start nothing else holds.
        // The hold on the snapshot is worked out from live state at one fixed limit (CurrentHold), not from this caller's.
        state.RefreshHold();
        var five = Check(limit);
        Prune(time.GetUtcNow());
        var outage = false;
        var held = CheckLimit(model) ?? five ?? CheckPace(paceMargin);
        if (held is null && (held = CheckOutage(key)) is not null)
        {
            outage = true;
        }
        if (held is null)
        {
            return null;
        }
        Say(key, held, outage, kind, subject, what);
        return held;
    }

    /// <summary>
    /// Whether a session that ran a moment before waits to come back (#2301): the watchtower that ended with nobody asking. The pace of the
    /// window does not hold it, as it is the person's way to reach pilot and one resumed takes no turn until it is told something. It waits
    /// only on what <see cref="CheckLimit"/> holds (a reboot asked for, the account on its limit, a cap of <paramref name="model"/>) and on a
    /// 5-hour or 7-day window read at 100 %. Never on the start limit, the projection, the blind hold, the week's pace or a turn outage, whose
    /// probe it leaves alone. Said on a Handled card once per start and window, as <see cref="Hold"/> says it.
    /// </summary>
    public bool HoldComeBack(string key, double weekLimit, string kind, string subject, string what, string? model = null)
    {
        RingWeek(weekLimit);
        state.RefreshHold();
        Prune(time.GetUtcNow());
        if (WouldHoldComeBack(model) is not { } held)
        {
            return false;
        }
        Say(key, held, false, kind, subject, what);
        return true;
    }

    /// <summary>What <see cref="HoldComeBack"/> would hold on right now, read-only as <see cref="WouldHold"/> is.</summary>
    public StartHeld? WouldHoldComeBack(string? model = null) => CheckLimit(model) ?? CheckSpent();

    // A window read at 100 % with its reset ahead: the account has reached its limit, though no session has run into it yet. The later reset
    // when both are, as that is when it ends.
    private StartHeld? CheckSpent()
    {
        var now = time.GetUtcNow();
        if (state.Usage() is not { } usage || now - usage.ReadAt >= FreshFor)
        {
            return null;
        }
        StartHeld? Spent(UsageWindow? window, string name) =>
            window is { UsedPercent: >= 100, ResetsAt: { } resets } && resets > now
                ? new StartHeld($"the {name} window is spent to 100 %; it goes on after {ClockSay(resets)}", resets)
                : null;
        var five = Spent(usage.FiveHour, "5-hour");
        var seven = Spent(usage.SevenDay, "7-day");
        return five is null || seven is not null && seven.Resets > five.Resets ? seven : five;
    }

    // Says the hold on a Handled card, once per start and window: again only when it rises in rank (blind, then projection, then plain).
    private void Say(string key, StartHeld held, bool outage, string kind, string subject, string what)
    {
        var identity = (held.Window ?? held.Resets).ToUnixTimeSeconds();
        var rank = held.Blind ? 0 : held.Projected ? 1 : 2;
        if (!_said.TryGetValue(key, out var said) || said.Identity != identity)
        {
            // Nothing known for this hold: read the cards a restart restored. Cards raised before this cause existed carry their title as
            // cause, so each held key raises one more line on the update that brought it.
            said = new Said(identity, SaidRank(key, kind, subject, identity), outage || held.Reboot ? DateTimeOffset.MaxValue : held.Window ?? held.Resets, outage, held.Reboot);
        }
        if (rank > said.Rank)
        {
            var card = state.RaiseCard(CardBin.Handled, kind, subject, $"{what}: {held.Say}", summary: SummaryOf(held, kind, subject, what), cause: $"{key}:{identity.ToString(CultureInfo.InvariantCulture)}:{rank.ToString(CultureInfo.InvariantCulture)}");
            Track(key, card);
            said = said with { Rank = rank };
        }
        _said[key] = said;
    }

    // The kinds whose card says more than its title. A watchtower that waits to restart runs meanwhile, so it says nothing of a start.
    private string? SummaryOf(StartHeld held, string kind, string subject, string what) =>
        kind == LegCommander.NextStepKind ? HeldStepSummary(subject)
        : kind != Watchtower.Waits ? null
        : what == Watchtower.StartWaits ? WatchtowerWords.Held(Watchtower.HeldBy(held, new WatchtowerDown(), time.GetUtcNow()), time.GetUtcNow())
        : Watchtower.RestartWaitsSummary;

    /// <summary>The summary of a gate hold of a flight's next step (#1505): said by the gate, so a refused-step ring with no choices (GH006, a refused create) keeps its own words.</summary>
    internal static string HeldStepSummary(string subject) =>
        $"{(subject.StartsWith("flight/", StringComparison.Ordinal) ? subject["flight/".Length..] : subject)} waits for the start gate to let its next step go. The node takes the step by itself once the hold lifts; there is nothing to press.";

    /// <summary>
    /// The start asked under <paramref name="key"/> went ahead: its line ends, so the same key held again later in the same window (a second
    /// review round, a replan, another restart of the watchtower) is said as a new wait. Call it once the start succeeded, never for one a later
    /// guard held or that failed. The Handled cards that said the key get <see cref="TakenOutcome"/>, which the journal keeps, so a node restart
    /// does not bring the old line back as the wait's own. Reads no card store but once per node run, to index the lines already said.
    /// </summary>
    public void Taken(string key)
    {
        _said.TryRemove(key, out _);
        string[] ids;
        lock (_rungLock)
        {
            EnsureIndexed();
            if (!_rung.Remove(key, out var rung))
            {
                return;
            }
            ids = [.. rung.Ids];
        }
        foreach (var id in ids)
        {
            state.NoteOutcome(id, TakenOutcome);
        }
    }

    private void Track(string key, CardRow card)
    {
        lock (_rungLock)
        {
            Add(key, card);
        }
    }

    // Get-or-add the key's rung, add the card and move Newest. The caller holds _rungLock.
    private void Add(string key, CardRow card)
    {
        if (!_rung.TryGetValue(key, out var rung))
        {
            _rung[key] = rung = new Rung();
        }
        rung.Ids.Add(card.Id);
        rung.Newest = card.At > rung.Newest ? card.At : rung.Newest;
    }

    // The cards a restart restored: each Handled card whose cause reads "key:identity:rank". Once, under _rungLock.
    private void EnsureIndexed()
    {
        if (_indexed)
        {
            return;
        }
        _indexed = true;
        foreach (var card in state.Cards())
        {
            if (card.Bin != CardBin.Handled || card.Outcome == TakenOutcome || card.Cause is not { } cause)
            {
                continue;
            }
            var rankAt = cause.LastIndexOf(':');
            var identityAt = rankAt > 0 ? cause.LastIndexOf(':', rankAt - 1) : -1;
            if (identityAt <= 0 || !int.TryParse(cause.AsSpan(rankAt + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _)
                || !long.TryParse(cause.AsSpan(identityAt + 1, rankAt - identityAt - 1), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }
            Add(cause[..identityAt], card);
        }
    }

    // The highest rank a Handled card of this key and identity says, or -1. A card whose start was taken says nothing.
    private int SaidRank(string key, string kind, string subject, long identity)
    {
        var prefix = $"{key}:{identity.ToString(CultureInfo.InvariantCulture)}:";
        var best = -1;
        foreach (var card in state.CardsOf(kind, subject))
        {
            if (card.Outcome == TakenOutcome)
            {
                continue;
            }
            if (card.Cause is { } cause && cause.StartsWith(prefix, StringComparison.Ordinal)
                && int.TryParse(cause.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var rank))
            {
                best = Math.Max(best, rank);
            }
        }
        return best;
    }

    // An entry goes once its window has reset, or its outage has ended or another opened.
    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, said) in _said)
        {
            if (said.Reboot ? Reboot?.Since?.ToUnixTimeSeconds() != said.Identity : said.Outage ? Outage?.Since?.ToUnixTimeSeconds() != said.Identity : said.Ends <= now)
            {
                _said.TryRemove(new KeyValuePair<string, Said>(key, said));
            }
        }
        lock (_rungLock)
        {
            foreach (var (key, rung) in _rung.Where(r => now - r.Value.Newest > RungKeptFor).ToList())
            {
                _rung.Remove(key);
            }
        }
    }

    /// <summary>
    /// What a verb answers when the gate held its start: <c>held until 14:05: the why</c>, the reset as local HH:mm, or ddd HH:mm when it
    /// is not today. A projection hold lifts as soon as the pace drops, so it says <c>held, at the latest until 14:05: the why</c>. One text
    /// for every verb.
    /// </summary>
    public string HeldAnswer(StartHeld held)
    {
        if (held.Reboot)
        {
            return $"held: {held.Say}";
        }
        var when = ClockSay(held.Resets);
        return held.Projected ? $"held, at the latest until {when}: {held.Say}" : $"held until {when}: {held.Say}";
    }

    // A time as local HH:mm, or ddd HH:mm when it is not today.
    private string ClockSay(DateTimeOffset moment)
    {
        var at = moment.ToLocalTime();
        return at.ToString(at.Date == time.GetLocalNow().Date ? "HH:mm" : "ddd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// When the figures were read, for a card's text: <c>figures read 10:40 from the server</c>, and <c>as of 45 min ago, read 10:40 from the
    /// server</c> once they are older than <see cref="FreshFor"/> (<c>as of 2 h ago</c> past an hour, <see cref="UsageRow.Ago"/>), so a card
    /// never states old figures as current. Every card that says when its figures were read says it with this.
    /// </summary>
    public static string ReadSay(UsageRow usage, DateTimeOffset now)
    {
        var age = now - usage.ReadAt;
        var at = usage.ReadAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
        var from = usage.SourceSay() is { } source ? $" from {source}" : "";
        return age < FreshFor ? $"figures read {at}{from}" : $"as of {UsageRow.Ago(age)}, read {at}{from}";
    }

    private CardRow? OpenWeekCard() => state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == WeekKind);

    /// <summary>This node's machine prefix (DE1), which the week card's owner is chosen by; empty raises it here, as before the fleet was considered.</summary>
    public string Machine { get; init; } = "";

    /// <summary>
    /// The peers this node last read, each with the account its usage is read under (the admission's cached view): one card for an account, raised by the node
    /// whose name sorts first among those on it, never one a node (the owner, 2026-11-22: "its also from each node, even though its the same account").
    /// </summary>
    public Func<IEnumerable<(string Name, string? Account)>>? PeerAccounts { get; init; }

    // Whether this node raises the week card for the account its usage is read under: the first by name of this node and the peers on that account.
    private bool OwnsWeekCard(UsageRow usage)
    {
        if (Machine.Length == 0 || usage.Account?.Email is not { Length: > 0 } account || PeerAccounts is null)
        {
            return true;
        }
        var same = PeerAccounts().Where(p => string.Equals(p.Account, account, StringComparison.OrdinalIgnoreCase)).Select(p => p.Name).Append(Machine);
        return string.Equals(same.Min(StringComparer.OrdinalIgnoreCase), Machine, StringComparison.OrdinalIgnoreCase);
    }

    // The card's identity for one account and one window: a card of it closed (dismissed, or closed under the limit) is not raised again in that window.
    private static string WeekCause(UsageRow usage, DateTimeOffset resets) =>
        $"{usage.Account?.Email ?? "account"}:{resets.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// Rings once per account and 7-day window past <paramref name="weekLimit"/>; the start that asked goes ahead. Once: a figure that moves (91, 92, 93 %)
    /// is no new card (each restatement was a new notification), a card dismissed is not raised again in its window (a restart included, by its cause),
    /// and of the nodes on one account only one raises it. A fresh read under the limit closes it.
    /// </summary>
    public void RingWeek(double weekLimit)
    {
        var now = time.GetUtcNow();
        if (state.Usage() is not { SevenDay: { } week } usage || week.ResetsAt is not { } resets || resets <= now)
        {
            return;
        }
        var stale = now - usage.ReadAt >= FreshFor;
        if (!OwnsWeekCard(usage))
        {
            // Another node on this account raises it: this node's own goes, so the person sees one.
            if (OpenWeekCard() is { } theirs)
            {
                state.CloseCard(theirs.Id, "another node on this account shows it", "node");
            }
            return;
        }
        if (OpenWeekCard() is { } open)
        {
            if (!stale && week.UsedPercent < weekLimit)
            {
                state.CloseCard(open.Id, string.Create(CultureInfo.InvariantCulture, $"the 7-day window now reads {week.UsedPercent:0} %, {ReadSay(usage, now)}"), "node");
            }
            return;
        }
        var cause = WeekCause(usage, resets);
        if (stale || week.UsedPercent < weekLimit || _weekRung == resets || state.Cards().Any(c => c.Kind == WeekKind && c.Cause == cause))
        {
            return;
        }
        _weekRung = resets;
        state.CloseCardsAbout(Verbs.NodeTarget, "a new 7-day window", WeekKind);
        Raise(week, resets, weekLimit, usage, now, cause);
    }

    private void Raise(UsageWindow week, DateTimeOffset resets, double weekLimit, UsageRow usage, DateTimeOffset now, string cause)
    {
        // What the card's buttons do is what its text asks (the review of #797: c3530 told the person to pause flights and offered no
        // button to): hold each flying flight the person can spare (the owner's hold, ground), and take no new flights (maintenance).
        var why = string.Create(CultureInfo.InvariantCulture, $"the 7-day window is {week.UsedPercent:0} % spent");
        var flying = state.Flights().Where(f => f.State == FlightState.Flying && f.OnHold is null).OrderBy(f => f.Code, StringComparer.Ordinal).ToList();
        List<CardChoice> choices =
        [
            .. flying.Take(MaxHoldChoices).Select(f => new CardChoice { Label = $"Hold {f.Code}", Verb = Verbs.Ground, Target = Verbs.FlightTarget(f.Code), Args = [why] }),
            new CardChoice { Label = "Take no new flights", Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, "on"] },
        ];
        var more = flying.Count > MaxHoldChoices ? $" {flying.Count - MaxHoldChoices} more flights fly: hold them from their pages." : "";
        state.RaiseCard(CardBin.ForYou, WeekKind, Verbs.NodeTarget, $"The 7-day window is {week.UsedPercent:0} % spent; it resets {resets.ToLocalTime():ddd HH:mm}",
            $"The limit for the week is {weekLimit:0} %, and it only rings: the node still starts sessions of its own, and the 5-hour limit is what holds a start. Usage: {ReadSay(usage, now)}.{more}",
            choices,
            summary: "Nothing stops by itself: hold the flights you can spare, or take no new ones, if the week should last.",
            cause: cause);
    }

    /// <summary>How many flying flights the 7-day card offers to hold, each its own button; the rest are held from their pages.</summary>
    internal const int MaxHoldChoices = 3;
}

/// <summary>
/// A start held by the 5-hour window, the 7-day pace or an outage of turns: why, in words, and when it resets (an outage's start).
/// <paramref name="Projected"/> marks a hold on the 5-hour window's recent pace rather than its figure, which lifts once the pace drops.
/// <paramref name="Window"/> names the window a hold says itself once per when that is not <paramref name="Resets"/> (the blind hold's Resets is
/// its own end; the 5-hour window's reset is its identity), and <paramref name="Blind"/> marks the hold for want of a pace. <paramref name="Reboot"/> marks the hold of a standing reboot request (#916), which says no clock time.
/// </summary>
public sealed record StartHeld(string Say, DateTimeOffset Resets, bool Projected = false, DateTimeOffset? Window = null, bool Blind = false, bool Reboot = false);
