using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The keys of a choice list in the terminal (#953): one list at a time has them (the one clicked, or the next one reached by <see cref="TakeNext"/>),
/// shown by its cursor row. Up and Down move the cursor through the rows of every question and then to the action, Enter on a row picks it and moves
/// on, Enter on the action sends, Esc lets the keys go. A text field that has the keyboard keeps it, so nothing here runs while one does.
/// </summary>
internal sealed partial class ChoiceList
{
    // What a frame drew of one card's list: the rows the cursor visits in order, whether it is dead, and what the action would send (null while a pick is missing).
    private sealed record BuiltList(List<(string Group, ListRow Row)> Positions, IReadOnlyList<ListGroup> Groups, bool Dead, Action? Send);

    private readonly Dictionary<string, BuiltList> _built = [];
    private readonly List<string> _order = [];
    private string? _keysOn;
    private int _cursor;

    /// <summary>Whether the host has keys for its lists (pilot-tui): without them a click only picks, and no list takes the keys or draws a cursor.</summary>
    public bool HasKeys { get; set; }

    /// <summary>Whether the lists are on screen; the host sets it each frame, and a list that is not shown holds no keys.</summary>
    public bool Shown { get; set; } = true;

    /// <summary>The card whose list has the keys, or null.</summary>
    internal string? KeysOn => HasKeys && Shown && _keysOn is { } card && _built.TryGetValue(card, out var built) && !built.Dead ? card : null;

    /// <summary>Where the cursor is in the list that has the keys: a row's position from 0, or the row count for the action.</summary>
    internal int Cursor => _cursor;

    // A frame starts: what was drawn before is forgotten, so a card that is gone holds no keys.
    internal void BeginFrame()
    {
        _built.Clear();
        _order.Clear();
    }

    private int CursorOf(string card, bool dead) => HasKeys && !dead && Shown && _keysOn == card ? _cursor : -1;

    private void Record(ChoiceListSpec spec, Action? send)
    {
        var positions = spec.Groups.SelectMany(g => g.Rows.Where(r => r.Kind != ListRowKind.State).Select(r => (g.Id, r))).ToList();
        _built[spec.CardId] = new BuiltList(positions, spec.Groups, spec.Dead, send);
        if (!_order.Contains(spec.CardId))
        {
            _order.Add(spec.CardId);
        }
    }

    /// <summary>Gives the keys to the next list on screen (the first when none has them), the cursor on its first group's picked row.</summary>
    internal bool TakeNext()
    {
        var live = !HasKeys || !Shown ? [] : _order.Where(c => _built.TryGetValue(c, out var b) && !b.Dead).ToList();
        if (live.Count == 0)
        {
            return false;
        }
        var at = _keysOn is { } now ? live.IndexOf(now) : -1;
        var next = live[(at + 1) % live.Count];
        _keysOn = next;
        var built = _built[next];
        var selected = built.Groups.Count > 0 ? Selected(next, built.Groups[0]) : null;
        _cursor = Math.Max(0, built.Positions.FindIndex(p => p.Row.Key == selected));
        Changed?.Invoke();
        return true;
    }

    /// <summary>Lets the keys go.</summary>
    internal void Release()
    {
        if (_keysOn is not null)
        {
            _keysOn = null;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// A key for the list that has the keys; false when none has them or the key is not one of its. <paramref name="focusField"/> puts the keyboard
    /// in an own-words box, which Enter on the own-words row does while it holds no words.
    /// </summary>
    internal bool HandleKey(InputKey key, Action<TextInputState> focusField)
    {
        if (KeysOn is not { } card || _built[card] is not { } built)
        {
            return false;
        }
        var action = built.Positions.Count;
        _cursor = Math.Clamp(_cursor, 0, action);
        switch (key)
        {
            case InputKey.Escape:
                Release();
                return true;
            case InputKey.Up:
                _cursor = Math.Max(0, _cursor - 1);
                break;
            case InputKey.Down:
                _cursor = Math.Min(action, _cursor + 1);
                break;
            case InputKey.Enter when _cursor == action:
                built.Send?.Invoke();
                break;
            case InputKey.Enter:
                var (group, row) = built.Positions[_cursor];
                _picked[(card, group)] = row.Key;
                _sent.Remove(card);
                if (row.Kind == ListRowKind.Words && WordsOf(card, group).Text.Trim().Length == 0)
                {
                    // Own words open in place; the keyboard goes to the box until Esc.
                    focusField(WordsOf(card, group));
                    break;
                }
                // On to the next question's first row, or the action when this was the last.
                var nextGroup = built.Positions.FindIndex(_cursor, p => p.Group != group);
                _cursor = nextGroup < 0 ? action : nextGroup;
                break;
            default:
                return false;
        }
        Changed?.Invoke();
        return true;
    }
}
