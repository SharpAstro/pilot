using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1845 on fakes: a card id in the buddy chat gets a hit, a tooltip read from the feed mirror, the accent and an underline while hovered, and the hand
/// (an id the mirror lacks keeps the arrow); the cut asked line shows its whole text under the arrow. Drawn on the CPU with a fake window, a fake node and
/// a fake clock: no process starts.
/// </summary>
public sealed class BuddyChatCardIdTests
{
    private const string OpenId = "PDF637c5", ClosedId = "PDF637c6", UnknownId = "PDF628c20";

    private const string LongTitle = "PDF637's pull request waits on a review that nobody has started and the title runs on and on with Pilot.Gui.Tests.BuddyCatCaptureTests.SomeVeryLongNameWithNoSpaces to its very end";

    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private static readonly string OutFolder = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-buddy-captures");

    private static string Font => SessionsCapture.FontPath;

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FakeWindow : IBuddyWindow
    {
        public void MoveBy(int dx, int dy)
        {
        }

        public void Dropped()
        {
        }
    }

    internal sealed class FakeGui : IGuiHandOff
    {
        public List<string> Links { get; } = [];

        public bool Open(string link)
        {
            Links.Add(link);
            return true;
        }
    }

    internal sealed class PageNode(ChatPage page, string? refusal = null) : IBuddyNode
    {
        public List<(string CardId, string Choice)> Answers { get; } = [];

        public Task<string?> AnswerCardAsync(string cardId, string choice, CancellationToken cancellationToken)
        {
            lock (Answers)
            {
                Answers.Add((cardId, choice));
            }
            return Task.FromResult(refusal);
        }

        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(page);
    }

    private static CardRow[] Cards(string openTitle = "PDF637's PR #12 is ready to merge", string? summary = null, int choices = 0) =>
    [
        new CardRow
        {
            Id = OpenId, Bin = CardBin.ForYou, Kind = "pr-ready", Subject = "flight/PDF637/parser", Title = openTitle, Summary = summary, At = Now, State = CardState.Open,
            Choices = [.. new[] { "Merge it", "Hold it", "Ask the reviewer to look again" }.Take(choices).Select(l => new CardChoice { Label = l, Verb = "answer", Target = "card/" + OpenId })],
        },
        new CardRow { Id = ClosedId, Bin = CardBin.Handled, Kind = "leg-failed", Subject = "flight/PDF637/lexer", Title = "PDF637 leg lexer failed", At = Now, State = CardState.Closed, Outcome = "retried" },
    ];

    private static BuddyFeed FeedOf(string stream, CardRow[] cards, bool otherNode = false)
    {
        var feed = new BuddyFeed(new BuddyModel(new Clock()), new Clock(), () => new BuddySettings()) { NodeName = "SE1", OtherNode = otherNode };
        feed.Apply(new SnapshotEvent { Seq = 0, At = Now, Stream = stream, Notes = [], Flights = [], Sessions = [], Cards = cards });
        return feed;
    }

    internal static ChatPage PageOf(string question, string answer) => new()
    {
        Total = 1,
        Entries =
        [
            new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = question },
            new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = answer },
        ],
    };

    private static string Answer => $"{OpenId} waits on you, `{ClosedId}` is done and {UnknownId} is gone.";

    // One id to a paragraph, so the rows after the revealed id are a row of their own to watch move.
    private static string Paragraphs => $"{OpenId} waits on you.\n\n`{ClosedId}` is done.\n\n{UnknownId} is gone.\n\nThat is all.";

    private sealed class Rig
    {
        public Rig(string question = "What is going on?", CardRow[]? cards = null, string? answer = null, string? refusal = null, bool otherNode = false)
        {
            Clock = new Clock();
            Feed = FeedOf("s", cards ?? Cards(), otherNode);
            Model = new BuddyModel(Clock);
            Node = new PageNode(PageOf(question, answer ?? Answer), refusal);
            Gui = new FakeGui();
            Chat = new BuddyChat(Node, Gui, () => null);
            Chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            Desk = new BuddyDesk(Model, Feed, Chat, Gui, new FakeWindow(), () => new BuddySettings(), _ => { }, Clock, TimeZoneInfo.Utc, new object(), () => _woken.Release());
            Draw();
        }

        private readonly SemaphoreSlim _woken = new(0);

        public Clock Clock { get; }

        public PageNode Node { get; }

        public FakeGui Gui { get; }

        public BuddyModel Model { get; }

        public BuddyFeed Feed { get; }

        public BuddyChat Chat { get; }

        public BuddyDesk Desk { get; }

        public SceneLayout Draw()
        {
            using var renderer = new RgbaImageRenderer(480, 900);
            var layout = BuddyScene.Draw(renderer, Font, BuddyPalette.For(false), BuddyScene.ViewOf(Model), 1f, false, 0, Desk.CardFactory<RgbaImage>());
            Desk.Geometry = new BuddyGeometry(layout);
            return layout;
        }

        public ChatCard Card => Desk.Geometry.ShouldNotBeNull().Layout.Card.ShouldBeOfType<ChatCard>();

        public void OpenChat()
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            Desk.ButtonDown(1, layout.CatX + 100, layout.CatY + 80);
            Desk.ButtonUp(1, layout.CatX + 100, layout.CatY + 80);
            _woken.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the chat card's opening refresh ended");
            Draw();
        }

        // A click on a hit: press and release on it. A reveal toggle repaints at once; a choice or the GUI link runs on the pool and wakes the host when it ends.
        public void Click(CardHit hit, bool async = false)
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            var x = layout.CardX + hit.X + 2;
            var y = layout.CardY + hit.Y + 4;
            Desk.ButtonDown(1, x, y);
            Desk.ButtonUp(1, x, y);
            if (async)
            {
                _woken.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the pressed action ended");
            }
            Draw();
        }

        public void WaitWoken() => _woken.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the action ended");

        public CardHit Hit(string id) => Card.Hits.Single(h => h.Id == id);

        public void Over(CardHit hit, float dx = 2)
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            Desk.PointerMoved(layout.CardX + hit.X + dx, layout.CardY + hit.Y + 4);
            Draw();
        }

        // The lines of the tip drawn over the card: the text items after its box.
        public List<string> TipLines()
        {
            var items = Card.Items;
            var box = items.FindIndex(i => i.Kind == CardItemKind.TipBox);
            return box < 0 ? [] : items.Skip(box + 1).Where(i => i.Kind == CardItemKind.Text).Select(i => i.Text).ToList();
        }
    }

    [Fact]
    public void EachIdGetsAHitAndHoveredShowsItsTipFromTheMirror()
    {
        var rig = new Rig();
        rig.OpenChat();
        foreach (var id in new[] { OpenId, ClosedId, UnknownId })
        {
            rig.Card.Hits.ShouldContain(h => h.Id == "card:" + id);
        }

        rig.Over(rig.Hit("card:" + OpenId));
        rig.TipLines().ShouldBe([OpenId, "for you, pr-ready, open", "PDF637's PR #12 is ready to merge", "flight PDF637 leg parser"]);

        rig.Over(rig.Hit("card:" + ClosedId));
        rig.TipLines().ShouldBe([ClosedId, "handled, leg-failed, closed: retried", "PDF637 leg lexer failed", "flight PDF637 leg lexer"]);

        rig.Over(rig.Hit("card:" + UnknownId));
        rig.TipLines().ShouldBe(["card PDF628c20: not on this node any more"]);
        BuddyFeed.CardTip(rig.Feed.Mirror.Cards, UnknownId).ShouldBe("card PDF628c20: not on this node any more");
    }

    [Fact]
    public void TheHoveredIdDrawsInTheAccentWithAnUnderlineUnderTheHandAndAnUnknownIdKeepsTheArrow()
    {
        var rig = new Rig();
        rig.OpenChat();
        rig.Card.Items.ShouldNotContain(i => i.Kind == CardItemKind.Underline);

        var open = rig.Hit("card:" + OpenId);
        rig.Over(open);
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Hand);
        var card = rig.Card;
        card.Items.Single(i => i.Kind == CardItemKind.Underline).ShouldSatisfyAllConditions(
            u => u.X.ShouldBe(open.X),
            u => u.Width.ShouldBe(open.Width),
            u => u.Y.ShouldBeGreaterThan(open.Y));
        card.Items.ShouldContain(i => i.Kind == CardItemKind.Text && i.Text == OpenId && i.Tone == CardTone.Accent);

        rig.Over(rig.Hit("card:" + UnknownId));
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Arrow, "a press on an id the mirror lacks does nothing");
    }

    [Fact]
    public void TheCutAskedLineShowsItsWholeTextUnderTheArrow()
    {
        var question = string.Join(' ', Enumerable.Repeat("Tell me what is going on with every single flight and card on all of the nodes", 3));
        var rig = new Rig(question);
        rig.OpenChat();
        var asked = rig.Hit(ChatCard.AskedId);
        rig.Over(asked);
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Arrow);
        string.Join(' ', rig.TipLines()).ShouldBe(question);
    }

    [Fact]
    public void AHoverChangeBumpsTheVersionAndTheContentKeyAndAStillPointerDoesNot()
    {
        var rig = new Rig();
        rig.OpenChat();
        var idle = rig.Desk.ContentKey();
        var before = rig.Desk.Version;

        rig.Over(rig.Hit("card:" + OpenId));
        var hovered = rig.Desk.ContentKey();
        rig.Desk.Version.ShouldBeGreaterThan(before);
        hovered.ShouldNotBe(idle);

        var version = rig.Desk.Version;
        rig.Over(rig.Hit("card:" + OpenId), 3);
        rig.Desk.Version.ShouldBe(version, "the pointer moved within the same id");
        rig.Desk.ContentKey().ShouldBe(hovered);

        // The card changes in the mirror while hovered: the tip differs, so the key does.
        rig.Feed.Apply(new SnapshotEvent { Seq = 0, At = Now, Stream = "s2", Notes = [], Flights = [], Sessions = [], Cards = Cards("PDF637's PR #12 changed its title") });
        rig.Desk.ContentKey().ShouldNotBe(hovered);

        rig.Desk.PointerLeft();
        rig.Desk.ContentKey().ShouldBe(idle, "unhovered again");
    }

    private const string Summary = "The PR is green";

    private static CardRow[] WithChoices() => Cards(summary: Summary, choices: 2);

    private static bool Inside((float X, float Y, float W, float H) area, CardHit h) =>
        h.X >= area.X - 0.5f && h.Y >= area.Y - 0.5f && h.X + h.Width <= area.X + area.W + 0.5f && h.Y + h.Height <= area.Y + area.H + 0.5f;

    [Fact]
    public void AClickOnAnOpenIdRevealsItsSummaryChoicesAndLinkUnderItsRowAndMovesTheLaterRowsDown()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs);
        rig.OpenChat();
        var rowsBefore = rig.Card.AnswerRows;
        var closedBefore = rig.Hit("card:" + ClosedId).Y;
        var id = rig.Hit("card:" + OpenId);
        rig.Card.RevealedId.ShouldBeNull();

        rig.Click(id);

        var card = rig.Card;
        card.RevealedId.ShouldBe(OpenId);
        card.Lines.ShouldContain(l => l.Text.Contains(Summary));
        var choices = card.Hits.Where(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal)).ToList();
        choices.Select(h => h.Id).ShouldBe([$"cardchoice:{OpenId}:1", $"cardchoice:{OpenId}:2"]);
        var link = card.Hits.Single(h => h.Id == "cardgui:" + OpenId);
        var idNow = card.Hits.Single(h => h.Id == "card:" + OpenId);
        choices.Concat([link]).ShouldAllBe(h => h.Y >= idNow.Y + idNow.Height, "the reveal sits under the id's row");
        var revealBottom = choices.Concat([link]).Max(h => h.Y + h.Height);
        card.Hits.Single(h => h.Id == "card:" + ClosedId).Y.ShouldBeGreaterThanOrEqualTo(revealBottom, "the later rows are below the reveal");
        card.Hits.Single(h => h.Id == "card:" + ClosedId).Y.ShouldBeGreaterThan(closedBefore);
        card.AnswerRows.ShouldBe(rowsBefore + card.RevealRows);
        card.RevealRows.ShouldBeGreaterThan(0);
        card.RevealFirstRow.ShouldBeGreaterThanOrEqualTo(card.TopRow, "the reveal is scrolled into view");
        var area = card.AnswerArea.ShouldNotBeNull();
        choices.Concat([link]).ShouldAllBe(h => Inside(area, h), "the reveal sits inside the answer scroll area");
        (card.Height).ShouldBeLessThanOrEqualTo(rig.Desk.Geometry.ShouldNotBeNull().Layout.CatY - rig.Desk.Geometry.Layout.CardY + 0.5f);
    }

    [Fact]
    public void ARevealedListCardOffersOneWayToOpenItAndNoChoice()
    {
        // Three choices are a list card (ChoiceListRule): the bubble shows none of them, one button opens the card (#953).
        var rig = new Rig(cards: Cards(summary: Summary, choices: 3), answer: Paragraphs);
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + OpenId));
        var card = rig.Card;
        card.Hits.ShouldNotContain(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal));
        card.Lines.ShouldContain(l => l.Text == ChoiceListRule.ChooseLabel);
        card.Hits.Count(h => h.Id == "cardgui:" + OpenId).ShouldBe(1);

        using var renderer = new RgbaImageRenderer(480, 900);
        BuddyScene.Draw(renderer, Font, BuddyPalette.For(false), BuddyScene.ViewOf(rig.Model), 1f, false, 0, rig.Desk.CardFactory<RgbaImage>());
        Directory.CreateDirectory(OutFolder);
        File.WriteAllBytes(Path.Combine(OutFolder, "pil953-after-cat-bubble.png"), PngWriter.Encode(renderer.Surface.Pixels, 480, 900));
    }

    /// <summary>The card of a pairing only leads to it: its title, which names the machine, its summary whole, and one button.</summary>
    [Fact]
    public void ARevealedPairingOffersOneWayToOpenItAndNoChoice()
    {
        var pairing = PairingCards.Asked(OpenId, PairingCards.TakesPlace("DE1"));
        var rig = new Rig(cards: [pairing], answer: Paragraphs);
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + OpenId));
        var card = rig.Card;

        card.Hits.ShouldNotContain(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal));
        card.Lines.Count(l => l.Text.StartsWith("Open", StringComparison.Ordinal)).ShouldBe(1);
        var words = string.Join(' ', card.Lines.Select(l => l.Text.Trim()));
        words.ShouldContain($"{pairing.Title}. {pairing.Summary} {ChoiceListRule.OpenLabel}");
        words.ShouldNotContain("one fleet");
        rig.Click(rig.Hit("cardgui:" + OpenId), async: true);

        rig.Gui.Links.ShouldBe(["pilot://card/" + OpenId]);
        lock (rig.Node.Answers)
        {
            rig.Node.Answers.ShouldBeEmpty();
        }
    }

    // The hits of one id in layout order (the asked line first), so a test names a copy.
    private static List<CardHit> Copies(ChatCard card, string id) => card.Hits.Where(h => h.Id == "card:" + id).OrderBy(h => h.Nth).ToList();

    // The hovered copy is the one underlined, drawn in the accent, and the tip box stays clear of its row.
    private static void ShouldHoverCopy(ChatCard card, CardHit copy)
    {
        var underline = card.Items.Single(i => i.Kind == CardItemKind.Underline);
        underline.Y.ShouldBeGreaterThan(copy.Y);
        underline.Y.ShouldBeLessThanOrEqualTo(copy.Y + copy.Height);
        underline.X.ShouldBe(copy.X);
        var tip = card.Items.Single(i => i.Kind == CardItemKind.TipBox);
        (tip.Y >= copy.Y + copy.Height - 0.5f || tip.Y + tip.Height <= copy.Y + 0.5f).ShouldBeTrue("the tip does not cover the hovered row");
    }

    [Fact]
    public void AnIdInTheAskedLineAndTheAnswerHoversTheCopyUnderThePointer()
    {
        var rig = new Rig($"what is {OpenId}?", answer: $"{OpenId} waits on you.");
        rig.OpenChat();
        var copies = Copies(rig.Card, OpenId);
        copies.Count.ShouldBe(2);
        copies.Select(h => h.Nth).ShouldBe([0, 1]);
        copies[1].Y.ShouldBeGreaterThan(copies[0].Y);

        rig.Over(copies[1]);
        ShouldHoverCopy(rig.Card, Copies(rig.Card, OpenId)[1]);
        rig.Over(copies[0]);
        ShouldHoverCopy(rig.Card, Copies(rig.Card, OpenId)[0]);
    }

    [Fact]
    public void AnIdTwiceInTheAnswerHoversTheSecondCopyWhereItIs()
    {
        var rig = new Rig(answer: $"{OpenId} waits.\n\nSecond paragraph.\n\nYes, {OpenId} again.");
        rig.OpenChat();
        var copies = Copies(rig.Card, OpenId);
        copies.Count.ShouldBe(2);
        rig.Over(copies[1]);
        ShouldHoverCopy(rig.Card, Copies(rig.Card, OpenId)[1]);
    }

    [Fact]
    public void AClickOnTheSecondCopyOfAnIdRevealsUnderThatRowAndAClickOnTheFirstMovesIt()
    {
        var rig = new Rig(cards: WithChoices(), answer: $"{OpenId} waits.\n\nSecond paragraph.\n\nYes, {OpenId} again.\n\nLast.");
        rig.OpenChat();
        var copies = Copies(rig.Card, OpenId);
        copies.Count.ShouldBe(2);
        rig.Click(copies[1]);
        var card = rig.Card;
        // The window scrolls to the reveal, so the first copy may be out of view: the copy is found by its number.
        var second = card.Hits.Single(h => h.Id == "card:" + OpenId && h.Nth == 1);
        var buttons = card.Hits.Where(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal)).ToList();
        buttons.ShouldNotBeEmpty();
        buttons.ShouldAllBe(h => h.Y >= second.Y + second.Height, "the reveal sits under the clicked copy");
        card.Hits.Single(h => h.Id == "cardgui:" + OpenId).Y.ShouldBeGreaterThan(second.Y);
        card.Hits.Where(h => h.Id == "card:" + OpenId && h.Nth == 0).ShouldAllBe(h => h.Y < second.Y);

        // A click on the first copy (scrolled back to it) moves the reveal under it.
        rig.Desk.Wheel(20, rig.Desk.Geometry.ShouldNotBeNull().Layout.CardX + 20, rig.Desk.Geometry.Layout.CardY + card.AnswerArea.ShouldNotBeNull().Y + 5);
        rig.Draw();
        var first = rig.Card.Hits.SingleOrDefault(h => h.Id == "card:" + OpenId && h.Nth == 0);
        first.ShouldNotBeNull();
        rig.Click(first);
        var moved = rig.Card;
        moved.RevealedId.ShouldBe(OpenId);
        var firstNow = moved.Hits.Single(h => h.Id == "card:" + OpenId && h.Nth == 0);
        moved.Hits.First(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal)).Y.ShouldBeGreaterThan(firstNow.Y);
        moved.Hits.Where(h => h.Id == "card:" + OpenId && h.Nth == 1).ShouldAllBe(h => h.Y > firstNow.Y);
    }

    [Fact]
    public void ASecondClickFoldsItAndAClickOnAnotherIdMovesIt()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs);
        rig.OpenChat();
        var height = rig.Card.Height;
        rig.Click(rig.Hit("card:" + OpenId));
        rig.Card.RevealedId.ShouldBe(OpenId);
        rig.Click(rig.Hit("card:" + ClosedId));
        rig.Card.RevealedId.ShouldBe(ClosedId);
        rig.Card.Hits.ShouldNotContain(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal));
        rig.Click(rig.Hit("card:" + ClosedId));
        rig.Card.RevealedId.ShouldBeNull();
        rig.Card.RevealFirstRow.ShouldBe(-1);
        rig.Card.Height.ShouldBe(height);
    }

    [Fact]
    public void AClickOnAnUnknownIdRevealsNothing()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs);
        rig.OpenChat();
        var version = rig.Desk.Version;
        rig.Click(rig.Hit("card:" + UnknownId));
        rig.Card.RevealedId.ShouldBeNull();
        rig.Card.RevealRows.ShouldBe(0);
        rig.Desk.Version.ShouldBe(version);
    }

    [Fact]
    public void AClosedCardRevealsItsSummaryAndItsOutcomeWithNoButtons()
    {
        var rig = new Rig(answer: Paragraphs);
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + ClosedId));
        var card = rig.Card;
        card.RevealedId.ShouldBe(ClosedId);
        card.Lines.ShouldContain(l => l.Text.Contains("PDF637 leg lexer failed"));
        card.Lines.ShouldContain(l => l.Text == "closed: retried");
        card.Hits.ShouldNotContain(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal));
        card.Hits.ShouldContain(h => h.Id == "cardgui:" + ClosedId);
    }

    [Fact]
    public void APressOnAChoiceSendsThatAnswerOnThatCardThroughTheNode()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs);
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + OpenId));
        rig.Click(rig.Hit($"cardchoice:{OpenId}:2"), async: true);
        lock (rig.Node.Answers)
        {
            rig.Node.Answers.ShouldBe([(OpenId, "2")]);
        }
        rig.Chat.Refused.ShouldBeNull();
    }

    [Fact]
    public void ARefusedChoiceShowsAsTheChatRefusal()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs, refusal: "the card was handled already");
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + OpenId));
        rig.Click(rig.Hit($"cardchoice:{OpenId}:1"), async: true);
        rig.Chat.Refused.ShouldBe("the card was handled already");
    }

    [Fact]
    public async Task ANodeLinkThatCannotAnswerRefusesByDefault()
    {
        IBuddyNode node = new DefaultNode();
        (await node.AnswerCardAsync(OpenId, "1", CancellationToken.None)).ShouldNotBeNullOrEmpty();
    }

    private sealed class DefaultNode : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(null);
    }

    [Theory]
    [InlineData(false, "pilot://card/" + OpenId)]
    [InlineData(true, "pilot://card/" + OpenId + "?node=SE1")]
    public void TheLinkHandsTheCardLinkToTheGui(bool otherNode, string expected)
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs, otherNode: otherNode);
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + OpenId));
        rig.Click(rig.Hit("cardgui:" + OpenId), async: true);
        rig.Gui.Links.ShouldBe([expected]);
    }

    [Fact]
    public void ClosingTheChatOrSendingAQuestionFoldsTheReveal()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs);
        rig.OpenChat();
        rig.Click(rig.Hit("card:" + OpenId));
        rig.Card.RevealedId.ShouldBe(OpenId);

        rig.Desk.Escape();
        rig.OpenChat();
        rig.Card.RevealedId.ShouldBeNull("closing the chat folds it");

        rig.Click(rig.Hit("card:" + OpenId));
        rig.Card.RevealedId.ShouldBe(OpenId);
        rig.Click(rig.Hit("input"));
        rig.Desk.EnterPressed();
        rig.WaitWoken();
        rig.Draw();
        rig.Card.RevealedId.ShouldBeNull("sending a question folds it");
    }

    [Fact]
    public void ARevealChangeBumpsTheContentKey()
    {
        var rig = new Rig(cards: WithChoices(), answer: Paragraphs);
        rig.OpenChat();
        var idle = rig.Desk.ContentKey();
        rig.Click(rig.Hit("card:" + OpenId));
        var open = rig.Desk.ContentKey();
        open.ShouldNotBe(idle);
        rig.Click(rig.Hit("card:" + OpenId));
        // The scroll position the reveal took stays, so the key is not the idle one, but the reveal's own part is gone.
        var folded = rig.Desk.ContentKey();
        folded.ShouldNotBe(open);
        folded.ShouldNotContain("Merge it");
        open.ShouldContain("Merge it");
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public async Task TheRevealedCardWithALongTitleAndTwoChoicesFitsTheCardAndTheWindow(bool dark, int screen, int cat10)
    {
        var cards = Cards(LongTitle, LongTitle, 2);
        var feed = FeedOf("s", cards);
        var chat = new BuddyChat(new PageNode(PageOf("What is going on?", Paragraphs)), new FakeGui(), () => null);
        await chat.RefreshAsync(CancellationToken.None);
        var palette = BuddyPalette.For(dark);
        ChatCard Build(Pen<RgbaImage> pen) => ChatCard.Build(pen, chat, null, null, feed.CardTip, cards[0], true);

        var size = cat10 == 15 ? 1.5f : 1f;
        var (width, height) = screen > 0 ? (screen, 900) : MeasuredWindow(size);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var model = new BuddyModel(TimeProvider.System);
        var layout = BuddyScene.Draw(renderer, Font, palette, BuddyScene.ViewOf(model), 1f, screen == 0, 0, pen => Build(pen), size);
        var name = screen > 0 ? $"chat-cardreveal-{(dark ? "dark" : "light")}-{screen}" : $"chat-cardreveal-{(dark ? "dark" : "light")}-cat{size:0.0}";
        Directory.CreateDirectory(OutFolder);
        File.WriteAllBytes(Path.Combine(OutFolder, name + ".png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        global::System.Console.WriteLine($"buddy capture: {Path.Combine(OutFolder, name + ".png")}");

        var card = layout.Card.ShouldBeOfType<ChatCard>();
        card.RevealedId.ShouldBe(OpenId);
        layout.CardX.ShouldBeGreaterThanOrEqualTo(0);
        layout.CardY.ShouldBeGreaterThanOrEqualTo(0);
        (layout.CardX + card.Width).ShouldBeLessThanOrEqualTo(width);
        (layout.CardY + card.Height).ShouldBeLessThanOrEqualTo(layout.CatY);

        Overlaps(card.Lines).ShouldBeEmpty();
        card.Lines.ShouldAllBe(l => l.X >= 0 && l.X + l.Width <= card.Width + 0.5f && l.Y >= 0 && l.Y + l.Height <= card.Height + 0.5f);

        var buttons = card.Hits.Where(h => h.Id.StartsWith("cardchoice:", StringComparison.Ordinal)).ToList();
        buttons.Count.ShouldBe(2);
        buttons.Select(b => b.Height).Distinct().Count().ShouldBe(1, "the buttons share one height");
        buttons.Select(b => MathF.Round(b.Y + b.Height / 2, 1)).Distinct().Count().ShouldBeLessThanOrEqualTo(buttons.Select(b => MathF.Round(b.Y, 1)).Distinct().Count());
        var area = card.AnswerArea.ShouldNotBeNull();
        buttons.ShouldAllBe(b => Inside(area, b));
        Inside(area, card.Hits.Single(h => h.Id == "cardgui:" + OpenId)).ShouldBeTrue();

        // A summary cut for room says so: its whole text is the tip of a hit on it.
        if (card.Lines.Any(l => l.Text.Contains(TextWrap.Ellipsis)))
        {
            card.Hits.ShouldContain(h => h.Id == ChatCard.RevealSummaryId);
            card.Tooltips[ChatCard.RevealSummaryId].ShouldContain(LongTitle.Split(' ')[0]);
        }
    }

    private static (int Width, int Height) MeasuredWindow(float size)
    {
        var (w, h) = BuddyWindowSize.Measure(Font, size);
        return ((int)MathF.Ceiling(w), (int)MathF.Ceiling(h));
    }

    public static TheoryData<bool, int, int> Screens()
    {
        var data = new TheoryData<bool, int, int>();
        foreach (var dark in new[] { false, true })
        {
            foreach (var width in new[] { 480, 1280 })
            {
                data.Add(dark, width, 0);
            }
            foreach (var cat in new[] { 1, 15 })
            {
                data.Add(dark, 0, cat);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Screens))]
    public async Task TheTipOfAKnownIdWithALongTitleIsWholeAndInsideTheCardAndTheWindow(bool dark, int screen, int cat10)
    {
        var feed = FeedOf("s", Cards(LongTitle));
        var chat = new BuddyChat(new PageNode(PageOf("What is going on?", Answer)), new FakeGui(), () => null);
        await chat.RefreshAsync(CancellationToken.None);
        var palette = BuddyPalette.For(dark);
        var hovered = "card:" + OpenId;
        ChatCard Build(Pen<RgbaImage> pen) => ChatCard.Build(pen, chat, null, hovered, feed.CardTip);

        var size = cat10 == 15 ? 1.5f : 1f;
        var (width, height) = screen > 0 ? (screen, 900) : MeasuredWindow(size);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var model = new BuddyModel(TimeProvider.System);
        var layout = BuddyScene.Draw(renderer, Font, palette, BuddyScene.ViewOf(model), 1f, screen == 0, 0, pen => Build(pen), size);
        var name = screen > 0 ? $"chat-cardid-{(dark ? "dark" : "light")}-{screen}" : $"chat-cardid-{(dark ? "dark" : "light")}-cat{size:0.0}";
        Directory.CreateDirectory(OutFolder);
        File.WriteAllBytes(Path.Combine(OutFolder, name + ".png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
        global::System.Console.WriteLine($"buddy capture: {Path.Combine(OutFolder, name + ".png")}");

        var card = layout.Card.ShouldBeOfType<ChatCard>();
        layout.CardX.ShouldBeGreaterThanOrEqualTo(0);
        layout.CardY.ShouldBeGreaterThanOrEqualTo(0);
        (layout.CardX + card.Width).ShouldBeLessThanOrEqualTo(width);
        (layout.CardY + card.Height).ShouldBeLessThanOrEqualTo(layout.CatY);

        // The card's own text keeps clear of itself; the tip is a layer over it, inside the card, with each of its lines inside its box.
        Overlaps(card.Lines).ShouldBeEmpty();
        var box = card.Items.Single(i => i.Kind == CardItemKind.TipBox);
        box.X.ShouldBeGreaterThanOrEqualTo(0);
        box.Y.ShouldBeGreaterThanOrEqualTo(0);
        (box.X + box.Width).ShouldBeLessThanOrEqualTo(card.Width);
        (box.Y + box.Height).ShouldBeLessThanOrEqualTo(card.Height);
        var hit = card.Hits.Single(h => h.Id == hovered);
        (box.Y + box.Height <= hit.Y || box.Y >= hit.Y + hit.Height).ShouldBeTrue("the tip does not cover the hovered id");
        var tip = card.Items.Skip(card.Items.IndexOf(box) + 1).Where(i => i.Kind == CardItemKind.Text).ToList();
        tip.ShouldAllBe(t => t.Y >= box.Y && t.Y + t.Height <= box.Y + box.Height && t.X >= box.X && t.X + t.Width <= box.X + box.Width);
        if (tip.Any(t => t.Text.Contains(TextWrap.Ellipsis)))
        {
            // A short card cannot hold a tip this long on either side of the id: it takes the roomier side, ends in an ellipsis and keeps off the id.
            var room = Math.Max(hit.Y - 2 - 2, card.Height - 4 - (hit.Y + hit.Height + 2));
            box.Height.ShouldBeLessThanOrEqualTo(room);
        }
        else
        {
            string.Concat(tip.Select(t => t.Text)).Replace(" ", "").ShouldContain(LongTitle.Replace(" ", ""));
        }

        // The height does not move for a hover: the same card unhovered is as tall.
        using var measure = new RgbaImageRenderer(100, 100);
        ChatCard.Build(new Pen<RgbaImage>(measure, Font, 0, 0, 1f), chat).Height.ShouldBe(card.Height);

        var underline = card.Items.Single(i => i.Kind == CardItemKind.Underline);
        underline.Width.ShouldBe(hit.Width);
        BuddyContrast.Ratio(palette.Accent, palette.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Edge, "the underline on the panel");
    }

    private static List<string> Overlaps(IReadOnlyList<CardLine> lines)
    {
        var faults = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            for (var j = i + 1; j < lines.Count; j++)
            {
                var a = lines[i];
                var b = lines[j];
                var w = MathF.Min(a.X + a.Width, b.X + b.Width) - MathF.Max(a.X, b.X);
                var h = MathF.Min(a.Y + a.Height, b.Y + b.Height) - MathF.Max(a.Y, b.Y);
                if (w > 0.5f && h > 0.5f)
                {
                    faults.Add($"'{a.Text}' over '{b.Text}'");
                }
            }
        }
        return faults;
    }
}
