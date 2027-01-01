using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The words of a watchtower that does not run on the buddy's chat card (#2301) take their room from the answer: the card is never taller for them than the
/// window was sized for, the node's own words are whole, and longer ones end in an ellipsis with the whole on hover.
/// </summary>
public sealed class ChatStandingRoomTests
{
    /// <summary>About as long as the node's longest words of a watchtower that a message starts.</summary>
    internal const string Longest = "The watchtower has not been running since Mon 12:47 (pilot was updated or restarted); it failed to start 2 times, so the node tries again only after a new release or once a card is closed; a message from the person starts it at once.";

    private static readonly string TooLong = string.Join(' ', Enumerable.Repeat(Longest, 4));

    private sealed class Node(ChatPage page) : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(page);
    }

    private sealed class Gui : IGuiHandOff
    {
        public bool Open(string link) => true;
    }

    private static ChatPage Page(int paragraphs, bool ask) => new()
    {
        Entries = paragraphs == 0 ? [] :
        [
            new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = "How is flight 42 doing and is CI green on all of its pull requests, and what waits on me before the release can go out?" },
            new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = string.Join("\n\n", Enumerable.Repeat("Three flights fly and one waits on you.", paragraphs)) },
        ],
        // The chat reads its answer from the entry at the page's total on.
        Total = paragraphs == 0 ? 0 : 1,
        Asks = ask ? [new ChatAsk { Id = "p", Tool = "Bash", Summary = "run: git push origin main (Bash)", AlwaysSays = "run: git push origin main (Bash)" }] : [],
    };

    private static BuddyChat Chat(ChatPage page, string? words, bool disabled)
    {
        var chat = new BuddyChat(new Node(page), new Gui(), () => disabled ? words : null) { NoticeFrom = () => disabled ? null : words };
        chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
        return chat;
    }

    private static ChatCard Card(float textScale, ChatPage page, string? words, bool disabled, string? hovered = null)
    {
        using var renderer = new RgbaImageRenderer(4, 4);
        var chat = Chat(page, words, disabled);
        return ChatCard.Build(new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, textScale), chat, hovered: hovered);
    }

    private static string Said(ChatCard card) => string.Concat(card.Lines.Select(l => l.Text)).Replace(" ", "");

    [Theory]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    [InlineData(2.25f, false)]
    [InlineData(2.25f, true)]
    public void TheCardIsNeverTallerForTheWordsThanWithAFullAnswer(float textScale, bool disabled)
    {
        var tallest = Card(textScale, Page(40, ask: true), null, false).Height;
        foreach (var words in new[] { Longest, TooLong })
        {
            foreach (var paragraphs in new[] { 0, 1, 4, 40 })
            {
                foreach (var ask in new[] { false, true })
                {
                    Card(textScale, Page(paragraphs, ask), words, disabled).Height.ShouldBeLessThanOrEqualTo(tallest + 0.01f, $"{paragraphs} paragraphs, ask {ask}, {words.Length} characters");
                }
            }
        }
    }

    [Theory]
    [InlineData(1f, false)]
    [InlineData(1f, true)]
    [InlineData(2.25f, false)]
    [InlineData(2.25f, true)]
    public void TheNodesLongestWordsAreWholeAndTheAnswerStillScrolls(float textScale, bool disabled)
    {
        foreach (var paragraphs in new[] { 0, 1, 40 })
        {
            var card = Card(textScale, Page(paragraphs, ask: false), Longest, disabled);
            Said(card).ShouldContain(Longest.Replace(" ", ""));
            card.Hits.ShouldNotContain(h => h.Id == ChatCard.StandingId);
        }
        var full = Card(textScale, Page(40, ask: false), Longest, disabled);
        full.FollowTop.ShouldBeGreaterThan(0);
        full.Lines.Count(l => l.Text.StartsWith("Three flights", StringComparison.Ordinal)).ShouldBeGreaterThan(0, "some of the answer shows");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LongerWordsAreCutWithTheWholeOnHover(bool disabled)
    {
        var card = Card(1f, Page(40, ask: true), TooLong, disabled);
        card.Lines.ShouldContain(l => l.Text.EndsWith(TextWrap.Ellipsis, StringComparison.Ordinal));
        card.AnswerArea.ShouldNotBeNull().H.ShouldBeGreaterThan(0);
        var hit = card.Hits.Single(h => h.Id == ChatCard.StandingId);
        card.HitAt(hit.X + hit.Width / 2, hit.Y + hit.Height / 2).ShouldNotBeNull().Id.ShouldBe(ChatCard.StandingId, "found before the input under it");
        ChatCard.TipFor(card, ChatCard.StandingId, null).ShouldBe(TooLong);
        ChatCard.IsCutLine(ChatCard.StandingId).ShouldBeTrue("a press on it does nothing");
        Card(1f, Page(40, ask: true), TooLong, disabled, ChatCard.StandingId).Items.ShouldContain(i => i.Kind == CardItemKind.TipBox);
    }

    [Fact]
    public void ARevealedAskIsReadByScrollingInTheSmallerAnswer()
    {
        var asked = new CardRow
        {
            Id = "c1", Bin = CardBin.ForYou, Subject = "session/c1", At = DateTimeOffset.UnixEpoch, Kind = CardKinds.SessionAsk, State = CardState.Open, Title = "t", Choices = [],
            Detail = string.Join(' ', Enumerable.Range(1, 60).Select(i => $"word{i}")),
        };
        using var renderer = new RgbaImageRenderer(4, 4);
        var chat = Chat(Page(1, ask: false), Longest, disabled: false);
        var pen = new Pen<RgbaImage>(renderer, SessionsCapture.FontPath, 0, 0, 1f);
        var seen = new HashSet<string>();
        var last = ChatCard.Build(pen, chat, 0, revealed: asked).FollowTop;
        last.ShouldBeGreaterThan(0);
        for (var top = 0; top <= last; top++)
        {
            seen.UnionWith(ChatCard.Build(pen, chat, top, revealed: asked).Lines.SelectMany(l => l.Text.Split(' ')));
        }
        Enumerable.Range(1, 60).ShouldAllBe(i => seen.Contains($"word{i}"), "every word of it comes into view");
    }
}
