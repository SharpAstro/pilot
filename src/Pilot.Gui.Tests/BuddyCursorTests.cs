using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1483 part 1 on fakes: the cursor the buddy window wants follows the hit under the pointer. The hand over every pressable hit of the chat, peek,
/// settings and hover cards, the I-beam over the chat input, the arrow over the empty panel; asking never bumps the desk's version, so nothing repaints.
/// Drawn on the CPU with a fake window and a null node, no real process.
/// </summary>
public sealed class BuddyCursorTests
{
    private static string Font => SessionsCapture.FontPath;

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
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

    // Answers the chat with a page the test sets: a long answer and, if set, a pending ask with choices.
    private sealed class PageNode : IBuddyNode
    {
        public ChatPage? Page { get; set; }

        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult(Page);
    }

    private sealed class FakeGui : IGuiHandOff
    {
        public bool Open(string link) => true;
    }

    private sealed class Rig
    {
        public Rig(ChatPage? page = null, bool othersShowCards = false)
        {
            var clock = new Clock();
            Model = new BuddyModel(clock);
            var feed = new BuddyFeed(Model, clock, () => new BuddySettings()) { NodeName = "SE1" };
            if (othersShowCards)
            {
                // Another client shows the cards, so the card is a badge on the sleeping cat and the hover list shows it as a row.
                feed.Apply(new SnapshotEvent { Seq = 0, At = clock.GetUtcNow(), Stream = "s", Notes = [], Flights = [], Sessions = [], Cards = [] });
                feed.Apply(new OthersShowCardsEvent { Seq = 1, At = clock.GetUtcNow(), Shown = true });
            }
            feed.Apply(new SnapshotEvent
            {
                Seq = 0, At = clock.GetUtcNow(), Stream = othersShowCards ? "s2" : "s", Notes = [], Flights = [],
                Sessions =
                [
                    new SessionRow
                    {
                        Id = "ask1", SessionId = "ask1", Name = "ask1", Kind = SessionKind.Background, Cwd = "C:\\x", Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 1,
                        State = SessionState.Waiting, SpendWeighted = 0, StartedAt = new DateTimeOffset(2026, 11, 28, 7, 0, 0, TimeSpan.Zero), Asking = "Publish?",
                        WaitingSince = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero),
                    },
                ],
                Cards =
                [
                    new CardRow { Id = "card-1", Bin = CardBin.Ring, Kind = "session-waiting", Subject = "session/ask1", Title = "Asks", At = new DateTimeOffset(2026, 11, 28, 8, 0, 0, TimeSpan.Zero), State = CardState.Open },
                ],
            });
            Feed = feed;
            var node = new PageNode { Page = page };
            Chat = new BuddyChat(node, new FakeGui(), () => null);
            if (page is not null)
            {
                Chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
            // The desk wakes its host when a chat action it ran in the background ends, after it repaints: counted, so the rig can wait for
            // one, as BuddyChatTests' rig does.
            Desk = new BuddyDesk(Model, feed, Chat, new FakeGui(), new FakeWindow(), () => new BuddySettings(), _ => { }, clock, TimeZoneInfo.Utc, new object(), () => _woken.Release(), null, Opened.TrySetResult);
            Draw();
        }

        private readonly SemaphoreSlim _woken = new(0);

        /// <summary>The URL an answer's link press handed to the opener (no process starts).</summary>
        public TaskCompletionSource<string> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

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

        public T Card<T>() where T : BuddyCard => Desk.Geometry.ShouldNotBeNull().Layout.Card.ShouldBeOfType<T>();

        public (float X, float Y) Inside(CardHit hit)
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            return (layout.CardX + hit.X + 4, layout.CardY + hit.Y + 4);
        }

        public BuddyCursor Over(CardHit hit)
        {
            var (x, y) = Inside(hit);
            Desk.PointerMoved(x, y);
            return Desk.Cursor;
        }

        public void Click((float X, float Y) at)
        {
            Desk.ButtonDown(1, at.X, at.Y);
            Desk.ButtonUp(1, at.X, at.Y);
        }

        /// <summary>Waits until a chat action that a click began has ended: the desk wakes its host after it.</summary>
        public async Task WokenAsync() => (await _woken.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBeTrue("the click's action ended");

        // Opening the chat starts its refresh on the thread pool, and the desk repaints when it ends. Waited for, so a test reading
        // Desk.Version after this cannot see that repaint land later: on a slow Windows runner it landed during
        // TheChatsLinksAreTheHandAndItsInputIsTheIBeam's pointer moves (Version 1 to 2, pilot #1697's CI, 2026-12-03).
        public void OpenChat()
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            Click((layout.CatX + 100, layout.CatY + 80));
            _woken.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the chat card's opening refresh ended");
            Draw();
        }
    }

    private static ChatPage LongAnswerWithAsk() => new()
    {
        // The chat shows only what comes after its first read (Index at or past Total), so the answer sits at Total.
        Total = 1,
        Entries =
        [
            new TranscriptEntry { Index = 1, Kind = TranscriptKind.Assistant, Text = string.Join(' ', Enumerable.Repeat("A long answer that is cut for the card.", 40)) },
        ],
        Asks =
        [
            new ChatAsk
            {
                Id = "req-1", Tool = "AskUserQuestion", Summary = "Which one?",
                Questions = [new ChatAskQuestion { Question = "Which one?", Options = [new ChatAskOption { Label = "First" }, new ChatAskOption { Label = "Second" }] }],
            },
        ],
    };

    [Fact]
    public void TheChatsLinksAreTheHandAndItsInputIsTheIBeam()
    {
        var rig = new Rig();
        rig.OpenChat();
        var chat = rig.Card<ChatCard>();
        var version = rig.Desk.Version;

        rig.Over(chat.Hits.Single(h => h.Id == "whatsgoing")).ShouldBe(BuddyCursor.Hand);
        rig.Over(chat.Hits.Single(h => h.Id == ChatCard.SessionsId)).ShouldBe(BuddyCursor.Hand);
        rig.Over(chat.Hits.Single(h => h.Id == "input")).ShouldBe(BuddyCursor.IBeam);
        rig.Desk.Version.ShouldBe(version, "a cursor change repaints nothing");
    }

    [Fact]
    public void TheHoverListsRowsAreTheHandAndTheCatBelowItIsTheArrow()
    {
        var rig = new Rig(null, othersShowCards: true);
        var layout = rig.Desk.Geometry.ShouldNotBeNull().Layout;
        // The pointer over the cat shows the hover list (nothing is open).
        rig.Desk.PointerMoved(layout.CatX + 100, layout.CatY + 80);
        rig.Draw();
        var hover = rig.Card<HoverCard>();
        hover.Hits.ShouldNotBeEmpty("the hover list has pressable rows");
        foreach (var hit in hover.Hits)
        {
            rig.Over(hit).ShouldBe(BuddyCursor.Hand, hit.Id);
        }

        layout = rig.Desk.Geometry.ShouldNotBeNull().Layout;
        rig.Desk.PointerMoved(layout.CatX + 100, layout.CatY + 80);
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Arrow, "the cat itself is no link");
    }

    [Fact]
    public void AChoiceButtonAndTheMoreLinkAreTheHand()
    {
        var rig = new Rig(LongAnswerWithAsk());
        rig.OpenChat();
        var chat = rig.Card<ChatCard>();

        chat.Hits.Select(h => h.Id).ShouldContain("choice:0");
        chat.Hits.Select(h => h.Id).ShouldContain("more");
        rig.Over(chat.Hits.Single(h => h.Id == "choice:0")).ShouldBe(BuddyCursor.Hand);
        rig.Over(chat.Hits.Single(h => h.Id == "choice:1")).ShouldBe(BuddyCursor.Hand);
        rig.Over(chat.Hits.Single(h => h.Id == "more")).ShouldBe(BuddyCursor.Hand);
    }

    [Fact]
    public void AnEmptyPanelAndTheWindowsEdgeAreTheArrow()
    {
        var rig = new Rig();
        rig.OpenChat();
        var layout = rig.Desk.Geometry.ShouldNotBeNull().Layout;
        var chat = rig.Card<ChatCard>();

        rig.Over(chat.Hits.Single(h => h.Id == "input")).ShouldBe(BuddyCursor.IBeam);
        rig.Desk.PointerMoved(layout.CardX + 2, layout.CardY + 2);
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Arrow, "the card's padding is no hit");

        rig.Over(chat.Hits.Single(h => h.Id == "whatsgoing")).ShouldBe(BuddyCursor.Hand);
        rig.Desk.PointerLeft();
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Arrow, "the pointer left the window");
    }

    [Fact]
    public async Task AnAnswersLinkIsTheHandAndAPressOpensItsHttpUrl()
    {
        var rig = new Rig(new ChatPage
        {
            Total = 1,
            Entries = [new TranscriptEntry { Index = 1, Kind = TranscriptKind.Assistant, Text = "See [the docs](https://example.com/docs) or [a file](file:///C:/secret.txt)." }],
        });
        rig.OpenChat();
        var chat = rig.Card<ChatCard>();

        chat.LinkUrls.ShouldBe(["https://example.com/docs", "file:///C:/secret.txt"]);
        var hit = chat.Hits.Single(h => h.Id == "link:0");
        rig.Over(hit).ShouldBe(BuddyCursor.Hand);

        // A press on a link that is no web address opens nothing, and the card says so; the web one goes to the browser, and takes those words off again.
        rig.Click(rig.Inside(chat.Hits.Single(h => h.Id == "link:1")));
        await rig.WokenAsync();
        rig.Opened.Task.IsCompleted.ShouldBeFalse();
        rig.Chat.Refused.ShouldBe(SystemOpen.NotWeb);
        rig.Draw();
        rig.Card<ChatCard>().Lines.ShouldContain(l => l.Text.Contains("no web address", StringComparison.Ordinal));
        rig.Click(rig.Inside(rig.Card<ChatCard>().Hits.Single(h => h.Id == "link:0")));
        (await rig.Opened.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBe("https://example.com/docs");
        await rig.WokenAsync();
        rig.Chat.Refused.ShouldBeNull();
    }

    [Fact]
    public void ANewLayoutUnderAStillPointerWorksItsCursorOutAgain()
    {
        var rig = new Rig();
        rig.OpenChat();
        var whatsGoing = rig.Card<ChatCard>().Hits.Single(h => h.Id == "whatsgoing");
        var at = rig.Inside(whatsGoing);
        rig.Over(whatsGoing).ShouldBe(BuddyCursor.Hand);

        // A typed letter hides "What's going on?"; the card is anchored over the cat, so it shrinks from the top and the input slides down under the pointer.
        rig.Desk.TextTyped("x");
        var layout = rig.Draw();
        var input = rig.Card<ChatCard>().Hits.Single(h => h.Id == "input");
        rig.Card<ChatCard>().Hits.ShouldNotContain(h => h.Id == "whatsgoing");
        at.X.ShouldBeInRange(layout.CardX + input.X, layout.CardX + input.X + input.Width, "the sample needs the input under the still pointer");
        at.Y.ShouldBeInRange(layout.CardY + input.Y, layout.CardY + input.Y + input.Height);

        rig.Desk.Cursor.ShouldBe(BuddyCursor.IBeam, "the pointer did not move, but what is under it did");
    }

    [Fact]
    public void ClosingTheCardResetsTheCursorToTheArrow()
    {
        var rig = new Rig();
        rig.OpenChat();
        rig.Over(rig.Card<ChatCard>().Hits.Single(h => h.Id == "input")).ShouldBe(BuddyCursor.IBeam);

        rig.Desk.Escape();

        rig.Desk.Cursor.ShouldBe(BuddyCursor.Arrow);
    }

    [Fact]
    public void EveryControlOfTheSettingsCardIsTheHand()
    {
        var rig = new Rig();
        rig.Desk.ShowSettings();
        rig.Draw();
        var settings = rig.Card<SettingsCard>();

        settings.Hits.ShouldNotBeEmpty();
        foreach (var hit in settings.Hits)
        {
            rig.Over(hit).ShouldBe(BuddyCursor.Hand, hit.Id);
        }
    }

    [Fact]
    public void EveryPeekRowAndTheTalkLinkAreTheHand()
    {
        var rig = new Rig();
        rig.OpenChat();
        var layout = rig.Desk.Geometry.ShouldNotBeNull().Layout;
        var sessions = rig.Card<ChatCard>().Hits.Single(h => h.Id == ChatCard.SessionsId);
        rig.Click((layout.CardX + sessions.X + 4, layout.CardY + sessions.Y + 4));
        rig.Draw();
        var peek = rig.Card<PeekCard>();

        peek.Hits.ShouldNotBeEmpty();
        foreach (var hit in peek.Hits)
        {
            rig.Over(hit).ShouldBe(BuddyCursor.Hand, hit.Id);
        }
    }
}
