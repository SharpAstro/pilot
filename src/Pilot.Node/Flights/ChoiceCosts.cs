using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// What a choice that starts a paid session costs, in words (#955): the tokens and dollars of the last round of its leg, else the median of the
/// role's earlier runs on legs of the same size (of every run of the role, a PR's reviewer or fixer and a watchtower included, where there are too few), else no number; the model in a word; what the flight has used so far; and the week once it is
/// past <see cref="ReviewPlan.LightSevenDayPercent"/> %. Which choices start a paid session is <see cref="ChoiceConsequences"/>'s to say.
/// <para>
/// The figures come from <see cref="SpendLedger.EachSession"/>, one sum per session kept as messages arrive, and are worked into an
/// <see cref="Index"/> by <see cref="Refresh"/>, off the node's lock and only when the ledger's <see cref="SpendLedger.Version"/> moved. A
/// line is then a read of that index, which <c>NodeState.Available</c> does under its lock for each choice: nothing scans the ledger there or once per choice.
/// Figures are rounded to two digits, so a card is written again only when its text changes.
/// </para>
/// </summary>
public sealed class ChoiceCosts(SpendLedger ledger, RoleModels models, TimeProvider time)
{
    /// <summary>What the line reads of the node besides the index: the flight a target names or the one that owns its PR, a flight's legs, and the account's usage. Given by the caller, which holds the node's lock.</summary>
    public readonly record struct Facts(Func<string, FlightRow?> FlightOf, Func<string, IReadOnlyList<LegRow>> Legs, UsageRow? Usage);

    /// <summary>One run of a role: a round of a leg's worker, or one session of another role.</summary>
    private readonly record struct Run(long Tokens, long Twentieths, string? Model, int Round, DateTimeOffset At);

    private readonly record struct Median(long Tokens, long Twentieths, bool BySize);

    private readonly record struct FlightTotal(long Tokens, decimal Dollars, bool Priced);

    /// <summary>Which run a session belongs to: its leg's round, or itself (<paramref name="Session"/>) for a role with no leg.</summary>
    private readonly record struct RunKey(string Flight, string Leg, string Role, string? Session, int Round);

    /// <summary>What a last run is looked up by: the flight (upper case), the leg ("" for a role with none) and the role.</summary>
    private readonly record struct LastKey(string Flight, string Leg, string Role);

    /// <summary>The ledger worked into what a line reads.</summary>
    private sealed class Index
    {
        public long Version { get; set; } = -1;

        public Dictionary<LastKey, Run> Last { get; } = [];

        public Dictionary<(string Role, int Bucket), Median> Medians { get; } = [];

        public Dictionary<string, FlightTotal> Totals { get; } = new(StringComparer.OrdinalIgnoreCase);

        public void Clear()
        {
            Last.Clear();
            Medians.Clear();
            Totals.Clear();
        }
    }

    /// <summary>The figures of the runs of one role, or of one role on legs of one size, as a median is taken from them.</summary>
    private sealed class Figures
    {
        private readonly List<long> _tokens = [];
        private readonly List<long> _twentieths = [];

        public int Count => _tokens.Count;

        public void Clear()
        {
            _tokens.Clear();
            _twentieths.Clear();
        }

        public void Add(Run run)
        {
            _tokens.Add(run.Tokens);
            _twentieths.Add(run.Twentieths);
        }

        public Median Median(bool bySize) => new(Of(_tokens), Of(_twentieths), bySize);

        private static long Of(List<long> values)
        {
            values.Sort();
            var middle = values.Count / 2;
            return values.Count == 0 ? 0 : values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
        }
    }

    /// <summary>The fewest runs in a size bucket the median is taken from; with fewer, the role's runs as a whole are used.</summary>
    public const int MinBucketRuns = 3;

    // The index lines are read from, null until the first Refresh, and the one before it, which the next Refresh fills again and puts in its place. The ledger has
    // thousands of sessions and a busy node refreshes every few seconds, so a refresh keeps its tables and makes none. A line is read under _reading, which
    // Refresh takes only to swap the two: whoever holds it reads nothing else that waits.
    private Index? _index;
    private Index _spare = new();
    private readonly Lock _reading = new();

    // What a refresh works with, kept for the next one. Under _refreshing.
    private readonly Lock _refreshing = new();
    private readonly Dictionary<RunKey, Run> _runs = [];
    private readonly Dictionary<(string Flight, string Leg), int> _sizes = [];
    private readonly Dictionary<(string Role, int Bucket), Figures> _figures = [];

    /// <summary>The size bucket of a leg by its checklist length: up to 3 steps, 4 to 7, 8 and more.</summary>
    public static int Bucket(int checklistLength) => checklistLength <= 3 ? 0 : checklistLength <= 7 ? 1 : 2;

    private static LastKey Key(string flight, string leg, string role) => new(flight.ToUpperInvariant(), leg, role);

    /// <summary>
    /// Works the ledger into the index when it changed since the last time (or there is none yet). Call it off the node's lock: it asks
    /// <paramref name="allLegs"/> once for the legs, which takes it.
    /// </summary>
    /// <returns>Whether the index was rebuilt, so the open cards are worth reading again.</returns>
    public bool Refresh(Func<IReadOnlyList<LegRow>> allLegs)
    {
        lock (_refreshing)
        {
            if (_index is { } held && held.Version == ledger.Version)
            {
                return false;
            }
            var next = _spare;
            next.Clear();
            _runs.Clear();
            _sizes.Clear();
            foreach (var figures in _figures.Values)
            {
                figures.Clear();
            }
            foreach (var leg in allLegs())
            {
                _sizes[(leg.Flight.ToUpperInvariant(), leg.Name)] = leg.Checklist.Length;
            }

            next.Version = ledger.EachSession(s => Take(s, next.Totals));
            foreach (var (key, run) in _runs)
            {
                FiguresOf(key.Role, -1).Add(run);
                if (key.Leg.Length > 0 && _sizes.TryGetValue((key.Flight, key.Leg), out var size))
                {
                    FiguresOf(key.Role, Bucket(size)).Add(run);
                }
                if (key.Flight.Length == 0)
                {
                    continue;
                }
                // The last round of a leg is the highest; for a role with no leg, the latest session.
                var lastKey = new LastKey(key.Flight, key.Leg, key.Role);
                if (!next.Last.TryGetValue(lastKey, out var last) || (key.Leg.Length > 0 && run.Round != last.Round ? run.Round > last.Round : run.At >= last.At))
                {
                    next.Last[lastKey] = run;
                }
            }
            foreach (var (key, figures) in _figures)
            {
                if (figures.Count >= (key.Bucket < 0 ? 1 : MinBucketRuns))
                {
                    next.Medians[key] = figures.Median(bySize: key.Bucket >= 0);
                }
            }
            lock (_reading)
            {
                _spare = _index ?? new Index();
                _index = next;
            }
            return true;
        }
    }

    // Puts one session's sum on its flight's total and on its run. A run is a round of a leg's worker (its validator and ticker are other roles), else one
    // session. One of no flight (a PR's reviewer or fixer, a watchtower) has "" for its flight: it counts in its role's median, and is no flight's last run.
    private void Take(SessionSpend s, Dictionary<string, FlightTotal> totals)
    {
        if (s.Flight is { } flight)
        {
            var total = totals.GetValueOrDefault(flight);
            totals[flight] = new FlightTotal(total.Tokens + s.Tokens, total.Dollars + s.Dollars, total.Priced || s.Priced);
        }
        if (s.Tokens <= 0)
        {
            return;
        }
        var key = new RunKey((s.Flight ?? "").ToUpperInvariant(), s.Leg ?? "", s.Role, s.Leg is null ? s.Session : null, s.Leg is null ? 0 : s.Round);
        // The model and the round are those of the run's latest session.
        _runs[key] = !_runs.TryGetValue(key, out var run) ? new Run(s.Tokens, s.Twentieths, s.Model, s.Round, s.LastAt)
            : s.LastAt >= run.At ? new Run(run.Tokens + s.Tokens, run.Twentieths + s.Twentieths, s.Model, s.Round, s.LastAt)
            : run with { Tokens = run.Tokens + s.Tokens, Twentieths = run.Twentieths + s.Twentieths };
    }

    private Figures FiguresOf(string role, int bucket)
    {
        if (!_figures.TryGetValue((role, bucket), out var figures))
        {
            _figures[(role, bucket)] = figures = new Figures();
        }
        return figures;
    }

    // Whether the choice starts the flight's last leg again rather than a session of its own: a fix or one more round on a flight's own PR.
    private static bool StartsLastLeg(string verb, FlightRow? flight) => flight is not null && (verb is Verbs.FixPr or Verbs.AllowRound);

    /// <summary>The ledger role of the session a verb starts; null for a verb that starts none. <paramref name="flight"/> is the one its target names or that owns its PR.</summary>
    private static string? RoleOf(string verb, FlightRow? flight) => verb switch
    {
        _ when StartsLastLeg(verb, flight) => "worker",
        Verbs.StartLeg or Verbs.GoAround or Verbs.FlyAnyway or Verbs.Unground => "worker",
        Verbs.PlanFlight or Verbs.PlanLeg or Verbs.PlanIdea => "planner",
        Verbs.StartReview or Verbs.ReviewPr => "reviewer",
        Verbs.FixPr or Verbs.AllowRound or Verbs.KeepFixPatch => "fixer",
        Verbs.RestartWatchtower => "watchtower",
        _ => null,
    };

    private static string Plural(string role) => role switch
    {
        "worker" => "worker runs",
        "planner" => "planner runs",
        "reviewer" => "reviews",
        "fixer" => "fixer runs",
        _ => "watchtower runs",
    };

    /// <summary>The flight code and leg a <c>flight/CODE</c> or <c>flight/CODE/leg</c> target names; null code for any other target.</summary>
    private static (string? Code, string? Leg) Parse(string target)
    {
        if (!target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal))
        {
            return (null, null);
        }
        var rest = target[Verbs.FlightTargetPrefix.Length..];
        var slash = rest.IndexOf('/');
        return slash < 0 ? (rest, null) : (rest[..slash], rest[(slash + 1)..]);
    }

    /// <summary>
    /// <paramref name="choices"/> with each one's <see cref="CardChoice.Cost"/> set to what <see cref="Line"/> says (null where it says nothing).
    /// The same array comes back when no cost changed, so a comparison against the stored choices stays stable.
    /// </summary>
    public CardChoice[] Put(CardChoice[] choices, string? cardKind, Facts facts)
    {
        CardChoice[]? result = null;
        for (var i = 0; i < choices.Length; i++)
        {
            var line = Line(choices[i], cardKind, facts);
            if (string.Equals(choices[i].Cost, line, StringComparison.Ordinal))
            {
                continue;
            }
            result ??= [.. choices];
            result[i] = choices[i] with { Cost = line };
        }
        return result ?? choices;
    }

    /// <summary>The cost line of <paramref name="choice"/>, or null for one that starts no paid session (or before the first <see cref="Refresh"/>).</summary>
    public string? Line(CardChoice choice, string? cardKind, Facts facts)
    {
        if (!ChoiceConsequences.StartsPaidSession(choice) || ChoiceStatus.IsChip(choice.Status))
        {
            return null;
        }
        var (named, legName) = Parse(choice.Target);
        var flight = facts.FlightOf(choice.Target);
        if (RoleOf(choice.Verb, flight) is not { } role)
        {
            return null;
        }
        // A PR's target names no flight; the one that owns it is whose total and last leg count.
        var code = named ?? flight?.Code;
        IReadOnlyList<LegRow> legs = code is null ? [] : facts.Legs(code);
        // A leg the target names; the last leg where that is what flies again; for a flight's next step (Fly now, an unground) the first leg still to fly.
        var leg = role != "worker" ? null
            : StartsLastLeg(choice.Verb, flight) ? legs.OrderBy(l => l.Order).LastOrDefault()
            : legName is not null ? legs.FirstOrDefault(l => l.Name == legName)
            : legs.OrderBy(l => l.Order).FirstOrDefault(l => l.State is LegState.Planned or LegState.Failed);
        var bucket = leg is not null ? Bucket(leg.Checklist.Length) : -1;
        // Everything the line needs of the index at once, so a refresh may take the tables back when the lock is let go.
        Run? last;
        Median? median;
        FlightTotal total;
        lock (_reading)
        {
            if (_index is not { } index)
            {
                return null;
            }
            last = code is not null && index.Last.TryGetValue(Key(code, role == "worker" ? leg?.Name ?? "" : "", role), out var run) ? run : null;
            median = index.Medians.TryGetValue((role, bucket), out var sized) || index.Medians.TryGetValue((role, -1), out sized) ? sized : null;
            total = code is null ? default : index.Totals.GetValueOrDefault(code);
        }

        var model = role switch
        {
            "worker" => leg is not null ? models.WorkerFor(leg.Model, leg.Effort, leg.GoArounds + 1).Model : models.Model(RoleModels.Worker),
            "planner" => models.Model(RoleModels.Planner),
            "reviewer" when code is null => models.Model(RoleModels.Reviewer),
            "reviewer" => models.ReviewerModelFor(ReviewDepth.Standard, (flight?.ReviewRounds?.Length ?? 0) + 1, legs.OrderBy(l => l.Order).LastOrDefault()?.Model),
            "watchtower" => models.Model(RoleModels.Watchtower),
            // A PR's fixer runs on the worker's model (PrReviews.Fixer).
            "fixer" => models.Model(RoleModels.Worker),
            _ => null,
        } ?? last?.Model;

        var words = new List<string>();
        words.Add(last is { } own ? Estimate(own.Tokens, own.Twentieths, model, Reason(own.Model, model))
            : median is { } usual ? Estimate(usual.Tokens, usual.Twentieths, model, $"the median of earlier {Plural(role)}{(usual.BySize ? " on legs this size" : "")}.")
            : "No earlier run to go by, so no cost is shown.");
        if (code is not null && total.Tokens > 0)
        {
            words.Add($"{flight?.Code ?? code} has used {(total.Priced ? Money(total.Dollars) : Tokens(total.Tokens) + " tokens")} so far.");
        }
        if (ReviewPlan.Share(facts.Usage, facts.Usage?.SevenDay, time.GetUtcNow()) is { } week && week > ReviewPlan.LightSevenDayPercent)
        {
            words.Add($"The week is {week.ToString("0", CultureInfo.InvariantCulture)} % spent.");
        }
        return string.Join(' ', words);
    }

    private static string Reason(string? lastModel, string? model) =>
        Verbs.ModelFamily(lastModel) is { } was && Verbs.ModelFamily(model) is { } now && was != now ? $"going by its last run on {was}."
        : Verbs.ModelFamily(lastModel) is null && Verbs.ModelFamily(model) is not null ? "going by its last run."
        : "like its last run.";

    private static string Estimate(long tokens, long twentieths, string? model, string reason)
    {
        var dollars = ModelPrices.Dollars(twentieths, model);
        var family = Verbs.ModelFamily(model);
        return $"About {Tokens(tokens)} tokens{(dollars is { } d ? $" ({Estimated(d)})" : "")}{(family is null ? "" : $" on {family}")}, {reason}";
    }

    // Two significant digits, so a figure that moves a little leaves the text alone.
    private static double Round2(double value)
    {
        if (value <= 0)
        {
            return 0;
        }
        var scale = Math.Pow(10, Math.Floor(Math.Log10(value)) - 1);
        return Math.Round(value / scale) * scale;
    }

    /// <summary>A token count to two digits: <c>950</c>, <c>180k</c>, <c>1.8M</c>.</summary>
    public static string Tokens(long tokens)
    {
        var rounded = Round2(tokens);
        return rounded >= 1_000_000 ? $"{(rounded / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture)}M"
            : rounded >= 1000 ? $"{(rounded / 1000).ToString("0.#", CultureInfo.InvariantCulture)}k"
            : rounded.ToString("0", CultureInfo.InvariantCulture);
    }

    /// <summary>A dollar figure to two digits, as an estimate: <c>~$2.40</c>, <c>~$11</c>.</summary>
    public static string Estimated(decimal dollars) => dollars < 0.005m ? "under $0.01" : "~" + Money(dollars);

    /// <summary>A dollar figure to two digits: <c>$2.40</c>, <c>$11</c>, <c>$1200</c>.</summary>
    public static string Money(decimal dollars)
    {
        var rounded = Round2((double)dollars);
        return rounded < 0.005 ? "$0.00" : rounded < 10 ? "$" + rounded.ToString("0.00", CultureInfo.InvariantCulture) : "$" + rounded.ToString("0", CultureInfo.InvariantCulture);
    }
}
