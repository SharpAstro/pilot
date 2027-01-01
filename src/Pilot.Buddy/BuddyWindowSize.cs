using Pilot.Ui;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Buddy;

/// <summary>
/// How big the window is, in design pixels: the cat and its cushion plus the tallest, widest thing it can ever show above (or below) it, so a card never
/// needs a bigger window and the window never resizes. Measured on the CPU with the card builders' own worst cases (ten long peek rows, the settings,
/// a chat with a long ask and its choices, the longest bubble, the fullest away digest), so the size follows the cards if they change.
/// </summary>
public static class BuddyWindowSize
{
    private const string LongWord = "Pilot.Gui.Tests.BuddyCatCaptureTests.SomeVeryLongTestNameThatHasNoSpacesAtAllAndWouldRunOutOfTheCard";

    /// <summary>The window's width and height in design pixels, for the cat at <paramref name="catSize"/> (the card and bubble text stay at the system scale) and the cards at <paramref name="textScale"/> (Windows text size, 1 to 2.25): the card part grows by it, the cat and margins do not.</summary>
    public static (float Width, float Height) Measure(string fontPath, float catSize = 1f, float textScale = 1f)
    {
        using var renderer = new RgbaImageRenderer(4, 4);
        textScale = BuddyScene.ClampTextScale(textScale);
        // The cards are built with a pen at the text scale, so the measured card is the drawn one; sizes come back in card design pixels and are grown below.
        var pen = new Pen<RgbaImage>(renderer, fontPath, 0, 0, textScale);
        var width = 0f;
        var height = 0f;
        void Take(float w, float h)
        {
            width = MathF.Max(width, w);
            height = MathF.Max(height, h);
        }

        var rows = Enumerable.Range(0, PeekCard.MaxRows + 2)
            .Select(i => new PeekRow(i % 3 == 0 ? PeekState.Asking : PeekState.Working, "SE1", "review of PR #1351 in SharpAstro/pilot " + LongWord, "working 12 h 30 min", null)).ToList();
        var peek = PeekCard.Build(pen, new PeekView(3, rows.Count, rows));
        Take(peek.Width, peek.Height);
        // The hover list at its worst: the most rows, each with a long title and a long place (#1381 section 10: the bubble is never cut by the window).
        var hoverRows = Enumerable.Range(0, HoverCard.MaxRows + 2)
            .Select(i => new HoverRow("CI failed on the parser leg and the watchtower asks you " + LongWord, "flight DIR330 leg " + LongWord, "since 12 h 30 min", null)).ToList();
        var hover = HoverCard.Build(pen, new HoverView("9 need you " + LongWord, "12 sessions working on 3 nodes. " + LongWord, hoverRows));
        Take(hover.Width, hover.Height);
        var settings = SettingsCard.Build(pen, new BuddySettings());
        Take(settings.Width, settings.Height);

        var ask = new ChatAsk
        {
            Id = "r", Tool = "AskUserQuestion", Summary = "q",
            Questions =
            [
                new ChatAskQuestion
                {
                    Question = "Publish v3 of Desktop cat buddy, or change the bubble first? " + LongWord,
                    Options = [.. new[] { "Publish", "Change the bubble first", "Neither, ask me again tomorrow about " + LongWord }.Select(o => new ChatAskOption { Label = o })],
                },
            ],
        };
        // A permission prompt with a long command: its three buttons, and what Always allow would keep over them.
        var prompt = new ChatAsk { Id = "p", Tool = "Bash", Summary = $"run: git push origin {LongWord} {LongWord} (Bash)", AlwaysSays = $"run: git push origin {LongWord} {LongWord} (Bash)" };
        // Forty lines of answer at least: the scroll area is full, with its indicator and the question over it.
        var longAnswer = new ChatPage
        {
            Entries =
            [
                new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = "How is flight 42 doing and is CI green on all of its pull requests? " + LongWord },
                new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = string.Join("\n\n", Enumerable.Repeat("Three flights are flying and one waits on you. " + LongWord, 20)) },
            ],
            // The chat reads its answer from the entry at the page's total on: the entries are all after the line.
            Total = 1,
        };
        foreach (var page in new[]
        {
            new ChatPage { Entries = [], Total = 0, Asks = [ask] },
            longAnswer,
            // The tallest of all: an ask waiting on top of the question and a full scroll area of answer.
            new ChatPage { Entries = longAnswer.Entries, Total = longAnswer.Total, Asks = [ask] },
            new ChatPage { Entries = longAnswer.Entries, Total = longAnswer.Total, Asks = [prompt] },
        })
        {
            // With what is said over the input while the watchtower does not run, which a crash in the middle of an answer shows with it.
            var chat = new BuddyChat(new FixedNode(page), new NoGui(), () => null) { NoticeFrom = () => DownNotice };
            chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
            chat.Type(string.Join(' ', Enumerable.Repeat("how is flight 42 doing and is CI green on all of its pull requests", 3)));
            var card = ChatCard.Build(pen, chat);
            Take(card.Width, card.Height);
        }

        foreach (var kind in new[] { NoticeKind.Ask, NoticeKind.Trouble, NoticeKind.GoodNews })
        {
            var bubble = SpeechBubble.ForNotice(pen, new BuddyNotice("n", kind, "A title that is long enough to take two lines of the bubble " + LongWord, string.Join(' ', Enumerable.Repeat("The body says what happened and what to do.", 12))));
            Take(bubble.Width, bubble.Height);
        }

        // The away digest at its worst (#1846): every kind, so the counts take their longest words, and more items than it draws, each with a long title and place.
        var digestItems = Enumerable.Range(0, DigestCard.MaxRows + 3)
            .Select(i => new BuddyNotice($"n{i}", (NoticeKind)(i % 3), "CI failed on the parser leg and the watchtower asks you " + LongWord, "flight DIR330 leg " + LongWord)).ToList();
        var digest = DigestCard.Build(pen, new BuddyDigest(digestItems), "row:0");
        Take(digest.Width, digest.Height);

        var w = MathF.Max(BuddyScene.Margin + (GrumpCat.Width + 4) * catSize + BuddyScene.Margin, BuddyScene.Margin + 4 + width * textScale + BuddyScene.Margin);
        var h = BuddyScene.Margin + (GrumpCat.CushionY + GrumpCat.CushionHeight) * catSize + BuddyScene.BubbleGap + height * textScale + BuddyScene.Margin;
        return (MathF.Ceiling(w), MathF.Ceiling(h));
    }

    // About as long as the node's longest words of a watchtower that a message starts.
    private const string DownNotice = "The watchtower has not been running since Mon 12:47 (pilot was updated or restarted); it failed to start 2 times, so the node tries again only after a new release or once a card is closed; a message from the person starts it at once.";

    private sealed class FixedNode(ChatPage page) : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(page);
    }

    private sealed class NoGui : IGuiHandOff
    {
        public bool Open(string link) => true;
    }
}
