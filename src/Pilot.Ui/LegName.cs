using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// What a leg's name says on hover (#954): the first sentence of what the leg is for, where it is, and the flight it belongs to. Pure words,
/// no surface: built from a <see cref="LegRow"/> and its <see cref="FlightLine"/>, so every page that names a leg says the same.
/// </summary>
/// <remarks>A record of its three lines, so two tips of the same words are equal: a page's row key holds one and rebuilds its kept row only when the words change.</remarks>
internal sealed partial record LegTip(string Goal, string State, string Flight)
{
    /// <summary>The three lines as the tooltip is asked for them, one per line; <see cref="TooltipLayer{TSurface}"/> wraps each, so none is cut here.</summary>
    public string Text => $"{Goal}\n{State}\n{Flight}";

    /// <summary>The tip of <paramref name="leg"/> of <paramref name="line"/>'s flight.</summary>
    public static LegTip Of(LegRow leg, FlightLine line) => new(
        $"{leg.Name}: {FirstSentence(leg.Goal)}",
        StateOf(leg),
        line.Stale is { } stale ? $"{line.Code} {line.Title}, as {stale} last answered" : $"{line.Code} {line.Title}");

    // A sentence ends at . ! or ? followed by white space or the end of the text, so PILOT.md and 5.48 do not end one.
    [GeneratedRegex(@"[.!?](?=\s|$)")]
    private static partial Regex SentenceEnd();

    /// <summary>
    /// The goal's first sentence, whole; the goal itself when it has no end (nothing is cut: a goal with no full stop is one sentence).
    /// White space runs, a line break included, are one space.
    /// </summary>
    public static string FirstSentence(string goal)
    {
        var one = string.Join(' ', goal.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return SentenceEnd().Match(one) is { Success: true } end ? one[..(end.Index + 1)] : one;
    }

    // "flying, 3 of 6 steps, redone twice": the state in the page's one wording, the steps while it has a checklist and is not done, the go-arounds.
    private static string StateOf(LegRow leg)
    {
        var parts = new List<string> { FlightWaiting.LegState(leg) };
        if (leg.Checklist.Length > 0 && leg.State != LegState.Done)
        {
            parts.Add($"{leg.Checklist.Count(c => c.Done)} of {leg.Checklist.Length} steps");
        }
        if (leg.GoArounds > 0)
        {
            parts.Add(leg.GoArounds switch { 1 => "redone once", 2 => "redone twice", var n => $"redone {n} times" });
        }
        return string.Join(", ", parts);
    }
}

/// <summary>
/// The legs the window knows, found by node, flight and leg, or by a session's name (<see cref="LegRow.Worker"/>, or the same with
/// <c>-validator</c> or <c>-ticker</c> after it). Built from the Flights page's lines once per change of them, never per frame; the
/// same code on two nodes stays apart.
/// </summary>
internal sealed partial class LegBook : ILegLookup
{
    /// <summary>A book with no leg, what the chrome holds before it has a Flights screen.</summary>
    public static LegBook Empty { get; } = new([], []);

    // The legs by (node key, flight code, leg name); the node key is "" for this window's node.
    private readonly Dictionary<(string Node, string Code, string Leg), LegTip> _legs;
    // The same by (node key, lower-case session name), for a session that does not name its leg.
    private readonly Dictionary<(string Node, string Name), LegTip> _workers;
    // The flight and leg of each of those sessions, for a session's name in text.
    private Dictionary<(string Node, string Name), (string Code, string Leg)> _workerLegs = [];
    // The same by (node name, flight code, leg name), for a mirror row that names the node its work is for.
    private readonly Dictionary<(string Name, string Code, string Leg), LegTip> _byNodeName;
    // The source the book was built from, to know a repeated frame by reference.
    private IReadOnlyList<FlightLine>? _source;

    private LegBook(Dictionary<(string, string, string), LegTip> legs, Dictionary<(string, string), LegTip> workers, Dictionary<(string, string, string), LegTip>? byNodeName = null)
    {
        _legs = legs;
        _workers = workers;
        _byNodeName = byNodeName ?? [];
    }

    /// <summary>How many legs the book holds.</summary>
    public int Count => _legs.Count;

    /// <summary>
    /// The book of <paramref name="lines"/>: <paramref name="previous"/> itself while <paramref name="lines"/> is the list it was built from, or
    /// when the legs and titles it holds came out the same, so whatever a page cached on it stays valid.
    /// </summary>
    public static LegBook For(IReadOnlyList<FlightLine> lines, LegBook? previous)
    {
        if (previous is not null && ReferenceEquals(previous._source, lines))
        {
            return previous;
        }
        var legs = new Dictionary<(string, string, string), LegTip>();
        var workers = new Dictionary<(string, string), LegTip>();
        var byNodeName = new Dictionary<(string, string, string), LegTip>();
        var workerLegs = new Dictionary<(string, string), (string, string)>();
        foreach (var line in lines)
        {
            var node = NodeKey(line.Node);
            foreach (var leg in line.LegRows)
            {
                var tip = LegTip.Of(leg, line);
                legs[(node, line.Code, leg.Name)] = tip;
                if (line.Node is { } mark)
                {
                    byNodeName[(mark.Name.ToUpperInvariant(), line.Code, leg.Name)] = tip;
                }
                foreach (var name in new[] { leg.Worker, leg.Validator })
                {
                    if (name is { Length: > 0 })
                    {
                        workers[(node, name.ToLowerInvariant())] = tip;
                        workerLegs[(node, name.ToLowerInvariant())] = (line.Code, leg.Name);
                    }
                }
            }
        }
        if (previous is not null && Same(previous._legs, legs) && Same(previous._workers, workers) && Same(previous._byNodeName, byNodeName))
        {
            previous._source = lines;
            return previous;
        }
        return new LegBook(legs, workers, byNodeName) { _source = lines, _workerLegs = workerLegs };
    }

    private static bool Same<TKey>(Dictionary<TKey, LegTip> a, Dictionary<TKey, LegTip> b) where TKey : notnull =>
        a.Count == b.Count && a.All(p => b.TryGetValue(p.Key, out var other) && other == p.Value);

    // What a word in text asks (ILegLookup), indexed once per book: the legs by name, the flights' codes, the first tip of each (flight, leg) across nodes.
    // and the leg of each session by its lower-case name alone (the first node's).
    private sealed record Index(ILookup<string, string> CodesByLeg, HashSet<string> Codes, Dictionary<(string Code, string Leg), LegTip> Tips, Dictionary<string, (string Code, string Leg)> Sessions);

    private Index? _index;

    private Index Indexed() => _index ??= new Index(
        _legs.Keys.ToLookup(k => k.Leg, k => k.Code),
        [.. _legs.Keys.Select(k => k.Code)],
        _legs.GroupBy(p => (p.Key.Code, p.Key.Leg)).ToDictionary(g => g.Key, g => g.First().Value),
        _workerLegs.GroupBy(p => p.Key.Name).ToDictionary(g => g.Key, g => g.First().Value));

    /// <summary>The tip of leg <paramref name="leg"/> of flight <paramref name="code"/> on any node (the first the book holds); null when it holds none.</summary>
    public LegTip? Tip(string code, string leg) => Indexed().Tips.GetValueOrDefault((code, leg));

    /// <summary>The tips of every leg called <paramref name="leg"/>, one per flight that has one (the first node's each); empty when no leg has the name.</summary>
    public IReadOnlyList<LegTip> TipsNamed(string leg) =>
        [.. Indexed().CodesByLeg[leg].Distinct().Select(code => Indexed().Tips[(code, leg)])];

    /// <inheritdoc />
    public bool Has(string code, string leg) => Indexed().Tips.ContainsKey((code, leg));

    /// <inheritdoc />
    public int Named(string leg) => Indexed().CodesByLeg[leg].Count();

    /// <inheritdoc />
    public bool OnlyOne(string leg, out string code)
    {
        var codes = Indexed().CodesByLeg[leg].ToList();
        code = codes.Count == 1 ? codes[0] : "";
        return codes.Count == 1;
    }

    /// <inheritdoc />
    public bool KnowsFlight(string code) => Indexed().Codes.Contains(code);

    /// <inheritdoc />
    public bool Session(string name, out string code, out string leg)
    {
        var bare = name.EndsWith("-validator", StringComparison.Ordinal) ? name[..^"-validator".Length] : name.EndsWith("-ticker", StringComparison.Ordinal) ? name[..^"-ticker".Length] : name;
        var sessions = Indexed().Sessions;
        if (sessions.TryGetValue(name, out var found) || sessions.TryGetValue(bare, out found))
        {
            (code, leg) = found;
            return true;
        }
        code = leg = "";
        return false;
    }

    private static string NodeKey(NodeMark? node) => node is null or { Here: true } ? "" : node.Key;

    /// <summary>The tip of <paramref name="leg"/> of flight <paramref name="code"/> on <paramref name="node"/> (null for this window's); null when the book does not hold it.</summary>
    public LegTip? Find(NodeMark? node, string code, string leg) => _legs.GetValueOrDefault((NodeKey(node), code, leg));

    /// <summary>The leg a session works for: by its own flight and leg when it names them, else by its name.</summary>
    public LegTip? Find(SessionLine line)
    {
        if (line.Row is { Flight: { } flight, Leg: { } leg } && Find(line.Node, flight, leg) is { } named)
        {
            return named;
        }
        var key = NodeKey(line.Node);
        var name = line.Name.ToLowerInvariant();
        foreach (var suffix in new[] { "", "-validator", "-ticker" })
        {
            if (suffix.Length == 0 || name.EndsWith(suffix, StringComparison.Ordinal))
            {
                if (_workers.TryGetValue((key, suffix.Length == 0 ? name : name[..^suffix.Length]), out var tip))
                {
                    return tip;
                }
            }
        }
        return null;
    }

    [GeneratedRegex(@"(?<code>[A-Za-z]+\d+)/(?<leg>[a-z0-9][a-z0-9-]*)")]
    private static partial Regex ForText();

    /// <summary>The leg a job's For text names (<c>TIA1611/parser</c>, or a mirror row's <c>for SE1 · PIL229/leg</c>, whose flight is on the node it names); null for a For with no leg.</summary>
    public LegTip? Find(JobLine line)
    {
        if (ForText().Match(line.For) is not { Success: true } m)
        {
            return null;
        }
        var code = m.Groups["code"].Value;
        var leg = m.Groups["leg"].Value;
        if (Find(line.Node, code, leg) is { } here)
        {
            return here;
        }
        // A mirror row says the node its work is for ("for SE1 ·"): the flight is the one on that node.
        var named = line.For.StartsWith("for ", StringComparison.Ordinal) ? line.For[4..].Split(' ', 2)[0] : null;
        return named is null ? null : _byNodeName.GetValueOrDefault((named.ToUpperInvariant(), code, leg));
    }
}

/// <summary>The node that carries a leg's tooltip: a leaf with the leg's tip after the whole of its own text.</summary>
internal static class LegName
{
    /// <summary>A leg name's text, <paramref name="text"/> in <paramref name="size"/> and <paramref name="color"/>, with its tooltip.</summary>
    public static Layout.Node Text(string text, float size, DIR.Lib.RGBAColor32 color, LegTip? tip, Layout.DockSide? side = null) =>
        Layout.Builder.Text(text, size, color).WithLegTip(text, tip, side);

    /// <summary>The lines a terminal detail line reserves (#954), so the list above it does not jump as the selection moves between legs and rows with none.</summary>
    public const int DetailLines = 3;

    // The reserved room as one declared size, so no sizing call computes (LayoutDrivenTests).
    internal const float DetailHeight = DetailLines * 16f;

    /// <summary>
    /// The terminal's detail line for the selected row (#954): <paramref name="tip"/>'s three lines as one wrapped sentence, in the cell form only
    /// (<c>OrInCells</c>, as <see cref="PressBar"/> does), because the window has the hover and says nothing twice. Its room is reserved whether or not the row
    /// has a leg, ends in an ellipsis with the whole on hover when the terminal is too narrow, and draws nothing in the window's own pixel form.
    /// </summary>
    public static Layout.Node DetailLine(LegTip? tip, DIR.Lib.RGBAColor32 color, float size = 11f)
    {
        var room = Layout.Builder.Spacer().WStar().HFixed(DetailHeight);
        var cells = tip is null
            ? room
            : WrappedProse.Of($"{tip.Goal} · {tip.State} · {tip.Flight}", size, color, maxLines: DetailLines).HFixed(DetailHeight).WithTooltip(tip.Text);
        return Layout.Builder.Spacer().WFixed(0).HFixed(0).OrInCells(cells);
    }

    /// <summary>
    /// <paramref name="leaf"/> with <paramref name="tip"/> as its tooltip, led by <paramref name="whole"/>, the whole text of a leaf its column may cut
    /// (the innermost tooltip hides the row's brief, which carried it). With no tip the leaf is left as it is: a leg the book does not hold gets no
    /// words made up for it, and the row keeps the tooltip it had.
    /// </summary>
    public static Layout.Node WithLegTip(this Layout.Node leaf, string? whole, LegTip? tip, Layout.DockSide? side = null)
    {
        if (tip is null)
        {
            return leaf;
        }
        var text = string.IsNullOrEmpty(whole) ? tip.Text : $"{whole}\n{tip.Text}";
        return side is { } at ? leaf.WithTooltip(text, at) : leaf.WithTooltip(text);
    }
}
