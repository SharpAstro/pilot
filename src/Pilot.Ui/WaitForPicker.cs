using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The Wait for... picker of the flight's page (PIL1853), one component for the window and the terminal: a button that opens a search over
/// the flights the flight may wait for (<see cref="WaitChoices"/>), matching words of their code and title, Up and Down and Enter to pick,
/// Escape to close. It owns only what is open and what is typed; a pick goes to the page, which sends connect through its presses.
/// </summary>
internal sealed class WaitForPicker<TSurface>
{
    private const float RowH = 28f;
    private const float InputH = 28f;

    // The room over the search box, between it and the buttons that opened it, and under it, before the rows.
    private const float BoxGap = 8f;

    // One size for the words of a row, so centred on its middle they stand on one baseline; one for the words beside the box.
    private const float RowText = 13f;
    private const float HintText = 12f;
    private const float CodeWidth = 92f;
    private const float PlaceMax = 200f;
    private const float MinSide = 80f;

    /// <summary>
    /// The words' colours on a row: (code, title, place, hint) for the lit row or any other. The night palette's reds top out near 3.5 to 1 on black,
    /// so there the words use its brightest red on the plain and hovered rows and the palette's selection pair (4.7 to 1) on the lit one.
    /// </summary>
    internal static (RGBAColor32 Code, RGBAColor32 Title, RGBAColor32 Place, RGBAColor32 Bg) Inks(Palette p, bool lit)
    {
        if (ReferenceEquals(p, Palette.Night))
        {
            return lit ? (p.SelectionText, p.SelectionText, p.SelectionText, p.SelectionBg) : (p.Bright, p.Bright, p.Bright, p.Ground);
        }
        return (p.Link, p.Bright, p.Body, lit ? p.HighlightBg : p.Ground);
    }

    /// <summary>The button's words.</summary>
    internal const string Label = "Wait for…";

    /// <summary>What the button's hover says.</summary>
    internal const string Tooltip = "Wait for…: this flight starts once the flight you pick has landed";

    /// <summary>What the list says when nothing matches.</summary>
    internal const string NoMatch = "no flight matches";

    /// <summary>The hit id of a flight's button.</summary>
    internal static string ButtonHit(string code) => $"flight:{code}:wait-for";

    /// <summary>The hit id of the row for <paramref name="pick"/> under the flight's button.</summary>
    internal static string PickHit(string code, string pick) => $"flight:{code}:wait-pick:{pick}";

    private readonly Action _changed;
    private readonly Action<FlightLine, FlightLine> _pick;
    private readonly Search _search;
    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };
    private IReadOnlyList<FlightLine> _choices = [];
    private string? _signature;
    private FlightLine? _for;

    /// <param name="changed">Called when what it shows changes.</param>
    /// <param name="pick">Called with the flight that waits and the flight it was told to wait for.</param>
    public WaitForPicker(Action changed, Action<FlightLine, FlightLine> pick)
    {
        _changed = changed;
        _pick = pick;
        _search = new Search(this);
    }

    /// <summary>The search box's text.</summary>
    public TextInputState Filter { get; } = new();

    /// <summary>Whether the picker is open, and for which flight.</summary>
    public string? OpenFor => _for?.Code;

    /// <summary>Whether it is open for <paramref name="line"/>.</summary>
    public bool IsOpenFor(FlightLine line) => _for is { } open && string.Equals(open.Code, line.Code, StringComparison.Ordinal)
        && string.Equals(open.Node?.Key ?? "", line.Node?.Key ?? "", StringComparison.Ordinal);

    /// <summary>The search the arrow keys move through now: the host's router asks for it; null while it is shut.</summary>
    public SearchInteraction? ActiveSearch => _for is null ? null : _search;

    /// <summary>The choices the box shows now (at most <see cref="WaitChoices.Shown"/>), in order.</summary>
    public IReadOnlyList<FlightLine> Results => _search.Results;

    /// <summary>How many flights match, the ones not listed included.</summary>
    public int Matches => _search.Matches;

    /// <summary>The highlighted choice's place in <see cref="Results"/>.</summary>
    public int SelectedIndex => _search.SelectedIndex;

    /// <summary>Opens it for <paramref name="line"/>, with an empty search.</summary>
    public void Open(FlightLine line)
    {
        _for = line;
        _signature = null;
        _choices = [];
        Filter.Text = "";
        Filter.CursorPos = 0;
        _search.Reset();
        _changed();
    }

    /// <summary>Shuts it without picking.</summary>
    public void Close()
    {
        if (_for is null)
        {
            return;
        }
        _for = null;
        _changed();
    }

    /// <summary>Opens it, or shuts it where it is open for the same flight: what the button does.</summary>
    public void Toggle(FlightLine line)
    {
        if (IsOpenFor(line))
        {
            Close();
        }
        else
        {
            Open(line);
        }
    }

    /// <summary>
    /// The picker's button for <paramref name="line"/>, lit while it is open; <paramref name="wrap"/> puts the page's own press state round it
    /// (its hit and the button), so it reads working while a pick is with the node.
    /// </summary>
    public Layout.Node Button(FlightLine line, Func<string, Func<Layout.Node>, Layout.Node>? wrap = null)
    {
        var hit = ButtonHit(line.Code);
        Layout.Node Idle() => Layout.Builder.Button(Label, IsOpenFor(line) ? Layout.ButtonKind.Accent : Layout.ButtonKind.Standard, () => Toggle(line), UiThemes.Current, hit: new HitResult.ButtonHit(hit)).WithTooltip(Tooltip);
        return wrap is { } through ? through(hit, Idle) : Idle();
    }

    /// <summary>
    /// The search box and its rows under the buttons while the picker is open for <paramref name="line"/>, else nothing. The choices are
    /// worked out from <paramref name="all"/> each frame, but the list only changes when they do or the words change, so a row stays under
    /// the pointer.
    /// </summary>
    public IEnumerable<Layout.Node> Panel(FlightLine line, IReadOnlyList<FlightLine> all, Palette p)
    {
        if (!IsOpenFor(line))
        {
            yield break;
        }
        if (!WaitChoices.Offered(line))
        {
            // The flight took off, or its node went quiet, while the box was open: nothing left to pick for.
            _for = null;
            yield break;
        }
        _choices = WaitChoices.Of(line, all);
        var signature = string.Join('|', _choices.Select(c => $"{c.Node?.Key}:{c.Code}"));
        if (!string.Equals(signature, _signature, StringComparison.Ordinal))
        {
            _signature = signature;
            _search.Sync();
        }
        // The gap pads a stack round the row: a fixed height holds its own padding.
        yield return Layout.Builder.VStack(
                Layout.Builder.HStack(
                        Layout.Builder.Text("Wait for", HintText, Inks(p, false).Place).WAuto(),
                        Layout.Builder.TextInput(Filter, 14f, Palette.Input, focusOnOpen: true).RowH(InputH),
                        Layout.Builder.Text("Enter picks · Esc closes", HintText, Inks(p, false).Place).WAuto())
                    .WithGap(10f)
                    .CrossCenter()
                    .RowH(InputH))
            .Pad(0f, BoxGap)
            .WStar()
            .HAuto();
        var results = _search.Results;
        if (results.Length == 0)
        {
            yield return Layout.Builder.Text(_choices.Count == 0 ? "no other flight to wait for" : NoMatch, 13f, Inks(p, false).Place).RowH(RowH).Selectable();
            yield break;
        }
        var rows = new Layout.Node[results.Length];
        for (var i = 0; i < results.Length; i++)
        {
            var choice = results[i];
            var at = i;
            var place = WaitChoices.PlaceOf(choice);
            var lit = i == _search.SelectedIndex;
            var ink = Inks(p, lit);
            // The lit row also has a mark, so the colour does not carry it alone.
            var shownCode = lit ? "▸ " + choice.Code : choice.Code;
            var row = Layout.Builder.HStack(
                    Layout.Builder.Text(shownCode, RowText, ink.Code).WFixed(CodeWidth).Whole(choice.Code),
                    Layout.Builder.Text(choice.Title, RowText, ink.Title).WStar().Whole(choice.Title),
                    Layout.Builder.Text(place, RowText, ink.Place, TextAlign.Far).WStar(1f, 0f, PlaceMax).Whole(place).CollapseBelow(MinSide))
                .WithGap(10f)
                .CrossCenter()
                .PadX(6f)
                .RowH(RowH)
                .BgHover(p.RowHoverBg)
                .Follows(new HitResult.ButtonHit(PickHit(line.Code, choice.Code)), _ => _search.CommitAt(at));
            rows[i] = lit ? row.Bg(ink.Bg) : row;
        }
        yield return Layout.Builder.VStack(rows).WStar().HAuto();
        if (_search.Matches > results.Length)
        {
            var more = _search.Matches - results.Length;
            yield return Layout.Builder.Text($"and {more} more match: type to narrow the list", 12f, Inks(p, false).Place).RowH(RowH).Selectable();
        }
    }

    private void Choose(FlightLine choice)
    {
        if (_for is not { } target)
        {
            return;
        }
        _for = null;
        _pick(target, choice);
        _changed();
    }

    private sealed class Search(WaitForPicker<TSurface> picker) : SearchInteraction<FlightLine>(picker.Filter, () => picker._changed())
    {
        protected override bool AutoSelectFirstResult => true;

        public int Matches { get; private set; }

        // Forgets the last query so the first frame after an open reads the new box, whatever it held.
        public void Reset()
        {
            LastQuery = "";
            // The rows of the last flight it was open for are dropped, so the first frame never draws them.
            Requery("");
            SelectedIndex = -1;
        }

        // The choices changed under the box: asked again with the same words, the highlight kept where it was.
        public void Sync()
        {
            var at = SelectedIndex;
            LastQuery = Input.Text;
            Requery(Input.Text);
            SelectedIndex = Results.Length == 0 ? -1 : Math.Clamp(at, 0, Results.Length - 1);
        }

        protected override ImmutableArray<FlightLine> Query(string text)
        {
            var all = WaitChoices.Match(picker._choices, text);
            Matches = all.Length;
            return all.Length > WaitChoices.Shown ? [.. all.Take(WaitChoices.Shown)] : all;
        }

        protected override void Commit(FlightLine result) => picker.Choose(result);

        // Enter with nothing highlighted (no flight matches): nothing to pick.
        protected override void CommitRawQuery(string text)
        {
        }

        protected override void Dismiss()
        {
            picker.Close();
            picker.Release();
        }
    }

    private Action? _release;

    /// <summary>Called when the box is shut by Escape, to give the keyboard back: the host's focus.</summary>
    public Action? OnClosed { get => _release; set => _release = value; }

    private void Release() => _release?.Invoke();
}
