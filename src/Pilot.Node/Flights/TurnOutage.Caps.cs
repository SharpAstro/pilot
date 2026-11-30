using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A model's own cap (PIL1510): a session stopped on a usage limit whose reset is a window the account's fresh figures read under
/// <see cref="LimitEndsBelow"/> was stopped by its model family's own cap (Fable's weekly cap, say), not by the account. It holds no start of
/// another family, so it does not open the outage: <see cref="IsOpen"/>, <see cref="LimitUntil"/> and the start gate's limit keep their
/// account-only meaning, and <see cref="CapOf"/> says what holds a start on the capped family. Kept in memory by family, like the limit.
/// </summary>
public sealed partial class TurnOutage
{
    /// <summary>The kind of the one card a model's cap raises.</summary>
    public const string ModelCapCardKind = "model-cap";

    /// <summary>
    /// Whether this node can start a session on a model family (<see cref="Verbs.ModelFamily"/>): the node sets it from its role ranges
    /// (<see cref="RoleModels.HoldsOnFamily"/>) so a cap's card says what it holds here. Null reads as "may", so the card names the starts.
    /// </summary>
    public Func<string, bool>? Holds { get; init; }

    private sealed class Cap
    {
        public required string Family { get; init; }
        public required DateTimeOffset Until { get; set; }
        public required bool FiveHour { get; set; }
        public required double UsedPercent { get; set; }
        public required DateTimeOffset SeenAt { get; init; }
        public required string? Account { get; init; }
        public required string Why { get; set; }
        public string? CardId { get; set; }
    }

    private sealed record CapSighting(string Family, DateTimeOffset Until, bool FiveHour, double UsedPercent, string Why);

    private readonly Dictionary<string, Cap> _caps = new(StringComparer.Ordinal);

    // When each family's cap last ended by evidence, by figures or widening: a row of that family that began before it opens nothing again.
    private readonly Dictionary<string, DateTimeOffset> _capEndedAt = new(StringComparer.Ordinal);

    /// <summary>Raised with the family when an open cap ends or widens to the account limit, after its card is closed (outside the lock).</summary>
    public event Action<string>? CapEnded;

    private readonly List<string> _capsEnded = [];

    /// <summary>The families on their own cap now, with each one's reset.</summary>
    public IReadOnlyList<(string Family, DateTimeOffset Until)> Caps
    {
        get { lock (_gate) { return _caps.Values.Select(c => (c.Family, c.Until)).OrderBy(c => c.Family, StringComparer.Ordinal).ToList(); } }
    }

    /// <summary>
    /// The cap that holds a start on <paramref name="family"/> (<see cref="Verbs.ModelFamily"/> of its model), with its reset and why it waits,
    /// said at <paramref name="now"/>; null when that family is not capped or the family is unknown.
    /// </summary>
    public (DateTimeOffset Until, string Say)? CapOf(string? family, DateTimeOffset now)
    {
        if (family is null)
        {
            return null;
        }
        lock (_gate)
        {
            return _caps.TryGetValue(family, out var cap)
                ? (cap.Until, $"{family} is on its {WindowWord(cap.FiveHour)} cap until {LocalMoment.Of(cap.Until, now)}, so a start on {family} waits until then")
                : null;
        }
    }

    private static string WindowWord(bool fiveHour) => fiveHour ? "5-hour" : "weekly";

    private static string ReadingWord(bool fiveHour) => fiveHour ? "5-hour window" : "week";

    private bool CapCovers(string family, DateTimeOffset resets)
    {
        lock (_gate) { return _caps.TryGetValue(family, out var cap) && resets <= cap.Until + WindowTolerance; }
    }

    private DateTimeOffset? CapEndedAt(string family)
    {
        lock (_gate) { return _capEndedAt.TryGetValue(family, out var at) ? at : null; }
    }

    // The window a row's stop matches and its reading, when the node holds fresh figures of the row's account (the current login's when the
    // row names none) and that window reads under LimitEndsBelow; null otherwise (no figures, old ones, no window such as a spend limit, a full one).
    // Freshness alone decides, not whether the figures were written after the stop: a row stores no time of its error (AccountLimit.StoppedUntil
    // says why), and a status line need not write at the stop. In #1510's incident the figures that read the week at 84 % were already on disk
    // when Fable stopped. Figures a little older than a real account limit can read under 90 % and open a cap for what is the account's: the
    // next figures written after the cap was seen correct it, widening the cap to the account limit when they read the window at or over
    // LimitEndsBelow (LookCaps), so a wrong cap lasts until figures are next written after the cap was seen.
    private static (bool FiveHour, double UsedPercent)? CapReading(SessionRow row, DateTimeOffset resets, UsageRow? usage, DateTimeOffset? written, DateTimeOffset now)
    {
        if (usage is not { HasFigures: true } || written is not { } wrote || now - wrote >= StartGate.FreshFor)
        {
            return null;
        }
        if (row.Account is { } whose && !string.Equals(whose, usage.Account?.Email, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        if (FiveHourWindowOf(usage, resets) is not { } fiveHour || (fiveHour ? usage.FiveHour : usage.SevenDay) is not { } window
            || window.UsedPercent >= LimitEndsBelow)
        {
            return null;
        }
        return (fiveHour, window.UsedPercent);
    }

    private static bool SameWindow(bool fiveHour, DateTimeOffset until, bool otherFiveHour, DateTimeOffset otherUntil) =>
        fiveHour == otherFiveHour && (until - otherUntil).Duration() <= WindowTolerance;

    private void OpenJudgedCaps(List<CapSighting> sightings, DateTimeOffset at, DateTimeOffset? loginChangedWhenJudged, string? account)
    {
        lock (_gate)
        {
            if (UsageRow.Later(_loginChangedAt, state.Usage()?.LoginChangedAt) != loginChangedWhenJudged)
            {
                // A lift or a login change since the judgement: the rows it counted no longer count (#1123).
                return;
            }
            foreach (var sighting in sightings)
            {
                // Each family keeps its own cap, even when another family stopped in the same window: every model's weekly cap resets with
                // the account's seven_day, so a Fable cap and an Opus cap share a reset by design, and the fresh figures that judged each
                // sighting read that window under LimitEndsBelow. Two caps hold the starts of those two families and a third family still
                // goes; figures that later read the window at or over LimitEndsBelow widen each cap to the account limit (LookCaps).
                if (_limitUntil is { } limit && limit >= sighting.Until)
                {
                    // The account limit already holds every start past this cap's reset.
                    continue;
                }
                OpenCapLocked(sighting.Family, sighting.Until, sighting.FiveHour, sighting.UsedPercent, sighting.Why, at, account);
            }
        }
        RaiseCapsEnded();
    }

    private void OpenCapLocked(string family, DateTimeOffset until, bool fiveHour, double usedPercent, string why, DateTimeOffset at, string? account)
    {
        if (until <= at)
        {
            return;
        }
        if (_caps.TryGetValue(family, out var cap))
        {
            if (until <= cap.Until)
            {
                return;
            }
            // Two rows of one window are written apart by a little: the later reset is kept, and only a new window raises a new card.
            var newWindow = !SameWindow(fiveHour, until, cap.FiveHour, cap.Until);
            (cap.Until, cap.FiveHour, cap.UsedPercent, cap.Why) = (until, fiveHour, usedPercent, why);
            if (newWindow)
            {
                RaiseCapCard(cap, at);
            }
            return;
        }
        cap = new Cap { Family = family, Until = until, FiveHour = fiveHour, UsedPercent = usedPercent, SeenAt = at, Account = account ?? state.Usage()?.Account?.Email, Why = why };
        _caps[family] = cap;
        RaiseCapCard(cap, at);
    }

    private void RaiseCapCard(Cap cap, DateTimeOffset at)
    {
        var moment = LocalMoment.Of(cap.Until, at);
        if (cap.CardId is { } prior)
        {
            state.CloseCard(prior, $"the cap now lasts until {moment}", LegWatch.Who);
        }
        var window = WindowWord(cap.FiveHour);
        var reading = $"the account's {ReadingWord(cap.FiveHour)} reads {cap.UsedPercent:0} %";
        var holdsHere = Holds?.Invoke(cap.Family) ?? true;
        var holdSay = holdsHere ? $"only starts on {cap.Family} wait" : $"no role's range on this node reaches {cap.Family}, so nothing waits unless a leg plan names it";
        var holdLong = holdsHere
            ? $"Only starts on {cap.Family} wait; other models start as usual."
            : $"No role's range on this node reaches {cap.Family}, so it holds nothing here unless a leg plan names it; every other start goes as usual.";
        // A card per family (subject node/<family>): an open card of one kind and subject is the same card, so two caps would share one.
        var card = state.RaiseCard(CardBin.ForYou, ModelCapCardKind, $"{Verbs.NodeTarget}/{cap.Family}", $"{cap.Family}'s {window} cap until {moment}",
            $"cap seen at {at:O}: {cap.Why}; resets {cap.Until:O}; {reading}; {holdSay}",
            [
                new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" },
                new CardChoice { Label = "Lift the cap", Verb = Verbs.LiftLimit, Target = Verbs.NodeTarget },
            ],
            summary: $"{cap.Why}, but {reading}, so it is {cap.Family}'s own {window} cap until {moment}, not the account's limit. {FiguresSay(at)} {holdLong} This card closes at the reset, when a {cap.Family} session takes a turn, or when fresh figures show the window was reset. If the cap does not hold, lift it.",
            cause: $"{cap.Family}:{cap.Until.ToUnixTimeSeconds()}");
        cap.CardId = card.Id;
    }

    // Ends one family's cap and closes its card; the rows of that family that began before now no longer open one. False when it was not open.
    private bool EndCap(string family, DateTimeOffset now, string why, bool cut = true)
    {
        if (!_caps.Remove(family, out var cap))
        {
            return false;
        }
        if (cut)
        {
            _capEndedAt[family] = now;
        }
        if (cap.CardId is { } id)
        {
            state.CloseCard(id, why, LegWatch.Who);
        }
        _capsEnded.Add(family);
        return true;
    }

    private int EndCaps(DateTimeOffset now, string why)
    {
        var ended = 0;
        foreach (var family in _caps.Keys.ToList())
        {
            ended += EndCap(family, now, why) ? 1 : 0;
        }
        return ended;
    }

    private void RaiseCapsEnded()
    {
        List<string> ended;
        lock (_gate)
        {
            ended = [.. _capsEnded];
            _capsEnded.Clear();
        }
        foreach (var family in ended)
        {
            CapEnded?.Invoke(family);
        }
    }

    // One look at the open caps: each ends at its reset, when a session of its family answers a turn asked after it was seen, or when figures
    // written after it was seen show its window reset; it widens to the account limit when such figures read the window at or over LimitEndsBelow.
    private void LookCaps(SessionRow[] sessions, DateTimeOffset now, UsageRow? usage)
    {
        if (_caps.Count == 0)
        {
            return;
        }
        var written = WrittenAt(usage);
        foreach (var cap in _caps.Values.ToList())
        {
            if (now >= cap.Until)
            {
                EndCap(cap.Family, now, $"{cap.Family}'s {WindowWord(cap.FiveHour)} cap ended at {LocalMoment.Of(cap.Until, now)}", cut: false);
                continue;
            }
            // The evidence rule of the limit (#1123): a session of the cap's family and account, answered with no limit error, whose request was
            // sent after the cap was seen.
            if (sessions.FirstOrDefault(s => s.ApiError is null && s.LastResponseAt is { } r && r > cap.SeenAt && s.LastRequestAt is { } q && q > cap.SeenAt
                    && (cap.Account is null || (s.Account is { } who ? string.Equals(who, cap.Account, StringComparison.OrdinalIgnoreCase) : s.StartedAt > cap.SeenAt))
                    && string.Equals(Verbs.ModelFamily(s.Model), cap.Family, StringComparison.Ordinal)) is { } proof)
            {
                EndCap(cap.Family, now, $"{proof.Name} answered a turn on {cap.Family} after the cap was seen, so the cap no longer holds");
                continue;
            }
            if (usage is not { HasFigures: true } || written is not { } wroteAt || wroteAt <= cap.SeenAt
                || (cap.Account is { } account && !string.Equals(usage.Account?.Email, account, StringComparison.OrdinalIgnoreCase))
                || (cap.FiveHour ? usage.FiveHour : usage.SevenDay) is not { } window)
            {
                continue;
            }
            if (window.ResetsAt > cap.Until + WindowTolerance)
            {
                EndCap(cap.Family, now, $"the account's {ReadingWord(cap.FiveHour)} was reset (figures read {wroteAt.ToLocalTime():HH:mm}), so {cap.Family}'s cap no longer holds");
                continue;
            }
            if (window.UsedPercent >= LimitEndsBelow)
            {
                var reads = $"the account's {ReadingWord(cap.FiveHour)} now reads {window.UsedPercent:0} %";
                EndCap(cap.Family, now, $"{reads}, so it is the account's usage limit", cut: false);
                OpenLimit(cap.Until, $"{cap.Why}, and {reads}", now, cap.Family);
            }
        }
    }
}
