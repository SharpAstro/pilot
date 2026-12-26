using System.Collections.Immutable;
using System.Text;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Gui;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The pairing of two machines in the window and in the terminal (<see cref="PairingView{TSurface}"/>): what it shows and in which order, how its field sends a code, how it follows the pairing from card to card, and that
/// the cards of a pairing do nothing but lead to it. The cards are made up (<see cref="PairingCards"/>), and no node is asked anything.
/// </summary>
public sealed class PairingViewTests
{
    private const int H = 900;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NodeSummary Summary(string prefix) => new()
    {
        Connected = true, Status = "live", Stream = "s-" + prefix,
        Node = new NodeInfo { WireVersion = 1, Version = "2.2.1", MachineName = "DESKTOP-7", MachinePrefix = prefix, ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = "s-" + prefix },
    };

    /// <summary>DE1's Fleet page, or that of another machine: itself, LE1 that is paired with it, and one that is not.</summary>
    private static FleetScreen Fleet(string here = "DE1") => new(
        [FleetLine.From("node.sock", true, true, null, Summary(here)), FleetLine.From("10.0.0.3:47731", false, true, null, Summary("LE1")), FleetLine.NotPaired("10.0.0.4:47731", "SE1 SURFACE-2", "SE1")], Live.At);

    /// <summary>A window as Pilot.Gui has it, drawn on the CPU: its chrome, and the router its keys and presses go through.</summary>
    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        private readonly InputRouter _router;
        private readonly string _here;
        private readonly int _width;
        private ImmutableArray<Layout.ArrangedNode<float>> _drawn = [];
        private ImmutableArray<Layout.ArrangedNode<float>> _over = [];
        private CardsScreen _cards = CardsScreen.Empty;
        private int _frames;

        public Window(string here = "DE1", int width = 1280, float dpi = 1f, float textScale = 1f)
        {
            (_here, _width) = (here, width);
            _renderer = new RgbaImageRenderer((uint)width, H);
            var sessions = new SessionsView<RgbaImage>(_renderer);
            Chrome = new PilotChrome<RgbaImage>(_renderer, sessions) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddSeconds(_frames), DpiScale = dpi, TextScale = textScale };
            Chrome.Notifications.Open = false;
            Chrome.Cards.OnAnswer = (card, number) => Sent.Add($"{card.Id} {number}");
            Chrome.Cards.OnAnswerWords = (card, number, words) => Sent.Add($"{card.Id} {number} {words}");
            Chrome.Cards.OnDismiss = card => Sent.Add($"{card.Id} dismiss");
            Chrome.Cards.OnChatAbout = _ => Sent.Add("chat");
            var check = Chrome.Fleet.Arranged.ShouldNotBeNull();
            Chrome.Fleet.Arranged = nodes =>
            {
                _drawn = nodes;
                check(nodes);
            };
            var checkOver = Chrome.NotificationsLayer.Arranged.ShouldNotBeNull();
            Chrome.NotificationsLayer.Arranged = nodes =>
            {
                _over = nodes;
                checkOver(nodes);
            };
            _router = new InputRouter(sessions.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => Chrome.Widgets, Unhandled = evt => Chrome.PageWidget.HandleInput(evt) };
            Draw();
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public PairingView<RgbaImage> View => Chrome.Pairing;

        /// <summary>What was asked of the node, in order: the card, the number of the choice, and the words with it.</summary>
        public List<string> Sent { get; } = [];

        public TextInputState? Keyboard => Chrome.Sessions.Ui.Focus.Current;

        /// <summary>This window's node says these cards, and a frame is drawn of them.</summary>
        public void Says(params CardRow[] cards) => Shows(CardsScreen.From(cards, now: Live.At));

        public void Shows(CardsScreen cards)
        {
            _cards = cards;
            Draw();
        }

        public void Draw()
        {
            _frames++;
            Chrome.Render(new SessionsScreen([], "node.sock", Live.At), null, _cards, null, Fleet(_here), new RectF32(0, 0, _width, H));
            _router.AfterPaint();
        }

        /// <summary>The Fleet page below its header as it was drawn, its words in order.</summary>
        public string Page => string.Join(' ', Body.Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value.Trim()));

        /// <summary>What the toasts say, as wide as they are drawn over the page: a text that is cut there lacks its end.</summary>
        public string Toasts => string.Join(' ', _over.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds is { Width: > 0, Height: > 0 }).Select(a => Text(a).Value.Trim()));

        /// <summary>Each text of the Fleet page below its header, where it was drawn.</summary>
        public IReadOnlyList<Layout.ArrangedNode<float>> Body =>
        [
            .. _drawn.SkipWhile(a => a.Node is not Layout.Node.Leaf { Content: Layout.Content.Text { Value: "?" } }).Skip(1)
                .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var said } } && !string.IsNullOrWhiteSpace(said) && a.Bounds is { Width: > 0, Height: > 0 })
                .SkipWhile(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).FontSize <= 12f && a.Bounds.Y < 64f),
        ];

        /// <summary>How wide the bold <paramref name="text"/> is as it is drawn, whatever room it has.</summary>
        public float WidthOf(Layout.Content.Text text) =>
            _renderer.MeasureText(text.Value.AsSpan().Trim(), PilotWidgetBase<RgbaImage>.BoldFaceOf(SessionsCapture.FontPath).ShouldNotBeNull(), Chrome.LayoutScale * text.FontSize).Width;

        /// <summary>Where the field for the code was drawn, or null.</summary>
        public Rect<float>? Field => _drawn.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.TextInput { State: var state } } && ReferenceEquals(state, View.Code)).Select(a => (Rect<float>?)a.Bounds).FirstOrDefault();

        private List<ClickableRegion> Regions
        {
            get
            {
                var regions = new List<ClickableRegion>();
                foreach (var widget in Chrome.Widgets)
                {
                    widget.CollectPaintedRegions(regions);
                }
                return regions;
            }
        }

        /// <summary>The buttons drawn whose names begin with <paramref name="prefix"/>, in the order they were painted.</summary>
        public IReadOnlyList<string> Buttons(string prefix) =>
            [.. Regions.Select(r => r.Result).OfType<HitResult.ButtonHit>().Select(b => b.Action).Where(a => a.StartsWith(prefix, StringComparison.Ordinal)).Distinct()];

        /// <summary>Presses the button as the mouse does, and draws the next frame.</summary>
        public void Press(string action)
        {
            var at = Regions.Last(r => r.Result is HitResult.ButtonHit b && b.Action == action);
            var (x, y) = (at.X + at.Width / 2f, at.Y + at.Height / 2f);
            Send(new InputEvent.MouseDown(x, y, MouseButton.Left, InputModifier.None));
            Send(new InputEvent.MouseUp(x, y, MouseButton.Left));
            Draw();
        }

        public void Key(InputKey key)
        {
            Send(new InputEvent.KeyDown(key, InputModifier.None));
            Draw();
        }

        public void Type(string text)
        {
            Send(new InputEvent.TextInput(text));
            Draw();
        }

        private void Send(InputEvent evt) => _ = Chrome.HandleInput(evt) || _router.Handle(evt);

        public void Dispose() => _renderer.Dispose();
    }

    /// <summary>A window with the pairing open that <paramref name="card"/> is about.</summary>
    private static Window At(CardRow card, int width = 1280, float dpi = 1f, float textScale = 1f)
    {
        var window = new Window(card.Kind == CardKinds.PairCode ? "DE1" : "SE1", width, dpi, textScale);
        window.Says(card);
        window.Chrome.OpenPairing(card);
        window.Draw();
        return window;
    }

    // ---- what it shows ----

    [Fact]
    public void TheMachineThatAsksShowsItsCodeThenTheFieldForTheOtherOneThenWhatIsLetIn()
    {
        using var window = At(PairingCards.Code());

        window.Page.ShouldBe($"Pair with SE1 On SE1, open \"DE1 wants to pair\" and type 945 451 Then type the code that SE1 shows Enter sends · Esc goes back Pair with SE1 {PairingCards.Code().Detail} Stop the pairing");
    }

    [Fact]
    public void TheMachineThatIsAskedShowsTheFieldFirstAndNoCode()
    {
        using var window = At(PairingCards.Asked());

        window.Page.ShouldBe($"Pair with DE1 Type the code that DE1 shows Enter sends · Esc goes back Pair with DE1 {PairingCards.Asked().Detail} Refuse DE1");
    }

    [Fact]
    public void TheCodeToTypeBackStandsAloneWithTheWayToStop()
    {
        using var window = At(PairingCards.Reply());

        window.Page.ShouldBe($"Pair with DE1 Now type this on DE1 195 215 {PairingCards.Reply().Detail} Stop the pairing");
        window.Field.ShouldBeNull();
    }

    [Fact]
    public void WhatHasToBeKnownFirstStandsAboveWhatThePairingLetsIn()
    {
        var warning = PairingCards.TakesPlace("DE1");
        using var window = At(PairingCards.Asked(warning: warning));

        window.Page.ShouldContain($" Pair with DE1 {warning} {PairingCards.Asked().Detail} Refuse DE1");
    }

    /// <summary>The summary of a card is for the card: the pairing says what its own row does.</summary>
    [Fact]
    public void TheCardsSummaryIsNotSaidInThePairing()
    {
        using var window = At(PairingCards.Asked());

        window.Page.ShouldNotContain("Another machine asks to be paired");
    }

    [Fact]
    public void AMachineThatDoesNotKnowItsOwnNameSaysWhichCardToOpenInOtherWords()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        chrome.OpenPairing(PairingCards.Code());

        PageButtonFeedbackTests.Words(chrome.Fleet.Tree(new FleetScreen([], Live.At))).ShouldContain("On SE1, open the card that says that this machine wants to pair, and type");
    }

    /// <summary>A machine's name has digits, as a code has: nothing stands in one line with the code that is shown, nor with the field for the other one.</summary>
    [Fact]
    public void NothingStandsInOneLineWithACode()
    {
        using var window = At(PairingCards.Code());
        var code = window.Body.Where(a => Text(a).FontSize > 40f).ToList();
        code.Select(a => Text(a).Value).ShouldBe(["945 ", "451"]);
        code[1].Bounds.Y.ShouldBe(code[0].Bounds.Y, "with room for it the code is in one line");
        var field = window.Field.ShouldNotBeNull();

        foreach (var other in window.Body.Except(code))
        {
            Beside(other.Bounds, code[0].Bounds).ShouldBeFalse(other.ToString());
            Beside(other.Bounds, field).ShouldBeFalse(other.ToString());
        }

        static bool Beside(Rect<float> a, Rect<float> b) => a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
    }

    private static Layout.Content.Text Text(Layout.ArrangedNode<float> leaf) => (Layout.Content.Text)((Layout.Node.Leaf)leaf.Node).Content;

    /// <summary>A digit that is cut off is one that nobody misses: in the narrowest window, and with the largest text, the code is whole.</summary>
    [Theory]
    [InlineData(1280, 1f, 1f)]
    [InlineData(500, 1.5f, 1f)]
    [InlineData(900, 1f, 2.25f)]
    public void NoDigitOfTheCodeIsEverCutOff(int width, float dpi, float textScale)
    {
        using var window = At(PairingCards.Code(), width, dpi, textScale);
        var code = window.Body.Where(a => Text(a).FontSize > 40f).ToList();
        // In a window this narrow the strip of the For you bar stands over the page's right edge.
        var room = window.View.Scroll.Viewport;
        var right = room.X + room.Width - NotificationsHost.StripWidth * window.Chrome.LayoutScale;

        string.Concat(code.Select(a => Text(a).Value)).ShouldBe("945 451");
        code.ShouldAllBe(half => half.Bounds.X >= room.X && half.Bounds.X + window.WidthOf(Text(half)) <= right);
    }

    // ---- the field ----

    [Fact]
    public void TheKeyboardIsInTheFieldAsThePairingOpens()
    {
        using var window = new Window("SE1");
        window.Says(PairingCards.Asked());
        window.Keyboard.ShouldBeNull();

        window.Chrome.OpenPairing(PairingCards.Asked());
        window.Draw();

        window.Keyboard.ShouldBeSameAs(window.View.Code);
        window.View.Code.Text.ShouldBe("");
    }

    [Theory]
    [InlineData("945451", "945451")]
    [InlineData("945 451", "945 451")]
    [InlineData("945-451", "945-451")]
    [InlineData("DE1: 945 451\r\n", "1 945 451")]
    [InlineData("nine", "")]
    public void TheFieldTakesDigitsBlanksAndHyphensAndNothingElse(string typed, string taken)
    {
        using var window = At(PairingCards.Asked());

        window.Type(typed);

        window.View.Code.Text.ShouldBe(taken);
    }

    [Fact]
    public void EnterSendsTheCodeAsTheAnswerOfItsCardAndASecondEnterNothing()
    {
        using var window = At(PairingCards.Asked());

        window.Type("945 ");
        window.Type("451");
        window.Key(InputKey.Enter);
        window.Key(InputKey.Enter);

        window.Sent.ShouldBe(["c1 1 945 451"]);
        window.View.Code.Text.ShouldBe("");
        window.Keyboard.ShouldBeSameAs(window.View.Code);
    }

    [Fact]
    public void TheButtonUnderTheFieldSendsTheCodeToo()
    {
        using var window = At(PairingCards.Code());

        window.Press("card:c3:1");
        window.Sent.ShouldBeEmpty("nothing was typed yet, and each try counts");
        window.Type("195215");
        window.Press("card:c3:1");

        window.Sent.ShouldBe(["c3 1 195215"]);
        window.Keyboard.ShouldBeSameAs(window.View.Code, "the press leaves the keyboard where the next code is typed");
    }

    [Fact]
    public void WhileTheNodeLooksAtACodeThePageSaysSoAndNothingElseIsSent()
    {
        using var window = At(PairingCards.Code());
        window.Type("195 215");
        window.Key(InputKey.Enter);
        window.Chrome.Cards.NoteWorking(PairingCards.Code(), "card:c3:1");
        window.Draw();

        window.Page.ShouldContain($" {PairingView<RgbaImage>.CheckingWords} Pair with SE1 … ");
        window.Buttons("card:c3:").ShouldBeEmpty();
        window.Type("195 215");
        window.Key(InputKey.Enter);
        window.Sent.Count.ShouldBe(1);
        // The answer closes the card first, with the choice as its outcome, and opens it again when the code was wrong: nothing is over for that.
        window.Says(PairingCards.Code().Looked());
        window.Page.ShouldContain(PairingView<RgbaImage>.CheckingWords);
        window.Chrome.Cards.NoteWorking(PairingCards.Code(), null);
        window.Draw();
        window.Page.ShouldContain(PairingView<RgbaImage>.CheckingWords);
        window.Keyboard.ShouldBeSameAs(window.View.Code);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AWrongCodeIsSaidUnderTheFieldWhichIsEmptyAndHasTheKeyboard(bool answerBeforeTheCardIsOpenAgain)
    {
        using var window = At(PairingCards.Asked());
        window.Type("111 111");
        window.Key(InputKey.Enter);
        window.Says(PairingCards.Asked().Looked());
        if (!answerBeforeTheCardIsOpenAgain)
        {
            window.Says(PairingCards.Asked());
        }
        window.Chrome.Cards.NoteRefused("c1", null, PairingCards.Wrong("DE1", 2));
        window.Draw();
        window.Says(PairingCards.Asked());

        window.Page.ShouldContain("Type the code that DE1 shows That is not the code on DE1's screen; 2 tries left. When it was typed as it stands there, somebody is between the two machines: stop, and pair them on another network. "
            + "Pair with DE1 ");
        window.View.Code.Text.ShouldBe("");
        window.Keyboard.ShouldBeSameAs(window.View.Code);
        // The words go with the next try, and are not said a second time on the card.
        window.Chrome.Notifications.Open = true;
        window.Draw();
        PanelWords(window, PairingCards.Asked()).ShouldNotContain("tries left");
        window.Type("945 451");
        window.Key(InputKey.Enter);
        window.Page.ShouldNotContain("tries left");
        window.Sent.ShouldBe(["c1 1 111 111", "c1 1 945 451"]);
    }

    [Fact]
    public void TheOtherChoiceAnswersTheCardAndSaysThatNothingWasLetIn()
    {
        using var window = At(PairingCards.Reply());

        window.Press("card:c2:1");
        window.Sent.ShouldBe(["c2 1"]);
        window.Says(PairingCards.Reply().Closed("Stop the pairing"));

        window.Page.ShouldBe("Pair with DE1 It was ended on this machine, and nothing was let in. Close");
    }

    // ---- how it follows the pairing ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnceTheCodeWasRightTheOneToTypeOverThereTakesItsPlace(bool atOnce)
    {
        using var window = At(PairingCards.Asked());
        window.Type("945 451");
        window.Key(InputKey.Enter);
        window.Says(PairingCards.Asked().Looked());
        if (!atOnce)
        {
            window.Says(PairingCards.Asked().Closed("the code was right"));
            window.Page.ShouldContain("The code was right.");
        }

        window.Says(PairingCards.Asked().Closed("the code was right"), PairingCards.Reply());

        window.Page.ShouldStartWith("Pair with DE1 Now type this on DE1 195 215 ");
        window.Says(PairingCards.Asked().Closed("the code was right"), PairingCards.Reply().Closed("DE1 is paired with this machine"));
        window.Page.ShouldBe("Pair with DE1 DE1 is paired with this machine. Close");
        window.Press("pairing:over");
        window.View.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public void WhatAnEarlierPairingOrAnotherMachineLeftBehindIsNotTakenForTheReply()
    {
        var asked = PairingCards.Asked(at: PairingCards.At.AddMinutes(3));
        using var window = At(asked);

        window.Says(asked.Closed("Refuse DE1"), PairingCards.Reply(at: PairingCards.At), PairingCards.Reply("c9", PairingCards.At.AddMinutes(4)) with { Pairing = new PairingRow { Name = "LE1", Show = "111 111" } });

        window.View.Shown?.Id.ShouldBe("c1");
        window.Page.ShouldEndWith(" Pair with DE1 It was ended on this machine, and nothing was let in. Close");
    }

    [Theory]
    [InlineData(PairingCards.Paired, "Paired both ways: commands go to SE1 (10.0.0.4:47731) with --node SE1, and everything between the two machines is encrypted. SE1 commands this machine with --node DE1, and every other machine that either is in a fleet with follows by itself.")]
    [InlineData("SE1 refused, or the code was typed wrong there three times", "SE1 refused, or the code was typed wrong there three times.")]
    [InlineData("Stop the pairing", "It was ended on this machine, and nothing was let in.")]
    [InlineData("dismissed", "Its card was dismissed on this machine.")]
    [InlineData(null, "This pairing is over.")]
    public void APairingThatIsOverSaysHowItEnded(string? outcome, string said)
    {
        using var window = At(PairingCards.Code());

        window.Says(PairingCards.Code().Closed(outcome));

        window.Page.ShouldBe($"Pair with SE1 {said} Close");
        window.Field.ShouldBeNull();
        window.Buttons("card:c3:").ShouldBeEmpty();
    }

    [Fact]
    public void TheThirdWrongCodeEndsItAndIsSaidOnce()
    {
        using var window = At(PairingCards.Asked());

        window.Says(PairingCards.Asked().Closed("that was the third wrong code, so the pairing is over"));
        window.Chrome.Cards.NoteRefused("c1", null, "Pair with DE1 was refused: that was the third wrong code, so the pairing is over. Nothing was let in; start it again from DE1");
        window.Draw();

        window.Page.ShouldBe("Pair with DE1 That was the third wrong code, so the pairing is over. Nothing was let in; start it again from DE1. Close");
    }

    [Fact]
    public void ACardThatIsGoneWithoutAWordIsOverAndOneOfANodeThatDoesNotAnswerIsNot()
    {
        using var window = At(PairingCards.Code());

        window.Shows(CardsScreen.Empty with { Pairings = null });
        window.Page.ShouldContain("945 451");
        window.Type("195 215");
        window.Key(InputKey.Enter);
        window.Chrome.Cards.NoteRefused("c3", null, "the node did not answer: no connection could be made");
        window.Draw();
        window.Page.ShouldContain("Then type the code that SE1 shows The node did not answer: no connection could be made. Pair with SE1");

        window.Says();
        window.Page.ShouldBe("Pair with SE1 This pairing is over. Close");
    }

    [Fact]
    public void AStopThatWasRefusedSaysSoWhereThereIsNoFieldToo()
    {
        using var window = At(PairingCards.Reply());

        window.Press("card:c2:1");
        window.Chrome.Cards.NoteRefused("c2", null, "the node did not answer: no connection could be made");
        window.Draw();

        window.Page.ShouldEndWith("Stop the pairing The node did not answer: no connection could be made.");
    }

    /// <summary>A machine whose pairing came to nothing asks again: the way into the new one stands above what became of the old one.</summary>
    [Fact]
    public void AnotherAskHasItsLineAlsoAboveAPairingThatIsOver()
    {
        using var window = At(PairingCards.Asked());

        window.Says(PairingCards.Asked().Closed("that was the third wrong code, so the pairing is over"), PairingCards.Asked("c7", at: PairingCards.At.AddMinutes(2)));

        window.Page.ShouldBe("DE1 wants to pair with this machine Open Pair with DE1 That was the third wrong code, so the pairing is over. Close");
        window.Press("fleet:pairing:c7");
        window.Page.ShouldStartWith("Pair with DE1 Type the code that DE1 shows ");
    }

    // ---- the way out, and the way in ----

    [Fact]
    public void TheWayBackEndsNothingAndThePageHasALineThatLeadsBackIn()
    {
        using var window = At(PairingCards.Asked());
        window.Type("945");

        window.Key(InputKey.Escape);
        (window.View.IsOpen, window.Keyboard).ShouldBe((false, null));
        window.Page.ShouldStartWith("DE1 wants to pair with this machine Open Node ");
        window.Press("fleet:pairing:c1");
        (window.View.Shown?.Id, window.View.Code.Text).ShouldBe(("c1", ""));
        window.Keyboard.ShouldBeSameAs(window.View.Code);

        window.Press("pairing:close");
        window.View.IsOpen.ShouldBeFalse();
        window.Chrome.OpenPairing(PairingCards.Reply());
        window.Says(PairingCards.Reply());
        window.Keyboard.ShouldBeNull();
        window.Key(InputKey.Escape);
        window.View.IsOpen.ShouldBeFalse("with no field on the page the key is the page's");
        window.Sent.ShouldBeEmpty();
    }

    [Fact]
    public void WhileAPairingIsOpenTheFleetBehindItTakesNoKey()
    {
        using var window = new Window("SE1");
        window.Chrome.Show(PilotPage.Fleet);
        window.Says(PairingCards.Reply());
        window.Key(InputKey.Down);
        window.Chrome.Fleet.Selected.ShouldBe(1);

        window.Chrome.OpenPairing(PairingCards.Reply());
        window.Draw();
        window.Key(InputKey.Down);
        window.Chrome.Fleet.Selected.ShouldBe(1);

        // A row that is asked for by name is shown, and the pairing goes on behind its line.
        window.Chrome.LinkFleet();
        window.Chrome.Cards.OnFleet.ShouldNotBeNull()(new NodeMark("10.0.0.3:47731", "10.0.0.3:47731", "LE1", Here: false));
        window.Draw();
        window.Page.ShouldStartWith("Type 195 215 on DE1 Open Node ");
    }

    [Fact]
    public void APairingThatThisWindowBeganOpensByItselfWithItsPage()
    {
        using var window = new Window();
        window.Chrome.Show(PilotPage.Sessions);

        using (window.Chrome.BeginPairing("SE1 · SURFACE-2"))
        {
            window.Draw();
            window.Chrome.Page.ShouldBe(PilotPage.Sessions, "there is nothing to show before the node has begun it");
            window.Says(PairingCards.Code());
        }

        (window.Chrome.Page, window.View.Shown?.Id).ShouldBe((PilotPage.Fleet, "c3"));
        window.Keyboard.ShouldBeSameAs(window.View.Code);
        window.Chrome.Back();
        window.Chrome.Page.ShouldBe(PilotPage.Sessions);
    }

    [Fact]
    public void APersonWhoHasGoneToAnotherPageMeanwhileIsNotTakenAwayFromIt()
    {
        using var window = new Window();
        window.Chrome.Show(PilotPage.Fleet);
        using var _ = window.Chrome.BeginPairing("SE1");
        window.Chrome.Show(PilotPage.Jobs);

        window.Says(PairingCards.Code());

        (window.Chrome.Page, window.View.Shown?.Id).ShouldBe((PilotPage.Jobs, "c3"));
        window.Chrome.Show(PilotPage.Fleet);
        window.Draw();
        window.Page.ShouldContain("945 451");
    }

    /// <summary>One that an assistant began, or another window, or another machine, has its card and its line. So has one that this window asked for and gave up.</summary>
    [Fact]
    public void NoOtherPairingOpensByItself()
    {
        using var window = new Window();
        window.Chrome.Show(PilotPage.Fleet);
        window.Says(PairingCards.Code());
        window.View.IsOpen.ShouldBeFalse();
        window.Page.ShouldStartWith("Pairing with SE1: type 945 451 there Open Node ");

        using (window.Chrome.BeginPairing("LE2"))
        {
            window.Says(PairingCards.Code(), PairingCards.Asked());
        }
        window.Chrome.BeginPairing("SE1").Dispose();
        window.Draw();

        window.View.IsOpen.ShouldBeFalse();
        window.Buttons("fleet:pairing:").ShouldBe(["fleet:pairing:c3", "fleet:pairing:c1"], ignoreOrder: true);
    }

    [Fact]
    public void APairingThatAPersonIsAtIsNotReplacedByAnother()
    {
        using var window = At(PairingCards.Asked());
        window.Type("945");
        using var _ = window.Chrome.BeginPairing("SE1");

        window.Says(PairingCards.Asked(), PairingCards.Code());

        (window.View.Shown?.Id, window.View.Code.Text).ShouldBe(("c1", "945"));
    }

    // ---- its cards ----

    private static string PanelWords(Window window, CardRow card) => PageButtonFeedbackTests.Words(window.Chrome.Cards.PanelCard(card, null));

    public static TheoryData<string> Kinds => [CardKinds.PairAsked, CardKinds.PairCode, CardKinds.PairReply];

    private static CardRow CardOf(string kind, DateTimeOffset? at = null, string? warning = null) =>
        kind switch { CardKinds.PairAsked => PairingCards.Asked(warning: warning, at: at), CardKinds.PairCode => PairingCards.Code(warning: warning, at: at), _ => PairingCards.Reply(at: at) };

    private static void OnlyLeadsToIt(CardRow card, string words, string where)
    {
        words.ShouldContain(card.Title, customMessage: where);
        words.ShouldContain(card.Summary.ShouldNotBeNull(), customMessage: where);
        words.ShouldNotContain(card.Detail.ShouldNotBeNull()[..30], customMessage: where);
        words.ShouldNotContain("Detail", Case.Sensitive, where);
        foreach (var choice in card.Choices)
        {
            words.ShouldNotContain(choice.Label, customMessage: where);
            words.ShouldNotContain(choice.Consequence.ShouldNotBeNull(), customMessage: where);
        }
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ItsCardInThePanelHasOneButtonThatOpensItAndDismiss(string kind)
    {
        var card = CardOf(kind);
        using var window = new Window(kind == CardKinds.PairCode ? "DE1" : "SE1");
        window.Chrome.Notifications.Open = true;
        window.Chrome.Show(PilotPage.Sessions);
        window.Says(card);

        window.Buttons($"card:{card.Id}:").ShouldBe([$"card:{card.Id}:pairing", $"card:{card.Id}:dismiss"]);
        OnlyLeadsToIt(card, PanelWords(window, card), "the panel");
        window.Press($"card:{card.Id}:pairing");

        (window.Chrome.Page, window.View.Shown?.Id, window.Chrome.Notifications.Open).ShouldBe((PilotPage.Fleet, card.Id, false), "the bar would stand over the page that was asked for");
        window.Sent.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ItsRowOnTheNotificationsPageHasTheSameInBothViews(string kind)
    {
        var card = CardOf(kind);
        using var window = new Window(kind == CardKinds.PairCode ? "DE1" : "SE1");
        window.Chrome.Show(PilotPage.Notifications);
        foreach (var view in Enum.GetValues<NotificationsViewMode>())
        {
            window.Chrome.NotificationsPage.Mode = view;
            window.Says(card);
            window.Buttons($"card:{card.Id}:").ShouldBe([$"card:{card.Id}:pairing", $"card:{card.Id}:dismiss"], ignoreOrder: true, customMessage: view.ToString());
            OnlyLeadsToIt(card, PageButtonFeedbackTests.Words(window.Chrome.Cards.FullCard(card, null, closed: false)), view.ToString());
        }

        window.Press($"card:{card.Id}:pairing");

        (window.Chrome.Page, window.View.Shown?.Id).ShouldBe((PilotPage.Fleet, card.Id));
        window.Sent.ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void ItsToastIsWholeAndHasOneButtonThatOpensItAndIsGoneThen(string kind)
    {
        // Raised after the window's first look, or it is no news and has no toast.
        var card = CardOf(kind, Live.At.AddMinutes(5), PairingCards.TakesPlace("DE1"));
        using var window = new Window(kind == CardKinds.PairCode ? "DE1" : "SE1");
        window.Chrome.Show(PilotPage.Sessions);
        window.Says(card);

        window.Chrome.Notifications.Toasts.Toasts.ShouldHaveSingleItem();
        window.Buttons("toast:").ShouldBe([$"toast:{card.Id}:pairing"]);
        OnlyLeadsToIt(card, window.Toasts, "the toast");
        window.Press($"toast:{card.Id}:pairing");

        (window.Chrome.Page, window.View.Shown?.Id).ShouldBe((PilotPage.Fleet, card.Id));
        window.Chrome.Notifications.Toasts.Toasts.ShouldBeEmpty("what it says stands on the page now");
        window.Sent.ShouldBeEmpty();
    }

    [Fact]
    public void APairingThatIsOnThePageAlreadyHasNoToast()
    {
        var asked = PairingCards.Asked(at: Live.At.AddMinutes(5));
        var reply = PairingCards.Reply(at: Live.At.AddMinutes(6));
        using var window = new Window("SE1");
        window.Chrome.OpenPairing(asked);
        window.Says(asked);

        window.Says(asked.Closed("the code was right"), reply);

        window.View.Shown?.Id.ShouldBe("c2");
        window.Chrome.Notifications.Toasts.Toasts.ShouldBeEmpty();
        window.Chrome.Notifications.Bell.Ringing.ShouldBeTrue("the card is on the bar all the same");
    }

    [Fact]
    public void ALinkToItsCardOpensItAlsoOnceThatCardIsClosed()
    {
        using var window = new Window("SE1");
        window.Says(PairingCards.Asked());
        window.Chrome.OpenCardLink(new PilotLink("c1")).ShouldBeNull();
        (window.Chrome.Page, window.View.Shown?.Id, window.Chrome.ShowsLinkedCard("c1")).ShouldBe((PilotPage.Fleet, "c1", true));

        window.View.Close();
        window.Chrome.Show(PilotPage.Home);
        window.Says(PairingCards.Asked().Closed("the code was right"), PairingCards.Reply());
        window.Chrome.OpenCardLink(new PilotLink("c1")).ShouldBeNull();
        window.Draw();

        (window.Chrome.Page, window.View.Shown?.Id).ShouldBe((PilotPage.Fleet, "c2"));
    }

    // ---- which pairings a window sees ----

    [Fact]
    public async Task ThePairingsOfThisWindowsNodeAreSeenWhateverNodesArePickedAndNotWhileItIsAway()
    {
        var (mine, other) = (new FakeNode(), new FakeNode());
        await using var here = new NodeFeed(mine.Open, "node.sock", TimeSpan.FromMilliseconds(20));
        await using var there = new NodeFeed(other.Open, "10.0.0.3:47731", TimeSpan.FromMilliseconds(20));
        here.Start();
        there.Start();
        await mine.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await other.Opened(1).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await mine.SendApplied(Live.Snapshot(1, "s-SE1") with { Cards = [PairingCards.Asked()] });
        await other.SendApplied(Live.Snapshot(1, "s-LE1"));
        var filter = new NodeFilter();
        CardsScreen Cards() => FleetPages.Merge([(new NodeMark("node.sock", "node.sock", "SE1", Here: true), here), (new NodeMark("10.0.0.3:47731", "10.0.0.3:47731", "LE1", Here: false), there)], filter, Live.At).Cards;

        Cards().Pairings.ShouldNotBeNull().Select(c => c.Id).ShouldBe(["c1"]);
        filter.Toggle("10.0.0.3:47731");
        var picked = Cards();
        picked.Open.ShouldBeEmpty();
        picked.Pairings.ShouldNotBeNull().Select(c => c.Id).ShouldBe(["c1"]);

        mine.Refuse = new IOException("connection refused");
        mine.Close();
        await PageButtonFeedbackTests.Until(() => !here.Reach.Connected);
        Cards().Pairings.ShouldBeNull();
    }

    /// <summary>The frame that sees the card opens the pairing, so the card's coming is worth a frame on every page, and with other nodes picked too.</summary>
    [Fact]
    public void APairingThatComesOrEndsIsWorthAFrameOnAnyPage()
    {
        var pages = new FleetPages(new SessionsScreen([], "node.sock", Live.At), new FlightsScreen([], "node.sock", Live.At), new JobsScreen([], "node.sock", Live.At), [], CardsScreen.Empty);
        long Of(params CardRow[] pairings) => FrameWatch.Fingerprint(pages with { Cards = CardsScreen.Empty with { Pairings = pairings } }, Fleet(), Live.At, PilotPage.Jobs);

        var none = Of();
        var open = Of(PairingCards.Code());
        open.ShouldNotBe(none);
        Of(PairingCards.Code()).ShouldBe(open);
        Of(PairingCards.Code().Closed(PairingCards.Paired)).ShouldNotBe(open);
    }

    // ---- the terminal ----

    private sealed class NullViewport(int width, int height) : ITerminalViewport
    {
        public (int Column, int Row) Offset => (0, 0);
        public (int Width, int Height) Size => (width, height);
        public TermCell CellSize => new(10, 20);
        public ColorMode ColorMode => ColorMode.TrueColor;
        public void SetCursorPosition(int left, int top) { }
        public void Write(string text) { }
        public void WriteLine(string? text = null) { }
        public void Flush() { }
        public Stream OutputStream => Stream.Null;
    }

    /// <summary>pilot-tui as its Program.cs has it: the Fleet page's tree in cells, and <see cref="TerminalInput{TSurface}"/> over them.</summary>
    private sealed class Terminal : IDisposable
    {
        private const int Columns = 160, Rows = 50;
        private readonly RgbaImageRenderer _vessel = new(1, 1);
        private readonly CellInputSurface _surface;
        private readonly TerminalInput<RgbaImage> _input;
        private CardsScreen _cards = CardsScreen.Empty;

        public Terminal()
        {
            var sessions = new SessionsView<RgbaImage>(_vessel);
            Chrome = new PilotChrome<RgbaImage>(_vessel, sessions);
            Chrome.ForTerminal();
            Chrome.WithoutScrollBars();
            Chrome.Cards.OnAnswerWords = (card, number, words) => Sent.Add($"{card.Id} {number} {words}");
            Focus = sessions.Ui.Focus;
            _surface = new CellInputSurface(sessions.Ui);
            _input = new TerminalInput<RgbaImage>(Chrome, sessions, Focus, () => { }, () => throw new InvalidOperationException("nothing here quits")) { Router = CellInputRouter.Create(_surface, new BackgroundTaskTracker(), () => { }) };
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public TextInputFocus Focus { get; }

        public List<string> Sent { get; } = [];

        /// <summary>This terminal's node says these cards; the words of the frame drawn of them.</summary>
        public string Says(params CardRow[] cards)
        {
            _cards = CardsScreen.From(cards, now: Live.At);
            return Draw();
        }

        public string Draw()
        {
            Chrome.FollowPairings(_cards);
            var rail = TerminalRail.Tree(Chrome.Page, GlyphMode.Emoji, null, null, Live.At, _input.Show, null, Columns, _input.Chords());
            var page = Chrome.Page == PilotPage.Fleet ? Chrome.Fleet.Tree(Fleet("SE1")) : Layout.Builder.Text("elsewhere", 14f, Palette.Current.Bright).WStar().RowH(16f);
            var arranged = TerminalFrame.Clip(Layout.Engine.Arrange(TerminalFrame.Tree(rail, page, null), new Rect<int>(0, 0, Columns, Rows), CellMeasureContext.PixelAuthored));
            CellLayout.Paint(new NullViewport(Columns, Rows), arranged, _surface);
            _input.Painted();
            _input.Arranged = arranged;
            return TestText.Flat(CellLayout.Describe(arranged));
        }

        public string Key(InputKey key, char? c = null)
        {
            _input.Handle(new InputEvent.KeyDown(key, InputModifier.None), c is { } rune ? new Rune(rune) : null);
            return Draw();
        }

        public void Dispose() => _vessel.Dispose();
    }

    [Fact]
    public void InTheTerminalAKeyOpensThePairingThatWaitsAndItsKeysAreSaid()
    {
        using var terminal = new Terminal();
        terminal.Key(InputKey.P, 'p');
        terminal.Chrome.Page.ShouldBe(PilotPage.Home, "no pairing waits, so the key does nothing");
        terminal.Chrome.Show(PilotPage.Fleet);
        terminal.Says(PairingCards.Asked()).ShouldContain("p opens it");
        terminal.Chrome.Show(PilotPage.Home);
        terminal.Draw();

        terminal.Key(InputKey.P, 'p').ShouldContain(PairingView<RgbaImage>.FieldKeys);

        (terminal.Chrome.Page, terminal.Chrome.Pairing.Shown?.Id).ShouldBe((PilotPage.Fleet, "c1"));
        terminal.Focus.Current.ShouldBeSameAs(terminal.Chrome.Pairing.Code);
        foreach (var c in "9p45 q451")
        {
            terminal.Key(char.IsDigit(c) ? InputKey.D0 + (c - '0') : c == ' ' ? InputKey.Space : InputKey.A + (c - 'a'), c);
        }
        terminal.Chrome.Pairing.Code.Text.ShouldBe("945 451", "in the field a letter is no key of the pages, and no part of a code");
        terminal.Key(InputKey.Enter).ShouldContain("Type the code that DE1 shows");
        terminal.Sent.ShouldBe(["c1 1 945 451"]);

        terminal.Says(PairingCards.Asked().Closed("the code was right"), PairingCards.Reply()).ShouldContain("Esc goes back");
        terminal.Key(InputKey.Escape).ShouldContain("Type 195 215 on DE1");
        terminal.Chrome.Pairing.IsOpen.ShouldBeFalse();
        terminal.Key(InputKey.P, 'p');
        terminal.Says(PairingCards.Reply().Closed("DE1 is paired with this machine")).ShouldContain("Esc closes");
    }

    [Fact]
    public void TheWindowNamesNoKeyThatOnlyTheTerminalHas()
    {
        using var window = new Window("SE1");
        window.Chrome.Show(PilotPage.Fleet);
        window.Says(PairingCards.Reply());
        window.Page.ShouldStartWith("Type 195 215 on DE1 Open Node ");

        window.Chrome.OpenPairing(PairingCards.Reply());
        window.Draw();
        window.Page.ShouldNotContain("Esc");
    }

    /// <summary>
    /// What the program has to tell the chrome, which no test here starts, is looked up in its source, as <see cref="TuiWiresThePullRequestsPageTests"/> does: that Pair was pressed, first of all, as the pairing opens on the
    /// page of that press; and in the terminal the cards of each frame, before the toasts are made (the window's chrome takes them as it renders).
    /// </summary>
    [Fact]
    public void BothProgramsSayWithThePressOfPairThatAPairingBeganAndTheTerminalFollowsIt()
    {
        foreach (var program in new[] { "Pilot.Gui", "Pilot.Tui" })
        {
            TuiWiresThePullRequestsPageTests.Source(program, "Program.cs").ShouldMatch(@"Task<string\?> Connect\(string where, string machine\)\s*\{\s*(//[^\n]*\n\s*)*var begun = chrome\.BeginPairing\(machine\);", program);
        }
        TuiWiresThePullRequestsPageTests.Source("Pilot.Tui", "Program.cs").ShouldMatch(@"chrome\.FollowPairings\(pages\.Cards\);\s*bar\.Sync\(");
    }

    [Fact]
    public void WhatIsSaidWhileAPairingRunsIsWhatToDoWithTheCodes()
    {
        FleetCommands.Pairing("SE1 · SURFACE-2", "10.0.0.4:47731").ShouldBe("pairing with SE1 (10.0.0.4:47731): each of the two shows a code, to be typed on the other one");
    }
}
