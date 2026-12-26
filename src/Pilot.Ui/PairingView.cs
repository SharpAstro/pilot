using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The pairing of two machines, which the Fleet page shows in place of the fleet while it is open, as the Flights page shows the new-flight wizard: the code to type on the other machine, a field for the one that machine
/// shows, and what the pairing lets in. The window and the terminal run the same one.
/// <para>The cards of a pairing (<see cref="CardRow.Pairing"/>) only say that there is one and lead here (<see cref="Open"/>): none of them takes a code or has the pairing's choices. By itself it opens for a pairing that this
/// window began, and for no other (<see cref="PilotChrome{TSurface}.BeginPairing"/>): somebody else's ask never takes the page from under a person.</para>
/// <para>It follows the pairing from one card to the next (<see cref="Follow"/>) and says at the end how it went. Its answers go the way of every card's (<see cref="CardsView{TSurface}.OnAnswerWords"/>). Whether a typed code
/// is right the node alone knows: the one it waits for is in no card, so there is nothing to compare here.</para>
/// </summary>
internal sealed class PairingView<TSurface>
{
    // Night draws every word in red on black, and of its reds only FailedText reads at 4.5:1 there, as in RebootBand.
    private static bool Night => ReferenceEquals(Palette.Current, Palette.Night);
    private static RGBAColor32 Bright => Night ? Palette.Current.FailedText : Palette.Current.Bright;
    private static RGBAColor32 Body => Night ? Palette.Current.FailedText : Palette.Current.Body;
    private static RGBAColor32 Dim => Night ? Palette.Current.FailedText : Palette.Current.Dim;
    private static RGBAColor32 Failed => Night ? Palette.Current.FailedText : Palette.Current.Failed;

    /// <summary>The widest the view is, in design units: a sentence across a whole wide window is hard to read, and what is said of the code is to stand by it.</summary>
    private const float ColumnWidth = 720f;

    private const float HeadingSize = 22f;
    private const float StepSize = 16f;
    private const float CodeSize = 52f;
    private const float FieldSize = 28f;
    private const float SmallSize = 13f;

    /// <summary>The hint under the field, as other pages say their keys beside one.</summary>
    internal const string FieldKeys = "Enter sends · Esc goes back";

    /// <summary>What stands under the field while the node looks at the code.</summary>
    internal const string CheckingWords = "Checking the code…";

    private readonly CardsView<TSurface> _cards;

    // The card that is shown, as the node said it last; null while the view is shut.
    private CardRow? _card;

    // What was said of the last answer when it was refused: that the code was wrong, as a rule.
    private string? _refused;

    // Whether the field is to have the keyboard as it is drawn next: a press of the button takes it from there once the press is done, and the next thing is typed there whatever comes of it.
    private bool _typesNext;

    // The pairings as they were taken last, and those of them that wait.
    private IReadOnlyList<CardRow>? _taken;
    private IReadOnlyList<CardRow> _open = [];

    /// <param name="cards">The cards of the window: their answers and the state of a press are one, wherever it was made.</param>
    public PairingView(CardsView<TSurface> cards)
    {
        _cards = cards;
        // Enter is taken on the key itself: a field's own commit runs later, on another thread, where a second Enter could overtake it.
        Code.OnKeyOverride = key =>
        {
            if (key != TextInputKey.Enter)
            {
                return false;
            }
            Send();
            return true;
        };
        Code.OnCancel = Close;
    }

    /// <summary>Whether the page shows it.</summary>
    public bool IsOpen => _card is not null;

    /// <summary>The card that is shown now, or null.</summary>
    internal CardRow? Shown => _card;

    /// <summary>Whether a person is at a pairing here that is not over.</summary>
    public bool Busy => _card is { } card && !IsOver(card);

    /// <summary>The scroll of the view, whose bar the page paints and whose viewport holds its text.</summary>
    internal ListScrollController Scroll { get; } = new() { Mode = ScrollBarMode.Interactive };

    /// <summary>The field for the code that the other machine shows. It takes what a code is written with (digits, blanks and hyphens), typed or pasted, and nothing else.</summary>
    public TextInputState Code { get; } = new CodeInput { Placeholder = "six digits" };

    /// <summary>Whether it stands in a terminal, where a key opens a pairing that waits, and no pointer finds the cross or says what it does: the keys are then said where the window has none to say.</summary>
    public bool Terminal { get; set; }

    /// <summary>The pairings that wait for a person who is at none here, the newest first: the Fleet page has a line for each, with the way in, also above one that is over.</summary>
    public IReadOnlyList<CardRow> Waiting => Busy ? [] : _open;

    /// <summary>Shows the pairing that <paramref name="card"/> is about.</summary>
    public void Open(CardRow card)
    {
        if (card.Id != _card?.Id)
        {
            Clear();
            Scroll.AtomOffset = 0;
        }
        _card = card;
    }

    /// <summary>Shuts the view, which ends nothing: the pairing goes on, its card stays, and the page has the way back to it.</summary>
    public void Close()
    {
        _card = null;
        Clear();
    }

    private void Clear()
    {
        _refused = null;
        Code.Text = "";
        Code.CursorPos = 0;
    }

    /// <summary>
    /// Takes what this window's node says of its pairings (<see cref="CardsScreen.Pairings"/>), once a frame in either host and before the page is built. The card shown is then as it is now. Once the code of a machine that
    /// asked was right its card closes, and the one with the code to type over there (<see cref="CardKinds.PairReply"/>) takes its place here, whether it comes with that or a moment later. A card that is gone without a word
    /// is over. <paramref name="now"/> is null while the node does not answer: what is shown stays.
    /// </summary>
    public void Follow(IReadOnlyList<CardRow>? now)
    {
        if (!ReferenceEquals(now, _taken))
        {
            _taken = now;
            _open = [.. (now ?? []).Where(c => c.State == CardState.Open)];
        }
        if (_card is not { } card)
        {
            return;
        }
        if (now is not null)
        {
            card = now.FirstOrDefault(c => c.Id == card.Id) ?? (card.State == CardState.Closed ? card : card with { State = CardState.Closed });
            // Raised after the ask: what an earlier pairing with that machine left behind is not this one's.
            if (card is { Kind: CardKinds.PairAsked, State: CardState.Closed } && _open.FirstOrDefault(c => c.Kind == CardKinds.PairReply && Is(c, card.Pairing?.Name) && c.At >= card.At) is { } reply)
            {
                Open(reply);
                return;
            }
            _card = card;
        }
        if (_cards.WorkingOn(card) is null && _cards.RefusedOn(card) is { Length: > 0 } said)
        {
            // Said here, and then not on the card as well, which only says that there is a pairing.
            Clear();
            _refused = said;
            _cards.NoteRefused(card.Id, _cards.NodeOf(card)?.Name, null);
        }
    }

    /// <summary>Whether <paramref name="card"/> is about a pairing with the machine called <paramref name="name"/>.</summary>
    internal static bool Is(CardRow card, string? name) => name is not null && string.Equals(card.Pairing?.Name, name, StringComparison.OrdinalIgnoreCase);

    // The choice that sends what is typed, and the one that ends the pairing, each with its number from 1, as an answer names it; null where the card has none.
    private static (CardChoice Choice, int Number)? YesOf(CardRow card) => Find(card, c => c.AsksFor is not null);

    private static (CardChoice Choice, int Number)? NoOf(CardRow card) => Find(card, c => c.AsksFor is null);

    private static (CardChoice Choice, int Number)? Find(CardRow card, Predicate<CardChoice> which) =>
        Array.FindIndex(card.Choices, which) is >= 0 and var at ? (card.Choices[at], at + 1) : null;

    private static string HitOf(CardRow card, int number) => $"card:{card.Id}:{number}";

    // An answer closes its card before the node has looked at the code, with the choice as its outcome, and opens it again when the code was wrong: until then it is being looked at, and nothing is over.
    private static bool IsAnswered(CardRow card) => card.Answering is not null || card.State == CardState.Closed && YesOf(card) is { } yes && card.Outcome == yes.Choice.Label;

    private static bool IsOver(CardRow card) => card.State == CardState.Closed && !IsAnswered(card);

    private void Send()
    {
        if (_card is not { State: CardState.Open } card || YesOf(card) is not { } yes || _cards.WorkingOn(card) is not null)
        {
            return;
        }
        _typesNext = true;
        if (!Code.Text.Any(char.IsAsciiDigit))
        {
            return;
        }
        var typed = Code.Text.Trim();
        // Empty from here on, so that a second Enter sends nothing while the node looks at this one: each try counts.
        Clear();
        _cards.OnAnswerWords?.Invoke(card, yes.Number, typed);
    }

    /// <summary>Escape shuts the view, as its cross does; the fleet's own keys wait while it is open.</summary>
    public bool HandleInput(InputEvent evt)
    {
        if (evt is not InputEvent.KeyDown { Key: InputKey.Escape })
        {
            return false;
        }
        Close();
        return true;
    }

    /// <summary>The view as a tree, in the space that the fleet takes otherwise.</summary>
    /// <param name="here">What this machine is called, which is what the other one names it by; null when that is not known.</param>
    internal Layout.Node Tree(string? here)
    {
        if (_card is not { Pairing: { } pairing } card)
        {
            return Layout.Builder.Spacer();
        }
        // The cross stands at the page's right, as the wizard's does.
        var heading = Layout.Builder.HStack(
                Layout.Builder.Text($"Pair with {pairing.Name}", HeadingSize, Bright).Selectable().WStar(),
                Layout.Builder.IconAction(Layout.IconKind.Close, Close, UiThemes.Current, "Back to the fleet (Escape). The pairing goes on.", hit: new HitResult.ButtonHit("pairing:close"), iconSize: 12f).WithCursor(CursorKind.Pointer))
            .CrossCenter().WStar().HAuto();
        var steps = Layout.Builder.VStack([.. IsOver(card) ? Ended(card) : Steps(card, pairing, here)]).WStar(1f, 0f, ColumnWidth).HAuto();
        return Layout.Builder.VStack(heading, steps).WithScroll(Scroll).Pad(16f, 10f).Stretch();
    }

    private IEnumerable<Layout.Node> Steps(CardRow card, PairingRow pairing, string? here)
    {
        if (pairing.Show is { } code)
        {
            yield return Gap(16f);
            yield return WrappedProse.Of(WhereToType(pairing, here), StepSize, Bright);
            yield return Gap(8f);
            yield return CodeBox(code);
        }
        if (pairing.Waits && YesOf(card) is { } yes)
        {
            yield return Gap(pairing.Show is null ? 16f : 28f);
            yield return WrappedProse.Of($"{(pairing.Show is null ? "Type" : "Then type")} the code that {pairing.Name} shows", StepSize, Bright);
            yield return Gap(8f);
            if (_typesNext)
            {
                _typesNext = false;
                _cards.Ui.Focus.Focus(Code);
            }
            yield return Layout.Builder.TextInput(Code, FieldSize, Palette.Input, focusOnOpen: true).RowH(48f).WStar(1f, 0f, 240f);
            yield return Gap(6f);
            // Something always stands in this line, so the button under it moves only for a refusal that takes more than one.
            yield return _cards.WorkingOn(card) == HitOf(card, yes.Number) || IsAnswered(card) && _refused is null ? WrappedProse.Of(CheckingWords, SmallSize, Dim)
                : _refused is { } wrong ? Refusal(WithoutChoice(wrong, yes.Choice))
                : WrappedProse.Of(FieldKeys, SmallSize, Dim);
            yield return Gap(10f);
            // Under the field, never beside it: a machine's name has digits too, and is not to stand in one line with the code.
            yield return Button(card, yes, Layout.ButtonKind.Accent, Send);
        }
        if (pairing.Warning is { Length: > 0 } warning)
        {
            yield return Gap(28f);
            yield return WarningBox(warning);
        }
        if (card.Detail is { Length: > 0 } detail)
        {
            yield return Gap(pairing.Warning is null ? 28f : 12f);
            yield return WrappedProse.Lines(detail.Split('\n'), SmallSize, Body);
        }
        if (NoOf(card) is { } no)
        {
            yield return Gap(28f);
            yield return Button(card, no, Layout.ButtonKind.Standard, () => _cards.OnAnswer?.Invoke(card, no.Number));
            if (!pairing.Waits && _refused is { } said)
            {
                yield return Gap(6f);
                yield return Refusal(said);
            }
        }
        if (Terminal && !pairing.Waits)
        {
            yield return Gap(16f);
            yield return WrappedProse.Of("Esc goes back", SmallSize, Dim);
        }
    }

    private IEnumerable<Layout.Node> Ended(CardRow card)
    {
        yield return Gap(16f);
        yield return WrappedProse.Of(HowItEnded(card), StepSize, Bright);
        yield return Gap(20f);
        yield return Layout.Builder.Button("Close", Layout.ButtonKind.Accent, Close, UiThemes.Current, hit: new HitResult.ButtonHit("pairing:over"));
        if (Terminal)
        {
            yield return Gap(16f);
            yield return WrappedProse.Of("Esc closes", SmallSize, Dim);
        }
    }

    // The other machine calls this one by its name, which stands at the front of the card there.
    private static string WhereToType(PairingRow pairing, string? here) =>
        !pairing.Waits ? $"Now type this on {pairing.Name}"
        : here is not null ? $"On {pairing.Name}, open \"{here} wants to pair\" and type"
        : $"On {pairing.Name}, open the card that says that this machine wants to pair, and type";

    private string HowItEnded(CardRow card)
    {
        if (card.Outcome is not { Length: > 0 } outcome)
        {
            return "This pairing is over.";
        }
        // A no is kept with its button's words, which do not say what came of it.
        if (NoOf(card)?.Choice.Label == outcome)
        {
            return "It was ended on this machine, and nothing was let in.";
        }
        if (outcome.StartsWith("dismissed", StringComparison.Ordinal))
        {
            return "Its card was dismissed on this machine.";
        }
        // The press that ended it was refused in the same words, with what can be done now after them: they are said once.
        var said = _refused is { } refused && YesOf(card) is { } yes ? WithoutChoice(refused, yes.Choice) : "";
        return Sentence(said.StartsWith(outcome, StringComparison.OrdinalIgnoreCase) ? said : outcome);
    }

    // The node puts the choice before its reason (Pair with SE1 was refused: ...), and here the reason stands right by that choice's field.
    private static string WithoutChoice(string said, CardChoice choice) =>
        $"{choice.Label} was refused: " is var lead && said.StartsWith(lead, StringComparison.Ordinal) ? said[lead.Length..] : said;

    private static Layout.Node Refusal(string words) => WrappedProse.Of(Sentence(words), StepSize, Failed);

    private static string Sentence(string words) => words.Trim() is { Length: > 0 } said ? $"{char.ToUpperInvariant(said[0])}{said[1..]}{(char.IsPunctuation(said[^1]) ? "" : ".")}" : "";

    private Layout.Node Button(CardRow card, (CardChoice Choice, int Number) of, Layout.ButtonKind kind, Action press)
    {
        var (label, hit) = (of.Choice.Label, HitOf(card, of.Number));
        return IsAnswered(card)
            ? Waits(card.Answering is { } answering ? answering.Choice == label : of.Choice.AsksFor is not null && _refused is null)
            : _cards.Presses.Button(_cards.PressKey(card), hit, () => Layout.Builder.Button(label, kind, press, UiThemes.Current, hit: new HitResult.ButtonHit(hit)), Waits);

        Layout.Node Waits(bool pressed) => CardsView<TSurface>.Dead(pressed ? $"{label} …" : label, "Waiting for the node");
    }

    // The code has a place of its own, with room round it, and nothing else in its line. A page too narrow for the whole of it has its two halves one below the other, as a digit that is cut off would be missed there.
    private static Layout.Node CodeBox(string code)
    {
        var halves = code.Split(' ');
        return Layout.Builder.HStack(Layout.Builder.WrapH([.. halves.Select((half, i) => Layout.Builder.Text(i < halves.Length - 1 ? $"{half} " : half, CodeSize, Bright).Bold().Selectable().WAuto())]).WAuto())
            .Pad(28f, 10f)
            .Bg(Palette.Current.PanelBg)
            .Border(Palette.Current.CardBorder, 1f, 6f)
            .WAuto()
            .HAuto();
    }

    private static Layout.Node WarningBox(string warning) =>
        Layout.Builder.Grid(4,
                Layout.Builder.Spacer().Bg(Palette.Current.Held).HStar(),
                Layout.Builder.Spacer(),
                Layout.Builder.VStack(WrappedProse.Of(warning, StepSize, Bright)).Pad(0f, 8f).WStar().HAuto(),
                Layout.Builder.Spacer())
            .WithColumns(Layout.Sizing.Fixed(4f), Layout.Sizing.Fixed(10f), Layout.Sizing.Star(), Layout.Sizing.Fixed(10f))
            .WithAutoRows()
            .Bg(Palette.Current.PanelBg)
            .WStar()
            .HAuto();

    private static Layout.Node Gap(float height) => Layout.Builder.Spacer().RowH(height);

    /// <summary>The line of a pairing that waits, at the top of the Fleet page: what its card says, and the way in.</summary>
    internal Layout.Node Line(CardRow card)
    {
        var parts = new List<Layout.Node>
        {
            Layout.Builder.Spacer().Bg(Palette.Current.Held).WFixed(4f).HStar(),
            Layout.Builder.Text(card.Title, 14f, Bright).Selectable().WStarUpToContent().Whole(card.Title),
            Layout.Builder.VStack(Layout.Builder.Button(ChoiceListRule.OpenLabel, Layout.ButtonKind.Accent, () => _cards.OnPairing?.Invoke(card), UiThemes.Current, hit: new HitResult.ButtonHit($"fleet:pairing:{card.Id}")))
                .Pad(0f, 6f).WAuto().HAuto(),
        };
        if (Terminal && ReferenceEquals(card, _open.FirstOrDefault()))
        {
            // The key opens the newest, which is this one.
            parts.Add(Layout.Builder.Text("p opens it", SmallSize, Dim).Selectable().WAuto());
        }
        parts.Add(Layout.Builder.Spacer().WStar());
        // As tall as its button with some room round it, which is one row of a terminal.
        return Layout.Builder.HStack([.. parts]).WithGap(12f).CrossCenter().WStar().HAuto().Bg(Palette.Current.PanelBg);
    }

    private sealed class CodeInput : TextInputState
    {
        public override void InsertText(string input) => base.InsertText(string.Concat(input.Where(c => char.IsAsciiDigit(c) || c is ' ' or '-')));
    }
}
