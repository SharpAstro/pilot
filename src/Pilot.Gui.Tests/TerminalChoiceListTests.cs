using System.Text;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #953 in pilot-tui: a list card's rows are numbered as <c>pilot answer</c> counts them (a question's option by its tag), one list at a time has the
/// keys (Up and Down move, Enter picks a row or sends from the action, Esc lets go), own words can be typed and sent, and the small surfaces (the cat's
/// bubble) show one way to open a list card and no choice. Drawn on the cell frame with no display.
/// </summary>
public sealed class TerminalChoiceListTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private static CardChoice Choice(string label, string consequence, bool recommended = false, string? asksFor = null) =>
        new() { Label = label, Verb = Verbs.FixPr, Target = "pr/SharpAstro/pilot#1", Args = [label], Consequence = consequence, Recommended = recommended, AsksFor = asksFor };

    // Three options and an own-words choice: the recommended one is drawn first, but each keeps the number pilot answer takes.
    private static CardRow Three() => new()
    {
        Id = "c1", Bin = CardBin.Ring, Kind = "worker-idle", Subject = "flight/PIL1/leg", Title = "PIL1/leg's worker is idle", At = Now, State = CardState.Open,
        Choices =
        [
            Choice("Nudge it to finish", "The worker is told to finish."),
            Choice("Start a fresh worker", "The old worker stops and a new one starts.", recommended: true),
            Choice("Retire the leg", "The leg is dropped."),
            Choice("Answer in your own words", "", asksFor: "Your answer"),
        ],
    };

    private static CardRow Asking() => Three() with
    {
        Id = "c2", Questions =
        [
            new CardQuestion
            {
                Text = "Restart or remind?",
                Options =
                [
                    new CardOption { Tag = "1A", Label = "remind it", Recommended = true, Answer = "Restart or remind? => remind it" },
                    new CardOption { Tag = "1B", Label = "restart it", Answer = "Restart or remind? => restart it" },
                ],
            },
            new CardQuestion
            {
                Text = "Done at check?",
                Options =
                [
                    new CardOption { Tag = "2A", Label = "done", Recommended = true, Answer = "Done at check? => done" },
                    new CardOption { Tag = "2B", Label = "wait", Answer = "Done at check? => wait" },
                ],
            },
        ],
        Choices = [Choice("Answer in your own words", "", asksFor: "Your answers")],
    };

    private sealed class Rig : IDisposable
    {
        private readonly TerminalListKeysTests.Rig _inner = new();
        public PilotChrome<RgbaImage> Chrome => _inner.Chrome;
        public List<(CardRow Card, int Number)> Answers { get; } = [];
        public List<(CardRow Card, int Number, string Words)> Words { get; } = [];
        public ChoiceList Lists => Chrome.Cards.Lists;

        public Rig(CardRow card)
        {
            var screen = CardsScreen.From([card], null, Now);
            Chrome.ForTerminal(); // as pilot-tui sets it: the lists are numbered and have keys
            Chrome.Cards.OnAnswer = (c, n) => Answers.Add((c, n));
            Chrome.Cards.OnAnswerWords = (c, n, w) => Words.Add((c, n, w));
            _inner.PageTree = () => Chrome.Cards.Tree(screen);
            Frame();
        }

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> Frame() => _inner.Frame();

        // As Program.cs draws the Notifications page: the bar collapsed, so the page alone draws the card.
        public void ShowNotificationsPage(CardRow card)
        {
            Chrome.Notifications.Open = false;
            Chrome.Show(PilotPage.Notifications);
            Chrome.Notifications.Sync([card], _ => null, Now);
            Chrome.ShowLists(PilotPage.Notifications, cardsOver: false);
            _inner.PageTree = () => Chrome.NotificationsPage.Tree("test", Now, 1000f);
            Frame();
        }

        // The frame after the keys are taken declares the list's keys, as the next paint does in the terminal.
        public bool TakeKeys()
        {
            var took = Lists.TakeNext();
            Frame();
            return took;
        }

        public void Key(InputKey key)
        {
            _inner.Key(key);
            Frame();
        }

        public void Type(string text)
        {
            foreach (var rune in text.EnumerateRunes())
            {
                _inner.Input.Handle(null, rune);
            }
            Frame();
        }

        // As Program.cs draws the Ideas page: its own question, with the list that has no numbers.
        public void ShowIdeasPage(CardRow card) => _inner.PageTree = () => Chrome.Ideas.Tree(new IdeasScreen([], [card], ["pilot"], "live from the node", Now));

        public string[] Numbers() => [.. Frame().Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>()
            .Select(t => t.Value.Trim().TrimStart('▸')).Where(v => v is "1" or "2" or "3" or "4" or "1A" or "1B" or "2A" or "2B")];

        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public void RowsCarryTheNumberPilotAnswerTakesTheRecommendedOneFirst()
    {
        using var rig = new Rig(Three());
        rig.Numbers().ShouldBe(["2", "1", "3", "4"]);
    }

    [Fact]
    public void AQuestionsOptionsCarryTheirTags()
    {
        using var rig = new Rig(Asking());
        rig.Numbers().ShouldBe(["1A", "1B", "1", "2A", "2B", "1"], "each question ends in the own-words row, which is the one choice that takes words: number 1");
    }

    [Fact]
    public void UpAndDownMoveEnterPicksAndEnterOnTheActionSends()
    {
        using var rig = new Rig(Three());
        rig.TakeKeys().ShouldBeTrue();
        rig.Lists.Cursor.ShouldBe(0, "the recommended row, preselected, is first");
        rig.Key(InputKey.Down);
        rig.Lists.Cursor.ShouldBe(1);
        rig.Key(InputKey.Enter);
        rig.Lists.Cursor.ShouldBe(4, "Enter picked the row and the cursor went to the action");
        rig.Answers.ShouldBeEmpty("nothing is sent by picking");
        rig.Key(InputKey.Enter);
        rig.Answers.Select(a => a.Number).ShouldBe([1], "the row picked second is choice 1, as pilot answer counts it");
    }

    [Fact]
    public void EscLetsTheKeysGoSoPageKeysWork()
    {
        using var rig = new Rig(Three());
        rig.TakeKeys();
        rig.Lists.HandleKey(InputKey.Down, _ => { }).ShouldBeTrue();
        rig.Key(InputKey.Escape);
        rig.Lists.KeysOn.ShouldBeNull();
        rig.Lists.HandleKey(InputKey.Down, _ => { }).ShouldBeFalse("with no list holding the keys, Down is the page's");
        rig.Lists.HandleKey(InputKey.Enter, _ => { }).ShouldBeFalse();
    }

    [Fact]
    public void AListThatIsNotShownHoldsNoKeys()
    {
        using var rig = new Rig(Three());
        rig.TakeKeys();
        rig.Lists.Shown = false;
        rig.Lists.HandleKey(InputKey.Down, _ => { }).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void TheListsHaveTheirKeysWhereTheyAreDrawnTheNotificationsPageWithTheBarCollapsedIncluded(bool notificationsPage, bool barOpen, bool keys)
    {
        using var rig = new Rig(Three());
        rig.Chrome.ShowLists(notificationsPage ? PilotPage.Notifications : PilotPage.Jobs, barOpen);

        rig.TakeKeys().ShouldBe(keys);
        rig.Key(InputKey.Down);
        rig.Key(InputKey.Enter);
        rig.Key(InputKey.Enter);

        rig.Answers.Select(a => a.Number).ShouldBe(keys ? [1] : []);
    }

    [Fact]
    public void TheNotificationsPageOfTheTerminalAnswersAListByKeysWithTheBarCollapsed()
    {
        using var rig = new Rig(Three());
        rig.ShowNotificationsPage(Three());

        rig.TakeKeys().ShouldBeTrue("the page draws the card's list");
        rig.Key(InputKey.Down);
        rig.Key(InputKey.Enter);
        rig.Key(InputKey.Enter);

        rig.Answers.Select(a => a.Number).ShouldBe([1]);
    }

    [Fact]
    public void PickingAnotherRowMovesNoRowAndTheActionOfAnsweredQuestionsSends()
    {
        using var rig = new Rig(Asking());
        rig.TakeKeys();
        static (string, Rect<int>)[] Rows(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> a) =>
            [.. a.Where(n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: not ("●" or "○") } }).Select(n => (((Layout.Content.Text)((Layout.Node.Leaf)n.Node).Content).Value.Replace('▸', ' '), n.Bounds))];
        var before = rig.Frame();
        string.Concat(Rows(before).Select(r => r.Item1)).ShouldContain(ChoiceList.SendAnswersLabel, Case.Sensitive, "both questions have a pick, so there is nothing left to answer");

        rig.Key(InputKey.Down);
        rig.Key(InputKey.Enter);

        Rows(rig.Frame()).ShouldBe(Rows(before));
    }

    // Labels alone, so each option is one line and its row is one cell tall.
    private static CardRow OneLiners(string id, string kind) => Three() with
    {
        Id = id, Kind = kind, Choices = [Choice("Keep the merge", "", recommended: true), Choice("Keep mine", ""), Choice("Keep theirs", "")],
    };

    private static int[] RowHeights(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> arranged) =>
        [.. arranged.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: var action } && action.Contains(":pick:", StringComparison.Ordinal)).Select(a => a.Bounds.Height)];

    /// <summary>An edge takes whole cells, so a row that had one stood three cells tall with two of them empty (the sweep's EmptyRows), in every list of the terminal.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AOneLineOptionIsOneCellTallPickedOrNot(bool ideasPage)
    {
        var card = OneLiners("c1", ideasPage ? CardKinds.IdeaConflict : "worker-idle");
        using var rig = new Rig(card);
        if (ideasPage)
        {
            rig.ShowIdeasPage(card);
        }
        RowHeights(rig.Frame()).ShouldBe([1, 1, 1]);
    }

    [Fact]
    public void TakingTheKeysMovesNoText()
    {
        using var rig = new Rig(Three());
        static (string, Rect<int>)[] Texts(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> a) =>
            [.. a.Where(n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(n => (((Layout.Content.Text)((Layout.Node.Leaf)n.Node).Content).Value.Replace('▸', ' '), n.Bounds))];
        var before = Texts(rig.Frame());

        rig.TakeKeys();

        Texts(rig.Frame()).ShouldBe(before);
    }

    [Theory]
    [InlineData(80)]
    [InlineData(160)]
    public void ACaptureOfTheListInTheTerminalWithItsKeysDrawsNothingOverText(int columns)
    {
        const int rows = 44;
        using var rig = new Rig(Asking());
        rig.TakeKeys();
        rig.Key(InputKey.Down);
        // The bar's own width beside a page at 160, the whole screen at 80, as pilot-tui gives it.
        var tree = rig.Chrome.Cards.Tree(CardsScreen.From([Three(), Asking()], null, Now));
        var arranged = TerminalFrame.Clip(Layout.Engine.Arrange(tree, new Rect<int>(0, 0, columns, rows), CellMeasureContext.PixelAuthored));

        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } folder)
        {
            var buffer = new CellBuffer { ColorMode = ColorMode.TrueColor };
            TerminalWireframeSweepTests.Record(arranged, columns, rows, buffer);
            var lines = Enumerable.Range(0, rows).Select(y => string.Concat(Enumerable.Range(0, columns).Select(x => buffer.BackAt(x, y).Glyph))).ToArray();
            File.WriteAllBytes(Path.Combine(folder, $"pil953-after-tui-{columns}.png"), DesignsWaitingIdeasTests.Png(lines));
        }
    }

    [Fact]
    public void OwnWordsAreTypedAndSent()
    {
        using var rig = new Rig(Three());
        rig.TakeKeys();
        // Down to the own-words row (the fourth), Enter opens its box with the keyboard in it.
        rig.Key(InputKey.Down);
        rig.Key(InputKey.Down);
        rig.Key(InputKey.Down);
        rig.Key(InputKey.Enter);
        rig.Chrome.Cards.Ui.Focus.Current.ShouldNotBeNull();
        rig.Type("go on");
        rig.Key(InputKey.Escape);
        rig.Chrome.Cards.Ui.Focus.Current.ShouldBeNull();
        rig.Lists.KeysOn.ShouldNotBeNull("Esc in the box gave the box up; the list still has the keys until Esc again");
        rig.Key(InputKey.Enter);
        rig.Key(InputKey.Enter);
        rig.Words.ShouldBe([(Three(), 4, "go on")], comparer: new CardWordsComparer());
    }

    private sealed class CardWordsComparer : IEqualityComparer<(CardRow Card, int Number, string Words)>
    {
        public bool Equals((CardRow Card, int Number, string Words) x, (CardRow Card, int Number, string Words) y) => x.Card.Id == y.Card.Id && x.Number == y.Number && x.Words == y.Words;
        public int GetHashCode((CardRow Card, int Number, string Words) obj) => obj.Number;
    }

    [Fact]
    public void EnterWalksOnThroughEveryQuestionBeforeTheAction()
    {
        using var rig = new Rig(Asking());
        rig.TakeKeys();
        rig.Key(InputKey.Enter);
        rig.Lists.Cursor.ShouldBe(3, "the first row of the second question");
        rig.Key(InputKey.Down);
        rig.Key(InputKey.Enter);
        rig.Lists.Cursor.ShouldBe(6, "the action, after both questions' rows and their own-words rows");
        rig.Key(InputKey.Enter);
        rig.Words.Count.ShouldBe(1);
        rig.Words[0].Words.ShouldBe("Restart or remind? => remind it\nDone at check? => wait");
    }
}
