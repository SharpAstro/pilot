using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The buddy's chat on a fake node: what Enter, a choice button and the idle cat's click send, and how the answer streams into the bubble. No node, no network.</summary>
public sealed class BuddyChatTests
{
    private sealed class FakeNode : IBuddyNode
    {
        public List<string> Said { get; } = [];

        public List<string> Asked { get; } = [];

        public List<string> ChatNow { get; } = [];

        public List<(string Id, string Decision, string? Words)> Answers { get; } = [];

        public ChatPage Page { get; set; } = new() { Entries = [], Total = 0 };

        public string? Refuse { get; set; }

        public Task<string?> SayAsync(string text, CancellationToken cancellationToken)
        {
            Said.Add(text);
            return Task.FromResult(Refuse);
        }

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken)
        {
            Asked.Add(question);
            return Task.FromResult(Refuse);
        }

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken)
        {
            ChatNow.Add(sendId);
            return Task.FromResult<string?>(null);
        }

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken)
        {
            Answers.Add((requestId, decision, words));
            return Task.FromResult(Refuse);
        }

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(Page);
    }

    private sealed class FakeGui : IGuiHandOff
    {
        public List<string> Opened { get; } = [];

        public bool Open(string link)
        {
            Opened.Add(link);
            return true;
        }
    }

    private static TranscriptEntry Said(int index, TranscriptKind kind, string text) => new() { Index = index, Kind = kind, Text = text };

    [Fact]
    public async Task EnterSaysTheInputToTheWatchtowerAndClearsIt()
    {
        var node = new FakeNode();
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        chat.Type("how is flight 42?");
        chat.CanSend.ShouldBeTrue();

        (await chat.EnterAsync(CancellationToken.None)).ShouldBeTrue();

        node.Said.ShouldBe(["how is flight 42?"]);
        chat.Input.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMessageSentWhileTheWatchtowerWorksIsAnsweredAtOnceWithChatNow()
    {
        var node = new FakeNode { Page = new ChatPage { Entries = [], Total = 4, Working = true, Queued = ["why is CI red?"], QueuedIds = ["send-9"] } };
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        chat.Type("why is CI red?");

        await chat.EnterAsync(CancellationToken.None);

        node.Said.ShouldBe(["why is CI red?"]);
        node.ChatNow.ShouldBe(["send-9"]);
    }

    [Fact]
    public async Task TheAnswerStreamsIntoTheBubbleFirstAsPartialWordsThenAsTheFinishedEntry()
    {
        var node = new FakeNode { Page = new ChatPage { Entries = [Said(0, TranscriptKind.Assistant, "an old answer")], Total = 1 } };
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        chat.Type("status?");
        await chat.EnterAsync(CancellationToken.None);
        chat.Answer.ShouldBeNull("the old answer is not the answer to this");

        node.Page = new ChatPage { Entries = [Said(0, TranscriptKind.Assistant, "an old answer"), Said(1, TranscriptKind.User, "status?")], Total = 2, Working = true, Partial = "Three flights" };
        await chat.RefreshAsync(CancellationToken.None);
        chat.Answer.ShouldBe("Three flights");
        chat.Working.ShouldBeTrue();

        node.Page = new ChatPage { Entries = [Said(0, TranscriptKind.Assistant, "an old answer"), Said(1, TranscriptKind.User, "status?"), Said(2, TranscriptKind.Assistant, "Three flights are flying.")], Total = 3 };
        await chat.RefreshAsync(CancellationToken.None);
        chat.Answer.ShouldBe("Three flights are flying.");
    }

    [Fact]
    public async Task SeparateRepliesAreSeparateParagraphsSoAListEndingOneDoesNotTakeInTheNext()
    {
        var node = new FakeNode();
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        chat.Type("status?");
        await chat.EnterAsync(CancellationToken.None);
        node.Page = new ChatPage
        {
            Entries = [Said(0, TranscriptKind.User, "status?"), Said(1, TranscriptKind.Assistant, "Two flights:\n- PIL1\n- PIL2"), Said(2, TranscriptKind.Assistant, "Both are green.")],
            Total = 3, Working = true, Partial = "One more thing",
        };
        await chat.RefreshAsync(CancellationToken.None);

        // A blank line between replies: a single newline would make the second reply a lazy continuation of the bullet "PIL2".
        chat.Answer.ShouldBe("Two flights:\n- PIL1\n- PIL2\n\nBoth are green.\n\nOne more thing");
    }

    [Fact]
    public async Task ALongAnswerIsKeptWholeAndSaysMoreInTheGuiWithALinkThatHandsOffToIt()
    {
        var node = new FakeNode();
        var gui = new FakeGui();
        var fresh = new BuddyChat(node, gui, () => null);
        fresh.Type("go");
        await fresh.EnterAsync(CancellationToken.None);
        node.Page = new ChatPage { Entries = [Said(1, TranscriptKind.Assistant, string.Join(' ', Enumerable.Repeat("word", 400)))], Total = 2 };
        await fresh.RefreshAsync(CancellationToken.None);

        fresh.Answer.ShouldNotBeNull().Split(' ').Length.ShouldBe(400, "the answer is not cut: the card scrolls it");
        fresh.Question.ShouldBe("go");

        fresh.OpenInGui().ShouldBeTrue();
        gui.Opened.ShouldBe([string.Empty]);
        BuddyChat.MoreInTheGui.ShouldBe("more in the GUI");
    }

    [Fact]
    public async Task AnAsksChoicesAreButtonsThatPressAnswerAsk()
    {
        var node = new FakeNode
        {
            Page = new ChatPage
            {
                Entries = [], Total = 0,
                Asks =
                [
                    new ChatAsk
                    {
                        Id = "req-1", Tool = "AskUserQuestion", Summary = "Publish v3?",
                        Questions = [new ChatAskQuestion { Question = "Publish v3?", Options = [new ChatAskOption { Label = "Publish" }, new ChatAskOption { Label = "Change the bubble first" }] }],
                    },
                ],
            },
        };
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        await chat.RefreshAsync(CancellationToken.None);

        var ask = chat.PendingAsk.ShouldNotBeNull();
        ask.Question.ShouldBe("Publish v3?");
        ask.Choices.Select(c => c.Label).ShouldBe(["Publish", "Change the bubble first"]);

        (await chat.PressAsync(ask.Choices[1], CancellationToken.None)).ShouldBeTrue();
        var answer = node.Answers.ShouldHaveSingleItem();
        answer.Id.ShouldBe("req-1");
        answer.Decision.ShouldBe("answer");
        answer.Words.ShouldBe("{\"Publish v3?\":\"Change the bubble first\"}");
    }

    [Fact]
    public async Task APermissionPromptHasAllowOnceAlwaysAllowAndDenyButtons()
    {
        var node = new FakeNode { Page = new ChatPage { Entries = [], Total = 0, Asks = [new ChatAsk { Id = "req-2", Tool = "Bash", Summary = "run: git push origin main (Bash)", AlwaysSays = "run commands starting git push (Bash)" }] } };
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        await chat.RefreshAsync(CancellationToken.None);

        var ask = chat.PendingAsk.ShouldNotBeNull();
        ask.Choices.Select(c => c.Decision).ShouldBe(["allow", "always", "deny"]);
        ask.Choices.Select(c => c.Label).ShouldBe(["Allow once", "Always allow", "Deny"]);
        ask.Keeps.ShouldBe("Always allow keeps: run commands starting git push (Bash)");
        await chat.PressAsync(ask.Choices[1], CancellationToken.None);
        node.Answers.ShouldHaveSingleItem().Decision.ShouldBe("always");
    }

    [Fact]
    public async Task APromptTheNodeCouldKeepNoRuleForHasNoAlwaysAllowButton()
    {
        var node = new FakeNode { Page = new ChatPage { Entries = [], Total = 0, Asks = [new ChatAsk { Id = "req-2", Tool = "Bash", Summary = "run: git push origin main (Bash)" }] } };
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        await chat.RefreshAsync(CancellationToken.None);

        var ask = chat.PendingAsk.ShouldNotBeNull();
        ask.Choices.Select(c => c.Decision).ShouldBe(["allow", "deny"]);
        ask.Keeps.ShouldBeNull();
    }

    [Fact]
    public async Task WhatsGoingOnGoesThroughTheChatAsAQuestion()
    {
        var node = new FakeNode();
        var chat = new BuddyChat(node, new FakeGui(), () => null);

        (await chat.AskWhatsGoingOnAsync(CancellationToken.None)).ShouldBeTrue();

        node.Asked.ShouldBe(["What's going on?"]);
        node.Said.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhileTheWatchtowerIsDownNothingIsTypedOrSentAndTheReasonIsKept()
    {
        var node = new FakeNode();
        var chat = new BuddyChat(node, new FakeGui(), () => "The watchtower is not running: replaced");
        chat.Type("hello");

        chat.Input.ShouldBeEmpty();
        chat.CanSend.ShouldBeFalse();
        (await chat.EnterAsync(CancellationToken.None)).ShouldBeFalse();
        (await chat.AskWhatsGoingOnAsync(CancellationToken.None)).ShouldBeFalse();
        node.Said.ShouldBeEmpty();
        node.Asked.ShouldBeEmpty();
        chat.DisabledReason.ShouldBe("The watchtower is not running: replaced");
    }

    [Fact]
    public async Task ARefusalIsShownAndTheInputIsKeptToTryAgain()
    {
        var node = new FakeNode { Refuse = "refused: maintenance" };
        var chat = new BuddyChat(node, new FakeGui(), () => null);
        chat.Type("hi");

        (await chat.EnterAsync(CancellationToken.None)).ShouldBeFalse();

        chat.Refused.ShouldBe("refused: maintenance");
        chat.Input.ShouldBe("hi");
    }

    // ---- the answer's scroll area (#1483, part 3): a desk on a fake node and window, drawn on the CPU, no process and no wall clock.
    private sealed class FakeWindow : IBuddyWindow
    {
        public void MoveBy(int dx, int dy)
        {
        }

        public void Dropped()
        {
        }
    }

    private sealed class ScrollRig
    {
        public ScrollRig(int lines, float textScale = 1f)
        {
            _textScale = textScale;
            Node = new FakeNode();
            Chat = new BuddyChat(Node, new FakeGui(), () => null);
            Clock = new FakeClock();
            var clock = Clock;
            Model = new BuddyModel(clock);
            var feed = new BuddyFeed(Model, clock, () => new BuddySettings());
            // The desk wakes its host when a chat action it ran in the background ends, after it repaints: counted, so the rig can wait for one.
            var woken = new SemaphoreSlim(0);
            Desk = new BuddyDesk(Model, feed, Chat, new FakeGui(), new FakeWindow(), () => new BuddySettings(), _ => { }, clock, TimeZoneInfo.Utc, new object(), () => woken.Release());
            Chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            Say(lines);
            Draw();
            var at = Desk.Geometry.ShouldNotBeNull().Layout;
            Desk.ButtonDown(1, at.CatX + 100, at.CatY + 80);
            Desk.ButtonUp(1, at.CatX + 100, at.CatY + 80);
            // Opening the chat card refreshes it on the thread pool and repaints when that ends (BuddyDesk.RunAsync). Not waited for, that repaint
            // could land after a test read the desk's version and before it checked it: one extra change, "should be 1 but was 2" (merge group of
            // #1657, Windows, 2026-12-01). Waited for here, so every test starts from a settled desk.
            woken.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue("the chat card's opening refresh ended");
            Chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            Draw();
        }

        private readonly float _textScale;

        public FakeNode Node { get; }

        /// <summary>The desk's clock, moved by hand: a pause between wheel events is a step of it, never a wait.</summary>
        public FakeClock Clock { get; }

        public BuddyChat Chat { get; }

        public BuddyModel Model { get; }

        public BuddyDesk Desk { get; }

        public ChatCard Card => Desk.Geometry.ShouldNotBeNull().Layout.Card.ShouldBeOfType<ChatCard>();

        // The answer is `lines` paragraphs, "line 1" to "line N", so each is one line of the card.
        public void Say(int lines)
        {
            Node.Page = new ChatPage { Entries = [Said(0, TranscriptKind.User, "how many lines?"), Said(1, TranscriptKind.Assistant, string.Join("\n\n", Enumerable.Range(1, lines).Select(i => "line " + i)))], Total = 2 };
            Chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
        }

        public void Draw()
        {
            using var renderer = new RgbaImageRenderer((uint)(480 * _textScale), (uint)(1000 * _textScale));
            var layout = BuddyScene.Draw(renderer, SessionsCapture.FontPath, BuddyPalette.For(false), BuddyScene.ViewOf(Model), 1f, false, 0, Desk.CardFactory<RgbaImage>(), textScale: _textScale);
            Desk.Geometry = new BuddyGeometry(layout);
        }

        // Turns the wheel with the pointer over the middle of the answer area (or off it), then draws again.
        public void Wheel(float dy, bool overAnswer = true)
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            var area = Card.AnswerArea.ShouldNotBeNull();
            var (x, y) = overAnswer ? (layout.CardX + (area.X + 10) * layout.CardScale, layout.CardY + (area.Y + 10) * layout.CardScale) : (layout.CatX + 5, layout.CatY + 5);
            Desk.Wheel(dy, x, y);
            Draw();
        }

        // Several wheel events before one draw, as the host handles a batch of events.
        public void WheelBatch(int count, float dy)
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            var area = Card.AnswerArea.ShouldNotBeNull();
            for (var i = 0; i < count; i++)
            {
                Desk.Wheel(dy, layout.CardX + (area.X + 10) * layout.CardScale, layout.CardY + (area.Y + 10) * layout.CardScale);
            }
            Draw();
        }

        public string[] Shown() => [.. Card.Lines.Where(l => l.Text.StartsWith("line ", StringComparison.Ordinal)).Select(l => l.Text)];

        // The pointer moves off the answer area (onto the cat) and back over it.
        public void PointerOffAndBack()
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            var area = Card.AnswerArea.ShouldNotBeNull();
            Desk.PointerMoved(layout.CatX + 5, layout.CatY + 5);
            Desk.PointerMoved(layout.CardX + (area.X + 10) * layout.CardScale, layout.CardY + (area.Y + 10) * layout.CardScale);
        }
    }

    [Fact]
    public void AFortyLineAnswerShowsItsBottomLinesInAScrollAreaOfAFixedHeightWithAnIndicator()
    {
        var rig = new ScrollRig(40);
        var shown = rig.Shown();
        shown.ShouldContain("line 40");
        shown.ShouldNotContain("line 1");
        shown.Length.ShouldBeLessThan(40);
        rig.Card.AnswerArea.ShouldNotBeNull().H.ShouldBe(ChatCard.AnswerMaxHeight);
        rig.Card.TopRow.ShouldBe(rig.Card.FollowTop);
        rig.Card.Items.ShouldContain(i => i.Kind == CardItemKind.ScrollTrack);
        rig.Card.Items.ShouldContain(i => i.Kind == CardItemKind.ScrollThumb);
        rig.Card.Lines.ShouldContain(l => l.Text == BuddyChat.MoreInTheGui);
        rig.Card.Lines.ShouldContain(l => l.Text == "how many lines?", "the question is the header over the answer");
    }

    [Fact]
    public void TwoWheelNotchesBeforeOneDrawMoveTwoSteps()
    {
        var rig = new ScrollRig(40);
        var before = rig.Card.TopRow;
        rig.WheelBatch(2, 1);
        rig.Card.TopRow.ShouldBe(before - 2 * BuddyDesk.WheelLines);
    }

    [Fact]
    public void TenSmallTouchpadDeltasMoveThreeLines()
    {
        var rig = new ScrollRig(40);
        var before = rig.Card.TopRow;
        rig.WheelBatch(10, 0.1f);
        rig.Card.TopRow.ShouldBe(before - 3);
    }

    [Fact]
    public void AFractionLeftFromOneGestureDoesNotCarryIntoTheNextAfterAPause()
    {
        var rig = new ScrollRig(40);
        var before = rig.Card.TopRow;
        rig.Wheel(0.5f);
        rig.Card.TopRow.ShouldBe(before - 1, "1.5 lines move one, half a line is left");
        rig.Clock.Advance(BuddyDesk.WheelPause);
        rig.Wheel(0.5f);
        rig.Card.TopRow.ShouldBe(before - 2, "the new gesture starts from a whole line: 1.5 lines move one again, not two");

        var steady = new ScrollRig(40);
        var start = steady.Card.TopRow;
        steady.Wheel(0.5f);
        steady.Clock.Advance(BuddyDesk.WheelPause / 10);
        steady.Wheel(0.5f);
        steady.Card.TopRow.ShouldBe(start - 3, "within one gesture the halves add up");
    }

    [Fact]
    public void ASmallTurnDownAtTheBottomDoesNotShortenTheNextTurnUp()
    {
        var rig = new ScrollRig(40);
        var bottom = rig.Card.TopRow;
        rig.Wheel(-0.2f);
        rig.Card.TopRow.ShouldBe(bottom, "nothing below the bottom");
        rig.Wheel(1);
        rig.Card.TopRow.ShouldBe(bottom - BuddyDesk.WheelLines, "a turn the other way starts from a whole line");
    }

    [Fact]
    public void LeavingTheAnswerAreaDropsTheFractionLeftOver()
    {
        var rig = new ScrollRig(40);
        var before = rig.Card.TopRow;
        rig.Wheel(0.5f);
        rig.PointerOffAndBack();
        rig.Wheel(0.5f);
        rig.Card.TopRow.ShouldBe(before - 2);
    }

    [Fact]
    public void TheWheelUpShowsEarlierLinesAndClampsAtTheTop()
    {
        var rig = new ScrollRig(40);
        var before = rig.Card.TopRow;
        rig.Wheel(1);
        rig.Card.TopRow.ShouldBe(before - BuddyDesk.WheelLines);
        rig.Shown().ShouldNotContain("line 40");
        for (var i = 0; i < 40; i++)
        {
            rig.Wheel(1);
        }
        rig.Card.TopRow.ShouldBe(0);
        rig.Shown().ShouldContain("line 1");
        var version = rig.Desk.Version;
        rig.Wheel(1);
        rig.Desk.Version.ShouldBe(version, "a wheel at the top changes nothing, so nothing repaints");
    }

    [Fact]
    public void TheWheelDownClampsAtTheBottomAndFollowsTheStreamAgain()
    {
        var rig = new ScrollRig(40);
        rig.Wheel(5);
        rig.Card.TopRow.ShouldBeLessThan(rig.Card.FollowTop);
        rig.Wheel(-100);
        rig.Card.TopRow.ShouldBe(rig.Card.FollowTop);
        rig.Say(45);
        rig.Draw();
        rig.Shown().ShouldContain("line 45", "pinned to the bottom again, the newest text stays in view");
    }

    [Fact]
    public void NewTextWhileScrolledUpLeavesTheLinesOnScreenWhereTheyAre()
    {
        var rig = new ScrollRig(40);
        rig.Wheel(3);
        var shown = rig.Shown();
        shown.ShouldNotContain("line 40");
        rig.Say(50);
        rig.Draw();
        rig.Shown().ShouldBe(shown);

        var following = new ScrollRig(40);
        following.Say(50);
        following.Draw();
        following.Shown().ShouldContain("line 50");
    }

    [Fact]
    public void AShortAnswerHasNoIndicatorAndTheWheelDoesNothing()
    {
        var rig = new ScrollRig(3);
        rig.Card.Items.Any(i => i.Kind is CardItemKind.ScrollTrack or CardItemKind.ScrollThumb).ShouldBeFalse();
        rig.Card.FollowTop.ShouldBe(0);
        rig.Card.AnswerArea.ShouldNotBeNull().H.ShouldBeLessThan(ChatCard.AnswerMaxHeight, "only as tall as its content");
        var version = rig.Desk.Version;
        rig.Wheel(1);
        rig.Desk.Version.ShouldBe(version);
        rig.Shown().ShouldBe(["line 1", "line 2", "line 3"]);
    }

    [Fact]
    public void AtTheLargestTextSizeAWheelOverTheDrawnAnswerAreaScrollsAndOneJustOutsideDoesNot()
    {
        var rig = new ScrollRig(40, 2.25f);
        var layout = rig.Desk.Geometry.ShouldNotBeNull().Layout;
        layout.CardScale.ShouldBe(2.25f);
        var area = rig.Card.AnswerArea.ShouldNotBeNull();
        var s = layout.CardScale;
        var version = rig.Desk.Version;
        // One unit above the area's top edge and one right of its right edge, in window pixels: not the answer.
        rig.Desk.Wheel(1, layout.CardX + (area.X + 10) * s, layout.CardY + area.Y * s - 1);
        rig.Desk.Wheel(1, layout.CardX + (area.X + area.W) * s + 1, layout.CardY + (area.Y + 10) * s);
        rig.Desk.Version.ShouldBe(version);
        rig.Card.TopRow.ShouldBe(rig.Card.FollowTop);
        // The last pixel inside the bottom edge is the answer: it scrolls.
        rig.Desk.Wheel(1, layout.CardX + (area.X + 10) * s, layout.CardY + (area.Y + area.H) * s - 1);
        rig.Draw();
        rig.Card.TopRow.ShouldBeLessThan(rig.Card.FollowTop);
    }

    [Fact]
    public void AWheelOffTheAnswerAreaDoesNotScrollIt()
    {
        var rig = new ScrollRig(40);
        var version = rig.Desk.Version;
        rig.Wheel(2, overAnswer: false);
        rig.Desk.Version.ShouldBe(version);
        rig.Card.TopRow.ShouldBe(rig.Card.FollowTop);
    }

    [Fact]
    public void ANewQuestionPinsTheAnswerToTheBottomAgain()
    {
        var rig = new ScrollRig(40);
        rig.Wheel(5);
        rig.Card.TopRow.ShouldBeLessThan(rig.Card.FollowTop);
        rig.Desk.TextTyped("again");
        rig.Desk.EnterPressed();
        rig.Draw();
        rig.Card.TopRow.ShouldBe(rig.Card.FollowTop);
    }
}
