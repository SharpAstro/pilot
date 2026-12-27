using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// An input method (Pinyin, Kana) in the buddy's chat box: what it composes stands underlined after what is typed, its candidates have a place that does not move with
/// each key, and nothing of it is sent, deleted or left behind before it is committed. No window: the host passes SDL's events and the place on.
/// </summary>
public sealed class BuddyCompositionTests
{
    private sealed class FakeNode : IBuddyNode
    {
        public List<string> Said { get; } = [];

        public Task<string?> SayAsync(string text, CancellationToken cancellationToken)
        {
            Said.Add(text);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(new ChatPage { Entries = [], Total = 0 });
    }

    private sealed class FakeGui : IGuiHandOff
    {
        public bool Open(string link) => true;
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

    private sealed class Rig
    {
        public Rig()
        {
            Model = new BuddyModel(TimeProvider.System);
            Chat = new BuddyChat(Node, new FakeGui(), () => Down);
            Desk = new BuddyDesk(Model, new BuddyFeed(Model, TimeProvider.System, () => new BuddySettings()), Chat, new FakeGui(), new FakeWindow(), () => new BuddySettings(), _ => { },
                TimeProvider.System, TimeZoneInfo.Utc, new object(), () => { });
            Desk.Summon();
        }

        public string? Down { get; set; }

        public FakeNode Node { get; } = new();

        public BuddyModel Model { get; }

        public BuddyChat Chat { get; }

        public BuddyDesk Desk { get; }

        // The scene as the window has it, at a text scale of its own, so a place in the card is not a place in the window by chance.
        public SceneLayout Draw()
        {
            using var renderer = new RgbaImageRenderer(630, 1140);
            return BuddyScene.Draw(renderer, SessionsCapture.FontPath, BuddyPalette.For(true), BuddyScene.ViewOf(Model), 1.5f, true, 0, pen => ChatCard.Build(pen, Chat));
        }

        public ChatCard Card() => Draw().Card.ShouldBeOfType<ChatCard>();
    }

    private static string InputText(ChatCard card) => card.Items.Last(i => i.Kind == CardItemKind.Text && i.Tone == CardTone.Button).Text;

    [Fact]
    public void WhatIsComposedStandsUnderlinedAfterWhatIsTypedAndTheCandidatesStayAtItsStart()
    {
        var rig = new Rig();
        rig.Desk.TextTyped("Say ");
        var cursor = rig.Card().Items.Single(i => i.Kind == CardItemKind.Cursor).X;

        rig.Desk.TextComposed("ni", -1);
        var first = rig.Card();
        rig.Desk.TextComposed("ni'hao", 6);
        var second = rig.Card();

        InputText(second).ShouldBe("Say ni'hao");
        var line = second.Items.Single(i => i.Kind == CardItemKind.Underline);
        line.X.ShouldBe(cursor - 1, 0.01f, "it begins after what is typed");
        var end = second.Items.Single(i => i.Kind == CardItemKind.Cursor);
        end.X.ShouldBe(line.X + line.Width + 1, 0.01f, "the cursor is after it");
        line.Y.ShouldBeGreaterThan(end.Y, "under the text, not over it");
        var place = first.Typing.ShouldNotBeNull();
        place.X.ShouldBe(line.X, 0.01f);
        second.Typing.ShouldBe(place, "the candidates do not run along with each key");
    }

    [Fact]
    public void ACaretInsideTheCompositionIsDrawnThere()
    {
        var rig = new Rig();
        rig.Desk.TextComposed("abcd", 0);
        var card = rig.Card();
        card.Items.Single(i => i.Kind == CardItemKind.Cursor).X.ShouldBe(card.Items.Single(i => i.Kind == CardItemKind.Underline).X + 1, 0.01f);

        // One past its end, as no input method should give, is its end.
        rig.Desk.TextComposed("abcd", 9);
        rig.Chat.Composing.Caret.ShouldBe(4);
    }

    [Fact]
    public async Task NothingIsSentOrDeletedUntilItIsCommitted()
    {
        var rig = new Rig();
        rig.Desk.TextTyped("Say ");
        rig.Desk.TextComposed("nihao", -1);

        (await rig.Chat.EnterAsync(TestContext.Current.CancellationToken)).ShouldBeFalse();
        rig.Desk.BackspacePressed();
        rig.Node.Said.ShouldBeEmpty();
        rig.Chat.Input.ShouldBe("Say ");

        rig.Desk.TextTyped("你好");
        rig.Chat.Composing.Text.ShouldBeEmpty();
        rig.Card().Items.ShouldNotContain(i => i.Kind == CardItemKind.Underline);
        (await rig.Chat.EnterAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();
        rig.Node.Said.ShouldBe(["Say 你好"]);
    }

    [Fact]
    public void EachKeyRepaintsAndAClosedCardKeepsNoneOfIt()
    {
        var rig = new Rig();
        var before = rig.Desk.ContentKey();
        rig.Desk.TextComposed("n", 1);
        var one = rig.Desk.ContentKey();
        one.ShouldNotBe(before);
        rig.Desk.TextComposed("n", 0);
        rig.Desk.ContentKey().ShouldNotBe(one, "its caret alone moved");

        rig.Desk.FocusLost();
        rig.Chat.Composing.Text.ShouldBeEmpty();
        // SDL says that it ended after the card is gone, and what comes late is not for a closed card.
        rig.Desk.TextComposed("ni", 2);
        rig.Chat.Composing.Text.ShouldBeEmpty();
    }

    [Fact]
    public void AnInputThatTakesNoTextComposesNoneAndNamesNoPlace()
    {
        var rig = new Rig { Down = "The watchtower is down" };
        rig.Desk.TextComposed("nihao", -1);
        rig.Chat.Composing.Text.ShouldBeEmpty();
        rig.Card().Typing.ShouldBeNull();
    }

    [Fact]
    public void ThePlaceInTheWindowIsWhereTheTextIsDrawn()
    {
        var rig = new Rig();
        rig.Desk.TextTyped("Say ");
        rig.Desk.TextComposed("nihao", -1);
        var layout = rig.Draw();
        var line = layout.Card.ShouldNotBeNull().Items.Single(i => i.Kind == CardItemKind.Underline);

        var place = new BuddyGeometry(layout).Typing.ShouldNotBeNull();

        layout.CardScale.ShouldBe(1.5f);
        place.X.ShouldBe(layout.CardX + line.X * 1.5f, 0.01f);
        place.Y.ShouldBeLessThan(layout.CardY + line.Y * 1.5f);
        (place.Y + place.H).ShouldBeGreaterThanOrEqualTo(layout.CardY + (line.Y + line.Height) * 1.5f, "the candidates open under the underline, not over it");
    }

    [Fact]
    public void ALongLineKeepsItsEndInViewAndCutsNoCharacterInTwo()
    {
        var rig = new Rig();
        rig.Desk.TextTyped(string.Concat(Enumerable.Repeat("😀a", 40)));
        rig.Desk.TextComposed("ni'hao", -1);

        var card = rig.Card();
        var shown = InputText(card);
        shown.ShouldStartWith(TextWrap.Ellipsis);
        shown.ShouldEndWith("ni'hao");
        shown.EnumerateRunes().ShouldNotContain(System.Text.Rune.ReplacementChar);
        card.Tooltips["input"].ShouldEndWith("ni'hao");
        var box = card.Items.Last(i => i.Kind == CardItemKind.Box);
        var cursor = card.Items.Single(i => i.Kind == CardItemKind.Cursor);
        cursor.X.ShouldBeInRange(box.X, box.X + box.Width);
    }

    [Fact]
    public void BackspaceTakesAWholeCharacter()
    {
        var rig = new Rig();
        rig.Desk.TextTyped("好😀");
        rig.Desk.BackspacePressed();
        rig.Chat.Input.ShouldBe("好");
        rig.Desk.BackspacePressed();
        rig.Desk.BackspacePressed();
        rig.Chat.Input.ShouldBeEmpty();
    }
}
