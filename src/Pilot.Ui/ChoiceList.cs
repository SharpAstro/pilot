using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>What a row of a <see cref="ChoiceList"/> is: an option that is picked, the own-words row, or a state shown with its reason that is not picked.</summary>
internal enum ListRowKind
{
    /// <summary>An option or a choice: a radio mark, picked by a click, sent by the action.</summary>
    Option,

    /// <summary>"Answer in your own words": picked like an option, and opens its text box in place under the list.</summary>
    Words,

    /// <summary>A choice with a state of its own (a merge chip, unavailable): drawn with its reason, never picked.</summary>
    State,
}

/// <summary>
/// One row of a choice list. <paramref name="Key"/> is what the choice is (its verb, target and arguments, or an option's tag), never its number,
/// so a cost or a status that changes does not move the pick.
/// </summary>
internal sealed record ListRow(string Key, string Label, string? Explanation, string? Cost, bool Recommended, ListRowKind Kind, string? ActionLabel = null)
{
    /// <summary>
    /// What <c>pilot answer</c> calls the row, shown before it where a client draws numbers (the terminal): a choice's number from 1, a question
    /// option's tag (<c>1A</c>). Null draws none. A label for the eye only: the plain digits stay the page keys, so it is never a key.
    /// </summary>
    public string? Number { get; init; }
}

/// <summary>One list of a card: a question's (its text is the heading) or the card's choices (no heading).</summary>
internal sealed record ListGroup(string Id, string? Heading, IReadOnlyList<ListRow> Rows);

/// <summary>What a person picked in one list: the row's key, and the words when the row is the own-words one.</summary>
internal readonly record struct ListPick(string Key, ListRowKind Kind, string? Words);

/// <summary>Everything <see cref="ChoiceList.Build"/> draws a card's list from.</summary>
internal sealed record ChoiceListSpec(string CardId, string HitPrefix, IReadOnlyList<ListGroup> Groups)
{
    /// <summary>The action's label for the whole card (a question card's: what the node does with the answer); null reads the selected row's.</summary>
    public string? ActionLabel { get; init; }

    /// <summary>The list is drawn dead, with its pick marked: the card is closed or an answer to it is underway.</summary>
    public bool Dead { get; init; }

    /// <summary>The nodes beside the action (Dismiss, Chat about this).</summary>
    public IReadOnlyList<Layout.Node> Beside { get; init; } = [];

    /// <summary>
    /// The key of the row to show picked in a list while it is dead: what the answer underway, or the one that closed the card, chose. Null
    /// marks none: a row is never marked as chosen on a guess (the recommended one, a pick that was not sent).
    /// </summary>
    public Func<ListGroup, string?>? DeadPick { get; init; }

    /// <summary>Makes the one action button from the picks it would send, its label and what pressing it does.</summary>
    public required Func<IReadOnlyList<ListPick>, string, Action, Layout.Node> Button { get; init; }

    /// <summary>What the action does with the picks of every list, in order; called only when every list has a pick.</summary>
    public required Action<IReadOnlyList<ListPick>> Send { get; init; }

    /// <summary>The ground the list is drawn on, which its ink is measured against.</summary>
    public required RGBAColor32 Ground { get; init; }
}

/// <summary>
/// The choice list (#953, #955): a row per option (a radio mark, the label in bold with "(recommended)", the whole explanation and its cost
/// wrapped under it, never cut), the recommended one first and preselected, own words as the last row opening a text box in place, one list per
/// question, and one action that is the only thing that sends. A click on a row only picks it. The one component the cards panel, the page,
/// the Ideas page's question and the chat's single-choice questions all draw, so there is no second copy of a radio row. The pick is kept per
/// card across frames by what the choice is (<see cref="ListRow.Key"/>), not by its number.
/// </summary>
internal sealed partial class ChoiceList
{
    /// <summary>The label of the own-words row.</summary>
    internal const string WordsLabel = "Answer in your own words";

    /// <summary>What the action says where own words are the pick.</summary>
    internal const string SendWordsLabel = "Send your answer";

    /// <summary>The action of a list of several questions, each answered, on a card that names no action of its own.</summary>
    public const string SendAnswersLabel = "Send these answers";

    private const float MarkWidth = 20f;
    private const float NumberWidth = 32f;
    private const float RowPadX = 8f;
    private const float RowPadY = 6f;

    private readonly Dictionary<(string Card, string Group), string> _picked = [];
    private readonly Dictionary<(string Card, string Group), TextInputState> _words = [];

    // The cards whose picks were sent from here: while their answer is underway the picks are what was answered. A new pick or a refusal ends that.
    private readonly HashSet<string> _sent = new(StringComparer.Ordinal);

    /// <summary>Called when a pick changes, so the host repaints.</summary>
    public Action? Changed { get; set; }

    /// <summary>
    /// Whether the list is drawn in a terminal's cells (pilot-tui), where a row has no edge: an edge there takes a whole row of cells above and below
    /// each row, so a one-line option stands three tall. The filled mark, the picked ground and the cursor say the pick there.
    /// </summary>
    public bool Cells { get; set; }

    // What each choice of a card is, by its verb, target and arguments, never its number or its label (a cost or a status changes those): a pick survives a frame.
    internal static string[] KeysOf(CardRow card)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        return [.. card.Choices.Select(c =>
        {
            var key = $"{c.Verb}|{c.Target}|{string.Join('\u001f', c.Args)}";
            seen[key] = seen.GetValueOrDefault(key) + 1;
            return seen[key] == 1 ? key : $"{key}#{seen[key]}";
        })];
    }

    /// <summary>The text box of the own-words row of a list, kept across frames.</summary>
    internal TextInputState WordsOf(string card, string group)
    {
        if (!_words.TryGetValue((card, group), out var input))
        {
            _words[(card, group)] = input = new TextInputState { Placeholder = "In your own words" };
        }
        return input;
    }

    /// <summary>Whether the picks of <paramref name="card"/> as they stand were sent from here.</summary>
    internal bool WasSent(string card) => _sent.Contains(card);

    /// <summary>The answer sent for <paramref name="card"/> was refused: its picks are only picks again.</summary>
    internal void NotSent(string card) => _sent.Remove(card);

    /// <summary>Drops the picks and the typed words of every card but <paramref name="cards"/> (those still shown), so they do not add up while the client runs.</summary>
    internal void Keep(IEnumerable<string> cards)
    {
        if (_picked.Count + _words.Count + _sent.Count == 0)
        {
            return;
        }
        var kept = cards.ToHashSet(StringComparer.Ordinal);
        foreach (var gone in _picked.Keys.Where(k => !kept.Contains(k.Card)).ToList())
        {
            _picked.Remove(gone);
        }
        foreach (var gone in _words.Keys.Where(k => !kept.Contains(k.Card)).ToList())
        {
            _words.Remove(gone);
        }
        _sent.RemoveWhere(c => !kept.Contains(c));
    }

    /// <summary>
    /// What the lists' state is as a number that moves when a pick, a typed word, a box's focus or a sent answer does (PIL1443): the cards panel's kept tree reads it
    /// in its key, as its buttons' enabled look and the box's text are built from this state.
    /// </summary>
    internal int StateDigest()
    {
        var digest = 0;
        foreach (var (at, key) in _picked)
        {
            digest += HashCode.Combine(at.Card, at.Group, key);
        }
        foreach (var (at, input) in _words)
        {
            digest += HashCode.Combine(at.Card, at.Group, input.Text, input.IsActive);
        }
        foreach (var card in _sent)
        {
            digest += HashCode.Combine(card, 1);
        }
        return digest;
    }

    /// <summary>How many picks and boxes are kept, for a test.</summary>
    internal int Kept => _picked.Count + _words.Count;

    /// <summary>
    /// <paramref name="button"/> with what its choice does and costs in a line under it, whole (#955): one or two short choices keep their
    /// buttons, on every page. The button alone where the choice says nothing.
    /// </summary>
    internal static Layout.Node Explained(Layout.Node button, CardChoice choice, RGBAColor32 ground) =>
        ChoiceListRule.ExplanationOf(choice) is { Length: > 0 } says
            ? Layout.Builder.VStack(button, WrappedProse.Of(says, 11f, Contrast.Readable(Palette.Current.Dim, ground, Palette.Current.Bright), selectable: false)).WithGap(2f).WStar().HAuto()
            : button;

    /// <summary>Whether <paramref name="field"/> is one of the lists' text boxes.</summary>
    internal bool HoldsField(object field) => _words.Values.Any(w => ReferenceEquals(w, field));

    /// <summary>Picks the row <paramref name="key"/> of a list, as a click on it does.</summary>
    internal void Pick(string card, string group, string key)
    {
        _picked[(card, group)] = key;
        _sent.Remove(card);
        if (HasKeys && _built.TryGetValue(card, out var built))
        {
            // A click gives this list the keys, with the cursor on the row clicked.
            _keysOn = card;
            _cursor = Math.Max(0, built.Positions.FindIndex(p => p.Group == group && p.Row.Key == key));
        }
        Changed?.Invoke();
    }

    /// <summary>The key of the row picked in a list: the person's pick while its row is still there, else the recommended row; null when none is.</summary>
    internal string? Selected(string card, ListGroup group)
    {
        if (_picked.TryGetValue((card, group.Id), out var key) && group.Rows.Any(r => r.Key == key && r.Kind != ListRowKind.State))
        {
            return key;
        }
        return group.Rows.FirstOrDefault(r => r is { Recommended: true, Kind: ListRowKind.Option })?.Key;
    }

    /// <summary>The rows of a list as drawn: the recommended ones first (kept in their order), the rest after them, own words last.</summary>
    internal static IReadOnlyList<ListRow> Ordered(IEnumerable<ListRow> rows)
    {
        var all = rows.ToList();
        return
        [
            .. all.Where(r => r is { Kind: ListRowKind.Option, Recommended: true }),
            .. all.Where(r => r is { Kind: ListRowKind.Option, Recommended: false }),
            .. all.Where(r => r.Kind == ListRowKind.State),
            .. all.Where(r => r.Kind == ListRowKind.Words),
        ];
    }

    /// <summary>
    /// The ground a row is drawn on: plain, hovered, picked, picked and hovered. A picked row keeps the grounds of the others and is told by its
    /// filled mark and its edge (Night has no ink that reaches AA on its focus fill, and colour carries nothing alone).
    /// </summary>
    internal static (RGBAColor32 Plain, RGBAColor32 Hover, RGBAColor32 Picked, RGBAColor32 PickedHover) Grounds(RGBAColor32 card) =>
        (card, Hovered(card), card, Hovered(card));

    // The card's own ground lifted a step toward the brightest ink: a hover Night's red inks still read on (its CardHover is a cool grey they do not).
    private static RGBAColor32 Hovered(RGBAColor32 card) => Contrast.Mix(card, Palette.Current.Bright, 0.05);

    /// <summary>
    /// <paramref name="want"/> where it reads at AA on both grounds, else lightened as little as it takes (toward pure red in Night, which is red-only and
    /// whose own inks reach 3.3:1 on a card; toward the brightest ink elsewhere): the one place a row's ink is chosen.
    /// </summary>
    internal static RGBAColor32 InkOn(RGBAColor32 want, RGBAColor32 plain, RGBAColor32 hover)
    {
        var reach = ReferenceEquals(Palette.Current, Palette.Night) ? new RGBAColor32(0xff, 0, 0, 0xff) : Palette.Current.Bright;
        return Contrast.Readable(Contrast.Readable(want, plain, reach), hover, reach);
    }

    /// <summary>
    /// The rows of one list alone, for a host that keeps its own picks and has its own action (the chat's questions): <paramref name="selected"/> is
    /// the row to show picked, <paramref name="pick"/> is called with the key of the row a click picked, and <paramref name="cells"/> is <see cref="Cells"/>.
    /// </summary>
    internal static Layout.Node Rows(string hitPrefix, int g, IReadOnlyList<ListRow> rows, string? selected, bool dead, RGBAColor32 ground, bool cells, Action<string> pick) =>
        Layout.Builder.VStack([.. rows.Select((row, r) => Row(hitPrefix, row, g, r, row.Key == selected && row.Kind != ListRowKind.State, dead, Grounds(ground), cells, pick))]).WithGap(2f).WStar().HAuto();

    /// <summary>The list as a node: its groups, the own-words box where picked, and the action row.</summary>
    internal Layout.Node Build(ChoiceListSpec spec)
    {
        var parts = new List<Layout.Node>();
        var picks = new List<ListPick?>();
        var grounds = Grounds(spec.Ground);
        var cursorAt = CursorOf(spec.CardId, spec.Dead);
        var position = 0;
        for (var g = 0; g < spec.Groups.Count; g++)
        {
            var group = spec.Groups[g];
            if (group.Heading is { Length: > 0 } heading)
            {
                parts.Add(WrappedProse.Of(heading, 12f, Palette.Current.Bright, bold: true));
            }
            var selected = spec.Dead ? spec.DeadPick?.Invoke(group) : Selected(spec.CardId, group);
            ListPick? pick = null;
            foreach (var (row, r) in group.Rows.Select((row, r) => (row, r)))
            {
                var on = row.Key == selected && row.Kind != ListRowKind.State;
                var cursor = row.Kind != ListRowKind.State && position++ == cursorAt;
                parts.Add(Row(spec.HitPrefix, row, g, r, on, spec.Dead, grounds, Cells, key => Pick(spec.CardId, group.Id, key), cursor));
                if (on)
                {
                    var words = row.Kind == ListRowKind.Words ? WordsOf(spec.CardId, group.Id).Text.Trim() : null;
                    pick = new ListPick(row.Key, row.Kind, words);
                }
            }
            // Own words open in place under the whole list, so no row above it moves.
            if (pick is { Kind: ListRowKind.Words } && !spec.Dead)
            {
                parts.Add(Layout.Builder.TextInput(WordsOf(spec.CardId, group.Id), 14f, Palette.Input).RowH(28f));
            }
            else if (WasSent(spec.CardId) && pick is { Kind: ListRowKind.Words, Words: { Length: > 0 } typed })
            {
                parts.Add(WrappedProse.Of(typed, 12f, Palette.Current.Body));
            }
            picks.Add(pick);
        }
        var ready = picks.All(p => p is { } pk && (pk.Kind != ListRowKind.Words || pk.Words is { Length: > 0 }));
        var label = ActionLabelOf(spec, picks);
        // A dead list that marks no answer has no action to name either.
        var action = spec.Dead ? picks.All(p => p is not null) ? CardsView<object>.Dead(label) : null
            : ready ? Sendable(spec, picks, label)
            : CardsView<object>.Dead(label, WhatToDo(spec, picks));
        Record(spec, ready ? () => Send(spec, [.. picks.Select(p => p ?? throw new InvalidOperationException("a list with no pick was sent"))]) : null);
        var bottom = new List<Layout.Node>();
        if (HasKeys && action is not null)
        {
            // The keys are on the action when it shows the mark: Enter sends from it. Its room is kept, so the action does not move when they arrive.
            bottom.Add(Layout.Builder.Text(cursorAt == position ? "▸" : " ", 13f, InkOn(Palette.Current.Bright, spec.Ground, Hovered(spec.Ground)), TextAlign.Center, TextAlign.Near).Selectable(false).WFixed(MarkWidth));
        }
        if (action is not null)
        {
            bottom.Add(action);
        }
        bottom.AddRange(spec.Beside);
        parts.Add(Layout.Builder.Spacer().RowH(2f));
        parts.Add(Layout.Builder.WrapH([.. bottom]).WithGap(8f).WithLineGap(4f).WStar());
        return Layout.Builder.VStack([.. parts]).WithGap(4f).WStar().HAuto();
    }

    private void Send(ChoiceListSpec spec, IReadOnlyList<ListPick> picks)
    {
        _sent.Add(spec.CardId);
        spec.Send(picks);
    }

    private Layout.Node Sendable(ChoiceListSpec spec, IReadOnlyList<ListPick?> picks, string label)
    {
        IReadOnlyList<ListPick> all = [.. picks.Select(p => p ?? throw new InvalidOperationException("a list with no pick was sent"))];
        return spec.Button(all, label, () => Send(spec, all));
    }

    /// <summary>What the action says: the card's own words, else the picked row's, else what to do to enable it.</summary>
    private static string ActionLabelOf(ChoiceListSpec spec, IReadOnlyList<ListPick?> picks)
    {
        if (spec.ActionLabel is { Length: > 0 } fixedLabel && picks.All(p => p is not null))
        {
            return fixedLabel;
        }
        if (picks is [{ } only])
        {
            var row = spec.Groups[0].Rows.First(r => r.Key == only.Key);
            return row.Kind == ListRowKind.Words ? spec.ActionLabel ?? SendWordsLabel : row.ActionLabel ?? row.Label;
        }
        // Every question is answered and the card names no action of its own.
        return picks.All(p => p is not null and not { Kind: ListRowKind.Words, Words: not { Length: > 0 } }) ? SendAnswersLabel : WhatToDo(spec, picks);
    }

    private static string WhatToDo(ChoiceListSpec spec, IReadOnlyList<ListPick?> picks) =>
        picks.Any(p => p is { Kind: ListRowKind.Words, Words: not { Length: > 0 } }) ? "Type your answer to send it"
            : spec.Groups.Count > 1 ? "Answer each question to continue" : "Choose one to continue";

    private static Layout.Node Row(string hitPrefix, ListRow row, int g, int r, bool on, bool dead,
        (RGBAColor32 Plain, RGBAColor32 Hover, RGBAColor32 Picked, RGBAColor32 PickedHover) grounds, bool cells, Action<string> pick, bool cursor = false)
    {
        // The row the keys are on is drawn on the hover ground, with a marker in the room its number keeps for it (only a host with list keys has a cursor,
        // and it numbers its rows), so the cursor never hides the pick's own edge and never moves the row's text.
        var plain = cursor ? (on ? grounds.PickedHover : grounds.Hover) : on ? grounds.Picked : grounds.Plain;
        var hover = on ? grounds.PickedHover : grounds.Hover;
        var state = row.Kind == ListRowKind.State;
        // Ink measured against the ground it is drawn on, the hover and the picked grounds included (ui-changes.md section 2).
        RGBAColor32 Ink(RGBAColor32 want) => InkOn(want, plain, hover);
        var labelInk = state ? Ink(Palette.Current.Dim) : Ink(Palette.Current.Bright);
        var bodyInk = state ? Ink(Palette.Current.Dim) : Ink(Palette.Current.Body);
        var markInk = Ink(Palette.Current.Bright);
        var text = new List<Layout.Node> { WrappedProse.Of(row.Recommended ? $"{row.Label.TrimEnd()} (recommended)" : row.Label, 12f, labelInk, selectable: false, bold: true) };
        if (row.Explanation is { Length: > 0 } explanation)
        {
            text.Add(WrappedProse.Of(explanation, 12f, bodyInk, selectable: false));
        }
        if (row.Cost is { Length: > 0 } cost)
        {
            text.Add(WrappedProse.Of(cost, 11f, bodyInk, selectable: false));
        }
        // The mark says it in a shape, so colour carries nothing alone: a filled dot for the pick, a ring for the rest, a dash for a state.
        var mark = Layout.Builder.Text(state ? "–" : on ? "●" : "○", 13f, markInk, TextAlign.Center, TextAlign.Near).Selectable(false).WFixed(MarkWidth);
        var front = new List<Layout.Node>();
        if (row.Number is { Length: > 0 } number)
        {
            // The number pilot answer takes, as a label: the plain digits are the page keys of the terminal, so it is never a key here.
            front.Add(Layout.Builder.Text($"{(cursor ? "▸" : " ")}{number}", 12f, markInk, TextAlign.Near, TextAlign.Near).Selectable(false).WFixed(NumberWidth));
        }
        var body = Layout.Builder.HStack([.. front, mark, Layout.Builder.VStack([.. text]).WithGap(2f).WStar()])
            .WithGap(6f).Pad(RowPadX, RowPadY).WStar().HAuto().Bg(plain);
        if (!cells)
        {
            // The pick's edge, 3:1 or more against the ground it stands on (a control edge); the filled mark says it too. Every row has the edge, unseen
            // on the rest, as it takes its room from the row: picking moves no text. A terminal has none (Cells says why).
            body = body.Border(on ? Contrast.Readable(Palette.Current.Link, plain, Palette.Current.Bright) : new RGBAColor32(0, 0, 0, 0), 1f, 3f);
        }
        if (state || dead)
        {
            return body;
        }
        return body.BgHover(hover).Follows(new HitResult.ButtonHit($"{hitPrefix}:pick:{g}:{r + 1}"), _ => pick(row.Key));
    }
}
