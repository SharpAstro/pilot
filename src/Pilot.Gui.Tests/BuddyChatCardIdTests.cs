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

    private sealed class FakeGui : IGuiHandOff
    {
        public bool Open(string link) => true;
    }

    private sealed class PageNode(ChatPage page) : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(page);
    }

    private static CardRow[] Cards(string openTitle = "PDF637's PR #12 is ready to merge") =>
    [
        new CardRow { Id = OpenId, Bin = CardBin.ForYou, Kind = "pr-ready", Subject = "flight/PDF637/parser", Title = openTitle, At = Now, State = CardState.Open },
        new CardRow { Id = ClosedId, Bin = CardBin.Handled, Kind = "leg-failed", Subject = "flight/PDF637/lexer", Title = "PDF637 leg lexer failed", At = Now, State = CardState.Closed, Outcome = "retried" },
    ];

    private static BuddyFeed FeedOf(string stream, CardRow[] cards)
    {
        var feed = new BuddyFeed(new BuddyModel(new Clock()), new Clock(), () => new BuddySettings()) { NodeName = "SE1" };
        feed.Apply(new SnapshotEvent { Seq = 0, At = Now, Stream = stream, Notes = [], Flights = [], Sessions = [], Cards = cards });
        return feed;
    }

    private static ChatPage PageOf(string question, string answer) => new()
    {
        Total = 1,
        Entries =
        [
            new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = question },
            new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = answer },
        ],
    };

    private static string Answer => $"{OpenId} waits on you, `{ClosedId}` is done and {UnknownId} is gone.";

    private sealed class Rig
    {
        public Rig(string question = "What is going on?", CardRow[]? cards = null)
        {
            Clock = new Clock();
            Feed = FeedOf("s", cards ?? Cards());
            Model = new BuddyModel(Clock);
            Chat = new BuddyChat(new PageNode(PageOf(question, Answer)), new FakeGui(), () => null);
            Chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            Desk = new BuddyDesk(Model, Feed, Chat, new FakeGui(), new FakeWindow(), () => new BuddySettings(), _ => { }, Clock, TimeZoneInfo.Utc, new object(), () => _woken.Release());
            Draw();
        }

        private readonly SemaphoreSlim _woken = new(0);

        public Clock Clock { get; }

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

        public ChatCard Card => Desk.Geometry!.Layout.Card.ShouldBeOfType<ChatCard>();

        public void OpenChat()
        {
            var layout = Desk.Geometry!.Layout;
            Desk.ButtonDown(1, layout.CatX + 100, layout.CatY + 80);
            Desk.ButtonUp(1, layout.CatX + 100, layout.CatY + 80);
            _woken.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the chat card's opening refresh ended");
            Draw();
        }

        public CardHit Hit(string id) => Card.Hits.Single(h => h.Id == id);

        public void Over(CardHit hit, float dx = 2)
        {
            var layout = Desk.Geometry!.Layout;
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
        if (screen == 1280)
        {
            tip.ShouldNotContain(t => t.Text.Contains(TextWrap.Ellipsis), "the title is whole");
            string.Concat(tip.Select(t => t.Text)).Replace(" ", "").ShouldContain(LongTitle.Replace(" ", ""));
        }
        else if (tip.Any(t => t.Text.Contains(TextWrap.Ellipsis)))
        {
            // A small card cannot hold a tip this long on either side of the id: it takes the roomier side, ends in an ellipsis and keeps off the id.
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
