using Pilot.Ui;
using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The peek, settings and chat cards of the desktop cat drawn on the CPU, bright and dark, at a wide and a narrow screen, empty, with many rows and with very
/// long ones: no text over text, every line inside its card and the card inside the screen above the cat, long text ended in an ellipsis with the whole in the
/// hover, and every colour readable on the panel. The PNGs go to the job's artifacts folder (PILOT_JOB_ARTIFACTS) or the temp folder, never into the plane.
/// </summary>
public sealed class BuddyPeekSettingsCaptureTests
{
    private static readonly string OutFolder = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-buddy-captures");

    private static string Font => SessionsCapture.FontPath;

    internal const string LongWord = "Pilot.Gui.Tests.BuddyCatCaptureTests.SomeVeryLongTestNameThatHasNoSpacesAtAllAndWouldRunOutOfTheCard";

    public static TheoryData<string, string, bool, bool> Cases()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (var card in new[] { "peek-empty", "peek-many", "peek-long", "settings", "chat-idle", "chat-ask", "chat-prompt", "chat-prompt-long", "chat-answer", "chat-markdown", "chat-long-scrolled", "chat-down", "chat-down-starts", "chat-down-answer", "chat-typing" })
        {
            foreach (var dark in new[] { false, true })
            {
                foreach (var wide in new[] { true, false })
                {
                    data.Add(card, card, dark, wide);
                }
            }
        }
        return data;
    }

    internal static PeekView PeekOf(string kind)
    {
        PeekRow Row(PeekState s, string what, string status) => new(s, "SE1", what, status, null);
        return kind switch
        {
            "peek-empty" => new PeekView(1, 0, []),
            "peek-many" => new PeekView(3, 14,
            [
                Row(PeekState.Asking, "DSN-2 designer", "asks you"),
                Row(PeekState.Asking, "flight 42 leg 3", "asks you"),
                .. Enumerable.Range(0, 6).Select(i => Row(PeekState.Working, $"flight {40 + i} leg {i}", $"working {i + 1} min")),
                .. Enumerable.Range(0, 6).Select(i => Row(PeekState.Idle, $"flight {20 + i}", "idle")),
            ]),
            _ => new PeekView(3, 3,
            [
                Row(PeekState.Asking, "DE1 designer of the desktop cat buddy asks you about " + LongWord, "asks you"),
                Row(PeekState.Working, "review of PR #1351 in SharpAstro/pilot for the desktop cat buddy flight " + LongWord, "working 12 h 30 min"),
                Row(PeekState.Idle, "flight 40", "idle"),
            ]),
        };
    }

    private sealed class NullNode : IBuddyNode
    {
        public ChatPage? Page { get; set; }

        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult(Page);
    }

    private sealed class NullGui : IGuiHandOff
    {
        public bool Open(string link) => true;
    }

    private static readonly string LongMarkdown = "**Fleet state:** *three* flights fly, one waits on you.\n\n"
        + string.Join("\n", Enumerable.Range(1, 8).Select(i => $"- flight {40 + i} leg {i} is flying; run `pilot status {40 + i}` to see it"))
        + "\n\n" + string.Join("\n\n", Enumerable.Range(1, 6).Select(i => $"Paragraph {i}: the watchtower looked at the cards and the jobs and found nothing that needs you, except [the weather page](https://example.com/weather/{i}). " + LongWord))
        + "\n\n1. first review\n2. second review\n3. third review";

    internal static BuddyChat ChatOf(string kind)
    {
        ChatAsk Ask(string[] options) => new()
        {
            Id = "r", Tool = "AskUserQuestion", Summary = "q",
            Questions = [new ChatAskQuestion { Question = "Publish v3 of Desktop cat buddy, or change the bubble first? " + LongWord, Options = [.. options.Select(o => new ChatAskOption { Label = o })] }],
        };
        var node = new NullNode();
        string? down = null;
        string? notice = null;
        var typed = string.Empty;
        switch (kind)
        {
            case "chat-ask":
                node.Page = new ChatPage { Entries = [], Total = 0, Asks = [Ask(["Publish", "Change the bubble first", "Neither, ask me again tomorrow about " + LongWord])] };
                break;
            case "chat-prompt" or "chat-prompt-long":
                node.Page = new ChatPage { Entries = [], Total = 0, Asks = [AllowRuleWords.Ask(kind == "chat-prompt" ? "short" : "long-main", "p", DateTimeOffset.UnixEpoch)] };
                break;
            case "chat-answer":
                node.Page = new ChatPage
                {
                    Entries = [new TranscriptEntry { Index = 1, Kind = TranscriptKind.Assistant, Text = string.Join(' ', Enumerable.Repeat("Three flights are flying and one waits on you.", 30)) + " " + LongWord }],
                    Total = 2,
                };
                break;
            case "chat-markdown":
                node.Page = new ChatPage
                {
                    Entries = [new TranscriptEntry { Index = 1, Kind = TranscriptKind.Assistant, Text = "**Weather page:** two flights *wait* on you, run `pilot status`.\n\n- flight 42 waits on a review\n- flight 7 is flying\n\nSee [the weather page](https://example.com/weather)." }],
                    Total = 2,
                };
                break;
            case "chat-long-scrolled":
                node.Page = new ChatPage
                {
                    Entries =
                    [
                        new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = "Give me the state of every flight and say what waits on me." },
                        new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = LongMarkdown },
                    ],
                    Total = 1,
                };
                break;
            case "chat-down":
                down = "The watchtower has not been running since 12:47 (pilot was updated or restarted); a reboot was asked for, and the node starts it once that is done or cancelled.";
                break;
            case "chat-down-starts":
                notice = "The watchtower has not been running since 12:47 (pilot was updated or restarted); the node starts it at 15:00; a message from the person starts it at once.";
                break;
            case "chat-down-answer":
                // It ended in the middle of a long answer: the node's longest words, over the input.
                node.Page = new ChatPage
                {
                    Entries =
                    [
                        new TranscriptEntry { Index = 1, Kind = TranscriptKind.User, Text = "Give me the state of every flight and say what waits on me." },
                        new TranscriptEntry { Index = 2, Kind = TranscriptKind.Assistant, Text = LongMarkdown },
                    ],
                    Total = 1,
                };
                notice = ChatStandingRoomTests.Longest;
                break;
            case "chat-typing":
                typed = string.Join(' ', Enumerable.Repeat("how is flight 42 doing and is CI green on all of its pull requests", 3));
                break;
        }
        var chat = new BuddyChat(node, new NullGui(), () => down) { NoticeFrom = () => notice };
        chat.RefreshAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (kind is "chat-answer" or "chat-markdown" or "chat-long-scrolled" or "chat-down-answer")
        {
            // The answer is what came after the send: take the baseline as before it.
            typeof(BuddyChat).GetField("_fromIndex", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).ShouldNotBeNull().SetValue(chat, 1);
        }
        chat.Type(typed);
        return chat;
    }

    internal static BuddyCard Build<TSurface>(Pen<TSurface> pen, string kind) => kind switch
    {
        "settings" => SettingsCard.Build(pen, new BuddySettings { WakeAsk = false, Corner = 1 }),
        var k when k.StartsWith("peek", StringComparison.Ordinal) => PeekCard.Build(pen, PeekOf(k)),
        "chat-long-scrolled" => ChatCard.Build(pen, ChatOf("chat-long-scrolled"), LongScrollTop),
        var k => ChatCard.Build(pen, ChatOf(k)),
    };

    // The first line shown of the long answer in the scrolled capture: part way, not the bottom and not the top.
    private const int LongScrollTop = 9;

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheCardDrawsInsideTheScreenAboveTheCatWithNoTextOverTextAndNothingCutSilently(string kind, string _, bool dark, bool wide)
    {
        var (width, height) = wide ? (1280, 720) : (480, 720);
        var palette = BuddyPalette.For(dark);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var model = new BuddyModel(TimeProvider.System);
        var layout = BuddyScene.Draw(renderer, Font, palette, BuddyScene.ViewOf(model), paintDesktop: true);

        var measure = new Pen<RgbaImage>(renderer, Font, 0, 0, 1f);
        var card = Build(measure, kind);
        var (x, y) = card.PlaceAboveCat(renderer, layout.CatY);
        card.Draw(new Pen<RgbaImage>(renderer, Font, x, y, 1f), palette);
        Save($"{kind}-{(dark ? "dark" : "light")}-{width}", renderer, width, height);

        x.ShouldBeGreaterThanOrEqualTo(0);
        y.ShouldBeGreaterThanOrEqualTo(0, "even the tallest card has its top on the screen");
        (y + card.Height).ShouldBeLessThanOrEqualTo(layout.CatY);

        // Every line inside the card and no two over each other.
        card.Lines.ShouldAllBe(l => l.X >= 0 && l.X + l.Width <= card.Width + 0.5f && l.Y >= 0 && l.Y + l.Height <= card.Height);
        Overlaps(card.Lines).ShouldBeEmpty();
        card.Hits.ShouldAllBe(h => h.Width > 0 && h.Height > 0);

        // A line as wide as its room, or ended in an ellipsis; a card with an ellipsis keeps the whole text for the hover.
        foreach (var line in card.Lines)
        {
            measure.Measure(line.Text, line.Size).Width.ShouldBeLessThanOrEqualTo(line.Width + 0.5f, line.Text);
        }
        if (kind is "peek-long" or "chat-ask" or "chat-prompt-long" or "chat-typing")
        {
            card.Lines.ShouldContain(l => l.Text.Contains(TextWrap.Ellipsis));
            card.Tooltips.ShouldNotBeEmpty("the whole text of what ended in an ellipsis");
        }
        else
        {
            card.Tooltips.ShouldBeEmpty();
        }
    }

    public static TheoryData<string, bool, float> LongCases()
    {
        var data = new TheoryData<string, bool, float>();
        foreach (var kind in new[] { "chat-markdown", "chat-long-scrolled" })
        {
            foreach (var dark in new[] { false, true })
            {
                foreach (var cat in new[] { 1f, 1.5f })
                {
                    data.Add(kind, dark, cat);
                }
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(LongCases))]
    public void TheMarkdownAndTheScrolledLongAnswerFitTheWindowAtTheDefaultAndTheLargeCat(string kind, bool dark, float catSize)
    {
        var (winW, winH) = BuddyWindowSize.Measure(Font, catSize);
        var palette = BuddyPalette.For(dark);
        using var renderer = new RgbaImageRenderer((uint)winW, (uint)winH);
        var model = new BuddyModel(TimeProvider.System);
        var measure = new Pen<RgbaImage>(renderer, Font, 0, 0, 1f);
        var layout = BuddyScene.Draw(renderer, Font, palette, BuddyScene.ViewOf(model), 1f, true, 0, pen => Build(pen, kind), catSize);
        Save($"{kind}-{(dark ? "dark" : "light")}-cat{catSize:0.0}", renderer, (int)winW, (int)winH);

        var card = layout.Card.ShouldNotBeNull();
        layout.CardX.ShouldBeGreaterThanOrEqualTo(0);
        layout.CardY.ShouldBeGreaterThanOrEqualTo(0, "the tallest chat still fits the window above the cat");
        (layout.CardX + card.Width).ShouldBeLessThanOrEqualTo(winW);
        (layout.CardY + card.Height).ShouldBeLessThanOrEqualTo(layout.CatY);
        card.Lines.ShouldAllBe(l => l.X >= 0 && l.X + l.Width <= card.Width + 0.5f && l.Y >= 0 && l.Y + l.Height <= card.Height);
        Overlaps(card.Lines).ShouldBeEmpty();
        card.Tooltips.ShouldBeEmpty("an answer that is not cut has no ellipsis to explain");
        if (kind == "chat-long-scrolled")
        {
            var chat = card.ShouldBeOfType<ChatCard>();
            chat.TopRow.ShouldBe(LongScrollTop);
            chat.FollowTop.ShouldBeGreaterThan(LongScrollTop);
            chat.Items.ShouldContain(i => i.Kind == CardItemKind.ScrollThumb);
        }
    }

    [Fact]
    public void ThePeekDrawsTenRowsAndSaysHowManyMoreAreInTheGui()
    {
        using var renderer = new RgbaImageRenderer(400, 400);
        var card = PeekCard.Build(new Pen<RgbaImage>(renderer, Font, 0, 0, 1f), PeekOf("peek-many"));
        card.Hits.Count(h => h.Id.StartsWith("row:", StringComparison.Ordinal)).ShouldBe(PeekCard.MaxRows);
        card.Lines.ShouldContain(l => l.Text == "+ 4 more in the GUI");
        card.Lines.First().Text.ShouldBe("Watchtower · 3 nodes · 14 sessions");
    }

    [Fact]
    public void APressOnARowIsTheRowsHitAndTheSettingsHitsTurnIntoSettings()
    {
        using var renderer = new RgbaImageRenderer(400, 700);
        var pen = new Pen<RgbaImage>(renderer, Font, 0, 0, 1f);
        var peek = PeekCard.Build(pen, PeekOf("peek-many"));
        var second = peek.Hits.Single(h => h.Id == "row:1");
        peek.HitAt(second.X + 5, second.Y + 5).ShouldNotBeNull().Id.ShouldBe("row:1");

        var card = SettingsCard.Build(pen, new BuddySettings());
        card.Hits.Select(h => h.Id).ShouldBe(["wakeAsk", "wakeMerged", "wakeFailed", "placement:0", "placement:1", "corner:0", "corner:1", "corner:2", "size:0", "size:1", "size:2", "longSleep", "clickThrough", "remote", "snooze", "done"]);
        var now = new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero);
        SettingsCard.Press(new BuddySettings(), "wakeFailed", now, TimeZoneInfo.Utc).ShouldNotBeNull().WakesForFailed.ShouldBeFalse();
        SettingsCard.Press(new BuddySettings(), "corner:2", now, TimeZoneInfo.Utc).ShouldNotBeNull().CornerIndex.ShouldBe(2);
        SettingsCard.Press(new BuddySettings(), "clickThrough", now, TimeZoneInfo.Utc).ShouldNotBeNull().ClicksPassThrough.ShouldBeTrue();
        var snoozed = SettingsCard.Press(new BuddySettings(), "snooze", now, TimeZoneInfo.Utc).ShouldNotBeNull();
        snoozed.IsSnoozed(now).ShouldBeTrue();
        snoozed.IsSnoozed(now.AddHours(1)).ShouldBeFalse();
        SettingsCard.Press(new BuddySettings(), "done", now, TimeZoneInfo.Utc).ShouldBeNull();
        SettingsCard.Press(new BuddySettings(), "cats", now, TimeZoneInfo.Utc).ShouldBeNull("the Other cats link is gone, so its hit is not one");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCardTextColourReadsOnThePanelAndTheNewGreenAsAnIcon(bool dark)
    {
        var p = BuddyPalette.For(dark);
        foreach (var (name, color) in new[] { ("header", p.HeaderText), ("body", p.BodyText), ("muted", p.MutedText), ("warn", p.Amber), ("bad", p.Red), ("accent", p.Accent), ("emphasis", p.EmphasisText), ("code", p.CodeText) })
        {
            BuddyContrast.Ratio(color, p.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Text, name + " on the panel");
        }
        BuddyContrast.Ratio(p.ButtonText, p.ButtonBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Text, "text in a control");
        BuddyContrast.Ratio(p.MutedText, p.ButtonBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Text, "the input's placeholder and reason");
        BuddyContrast.Ratio(p.Green, p.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Edge, "an icon");
        BuddyContrast.Ratio(p.CardBorder, p.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Edge, "a control's edge");
        BuddyContrast.Ratio(p.Accent, p.ButtonBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Edge, "the chosen segment's edge");
        BuddyContrast.Ratio(p.Accent, p.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Edge, "the underline of a hovered card id");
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

    private static void Save(string name, RgbaImageRenderer renderer, int width, int height)
    {
        Directory.CreateDirectory(OutFolder);
        var path = Path.Combine(OutFolder, name + ".png");
        File.WriteAllBytes(path, PngWriter.Encode(renderer.Surface.Pixels, width, height));
        global::System.Console.WriteLine($"buddy capture: {path}");
    }
}
