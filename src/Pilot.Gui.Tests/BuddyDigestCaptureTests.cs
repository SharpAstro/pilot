using System.Diagnostics;
using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The "While you were away" digest (#1846) drawn on the CPU, bright and dark, with one item, many (past the rows shown) and very long titles: the card inside
/// the screen above the cat, no text over text, cut text ended in an ellipsis with the whole in the tooltips, every colour readable on what it is drawn on. The
/// PNGs go to the job's artifacts folder (PILOT_JOB_ARTIFACTS) or the temp folder, never into the plane. The desk tests drive a press and the cursor on fakes.
/// </summary>
public sealed class BuddyDigestCaptureTests
{
    private static readonly string OutFolder = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-buddy-captures");

    private static string Font => SessionsCapture.FontPath;

    private const string LongWord = "Pilot.Gui.Tests.BuddyCatCaptureTests.SomeVeryLongTestNameThatHasNoSpacesAtAllAndWouldRunOutOfTheCard";

    internal static BuddyDigest DigestOf(string kind) => kind switch
    {
        "one" => new BuddyDigest([new BuddyNotice("card:a", NoticeKind.Ask, "DSN-2 designer asks you", "SE1 · flight PIL1846 leg 2")]),
        "many" => new BuddyDigest(
        [
            new BuddyNotice("card:f1", NoticeKind.Trouble, "CI failed on PR #1851", "SharpAstro/pilot"),
            .. Enumerable.Range(0, 3).Select(i => new BuddyNotice($"card:a{i}", NoticeKind.Ask, $"Session {i} asks you", $"flight PIL18{i}")),
            .. Enumerable.Range(0, 5).Select(i => new BuddyNotice($"flight:F{i}", NoticeKind.GoodNews, $"Flight PIL19{i} landed", "SharpAstro/pilot")),
        ]),
        _ => new BuddyDigest(
        [
            new BuddyNotice("card:f1", NoticeKind.Trouble, "CI failed: " + LongWord + " and then some more words of the very long title", "SharpAstro/pilot flight " + LongWord),
            new BuddyNotice("say:1", NoticeKind.Ask, "The watchtower says: " + LongWord, "watchtower"),
            new BuddyNotice("flight:F1", NoticeKind.GoodNews, "Flight F1 landed", string.Empty),
        ]),
    };

    public static TheoryData<string, bool, bool> Cases()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var kind in new[] { "one", "many", "long" })
        {
            foreach (var dark in new[] { false, true })
            {
                foreach (var wide in new[] { true, false })
                {
                    data.Add(kind, dark, wide);
                }
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheDigestDrawsInsideTheScreenAboveTheCatWithNoTextOverTextAndNothingCutSilently(string kind, bool dark, bool wide)
    {
        var (width, height) = wide ? (1280, 720) : (480, 720);
        var palette = BuddyPalette.For(dark);
        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var layout = BuddyScene.Draw(renderer, Font, palette, BuddyScene.ViewOf(new BuddyModel(TimeProvider.System)), paintDesktop: true);

        var measure = new Pen<RgbaImage>(renderer, Font, 0, 0, 1f);
        var timer = Stopwatch.StartNew();
        var card = DigestCard.Build(measure, DigestOf(kind));
        var (x, y) = card.PlaceAboveCat(renderer, layout.CatY);
        card.Draw(new Pen<RgbaImage>(renderer, Font, x, y, 1f), palette);
        timer.Stop();
        if (kind == "many" && wide)
        {
            var drawLine = $"digest cpu draw ({(dark ? "dark" : "bright")}, many items): {timer.Elapsed.TotalMilliseconds:0.0} ms";
            TestContext.Current.TestOutputHelper?.WriteLine(drawLine);
            // The console logger shows no output of a passing test, so the line is also a file in the job's artifacts (outside the plane).
            Directory.CreateDirectory(OutFolder);
            File.AppendAllText(Path.Combine(OutFolder, "digest-draw-time.txt"), drawLine + "\n");
        }
        Save($"digest-{kind}-{(dark ? "dark" : "light")}-{width}", renderer, width, height);

        x.ShouldBeGreaterThanOrEqualTo(0);
        y.ShouldBeGreaterThanOrEqualTo(0);
        (y + card.Height).ShouldBeLessThanOrEqualTo(layout.CatY);
        card.Lines.ShouldAllBe(l => l.X >= 0 && l.X + l.Width <= card.Width + 0.5f && l.Y >= 0 && l.Y + l.Height <= card.Height);
        Overlaps(card.Lines).ShouldBeEmpty();
        foreach (var line in card.Lines)
        {
            measure.Measure(line.Text, line.Size).Width.ShouldBeLessThanOrEqualTo(line.Width + 0.5f, line.Text);
        }
        card.Lines.First().Text.ShouldBe("While you were away");
        card.Hits.Select(h => h.Id).ShouldContain(DigestCard.LaterId);
        card.Hits.Count(h => h.Id.StartsWith("row:", StringComparison.Ordinal)).ShouldBe(Math.Min(DigestCard.MaxRows, DigestOf(kind).Items.Count));

        if (kind == "long")
        {
            card.Lines.ShouldContain(l => l.Text.Contains(TextWrap.Ellipsis));
            card.Tooltips.Values.ShouldContain(t => t.Contains(LongWord), "the whole text of what ended in an ellipsis");
        }
        else
        {
            card.Tooltips.ShouldNotContain(t => t.Key.StartsWith("row:", StringComparison.Ordinal));
        }
        if (kind == "many")
        {
            card.Lines.ShouldContain(l => l.Text == "+ 3 more in the GUI");
        }
        card.Lines.Skip(1).First().Text.ShouldBe(DigestOf(kind).Summary, "the card reads the model's one wording of the counts");
    }

    [Fact]
    public void TheCountsAreInWordsFailuresFirstAndAZeroCountIsLeftOut()
    {
        DigestOf("many").Summary.ShouldBe("1 failed · 3 asks for you · 5 merged or landed");
        DigestOf("one").Summary.ShouldBe("1 ask for you");
        static BuddyNotice Of(NoticeKind kind, int i) => new($"n:{kind}:{i}", kind, "t", "b");
        new BuddyDigest([Of(NoticeKind.Trouble, 0), Of(NoticeKind.Ask, 0), Of(NoticeKind.GoodNews, 0)]).Summary
            .ShouldBe("1 failed · 1 ask for you · 1 merged or landed");
        new BuddyDigest([Of(NoticeKind.Trouble, 0), Of(NoticeKind.Trouble, 1), Of(NoticeKind.Ask, 0), Of(NoticeKind.Ask, 1), Of(NoticeKind.GoodNews, 0), Of(NoticeKind.GoodNews, 1)]).Summary
            .ShouldBe("2 failed · 2 asks for you · 2 merged or landed");
        new BuddyDigest([Of(NoticeKind.GoodNews, 0)]).Summary.ShouldBe("1 merged or landed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryColourTheDigestDrawsReadsOnWhatItIsDrawnOn(bool dark)
    {
        var p = BuddyPalette.For(dark);
        foreach (var (name, color) in new[] { ("header", p.HeaderText), ("body", p.BodyText), ("muted", p.MutedText) })
        {
            BuddyContrast.Ratio(color, p.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Text, name + " on the panel");
        }
        BuddyContrast.Ratio(p.ButtonText, p.ButtonBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Text, "Later on its button");
        foreach (var (name, color) in new[] { ("red icon and edge", p.Red), ("amber icon and edge", p.Amber), ("green icon", p.Green), ("the rule and button edge", p.CardBorder) })
        {
            BuddyContrast.Ratio(color, p.PanelBg).ShouldBeGreaterThanOrEqualTo(BuddyContrast.Edge, name);
        }
    }

    [Fact]
    public void TheBorderAndHeaderIconAreThoseOfTheMostSeriousItemAndEachRowHasAnIconOfItsKind()
    {
        using var renderer = new RgbaImageRenderer(400, 700);
        var pen = new Pen<RgbaImage>(renderer, Font, 0, 0, 1f);
        var many = DigestCard.Build(pen, DigestOf("many"));
        many.Items.First(i => i.Kind is CardItemKind.ErrorIcon or CardItemKind.WarnIcon or CardItemKind.OkIcon).Kind.ShouldBe(CardItemKind.ErrorIcon);
        many.Items.Count(i => i.Kind == CardItemKind.ErrorIcon).ShouldBe(2, "the header's and the failure's row");
        many.Items.ShouldContain(i => i.Kind == CardItemKind.WarnIcon);
        many.Items.ShouldContain(i => i.Kind == CardItemKind.OkIcon);
        DigestCard.Build(pen, DigestOf("one")).Items.First(i => i.Kind is CardItemKind.ErrorIcon or CardItemKind.WarnIcon or CardItemKind.OkIcon).Kind.ShouldBe(CardItemKind.WarnIcon);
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
        TestContext.Current.TestOutputHelper?.WriteLine($"buddy capture: {path}");
    }

    // ---- the desk: a press and the cursor, on fakes ----

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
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

    private sealed class RecordingGui : IGuiHandOff
    {
        public TaskCompletionSource<string> Link { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Open(string link) => Link.TrySetResult(link);
    }

    private sealed class Rig
    {
        public Rig()
        {
            var clock = new Clock();
            Model = new BuddyModel(clock);
            Feed = new BuddyFeed(Model, clock, () => new BuddySettings()) { NodeName = "SE1" };
            Gui = new RecordingGui();
            var chat = new BuddyChat(new NullNode(), Gui, () => null);
            Desk = new BuddyDesk(Model, Feed, chat, Gui, new FakeWindow(), () => new BuddySettings(), _ => { }, clock, TimeZoneInfo.Utc, new object(), () => { }, null, _ => true);
        }

        public BuddyModel Model { get; }

        public BuddyFeed Feed { get; }

        public RecordingGui Gui { get; }

        public BuddyDesk Desk { get; }

        public void Show(params BuddyNotice[] items)
        {
            // The digest is made by the model on the person's return; the items are what it held.
            Model.SetAway(true);
            foreach (var item in items)
            {
                Model.Tell(item);
            }
            Model.SetAway(false);
            Model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
            Draw();
        }

        public SceneLayout Layout() => Desk.Geometry.ShouldNotBeNull().Layout;

        public SceneLayout Draw()
        {
            using var renderer = new RgbaImageRenderer(480, 900);
            var layout = BuddyScene.Draw(renderer, Font, BuddyPalette.For(false), BuddyScene.ViewOf(Model), 1f, false, 0, Desk.CardFactory<RgbaImage>());
            Desk.Geometry = new BuddyGeometry(layout);
            return layout;
        }

        public (float X, float Y) Inside(string id)
        {
            var layout = Desk.Geometry.ShouldNotBeNull().Layout;
            var hit = layout.Card.ShouldBeOfType<DigestCard>().Hits.Single(h => h.Id == id);
            return (layout.CardX + hit.X + 4, layout.CardY + hit.Y + 4);
        }

        public void Click((float X, float Y) at)
        {
            Desk.ButtonDown(1, at.X, at.Y);
            Desk.ButtonUp(1, at.X, at.Y);
        }
    }

    private sealed class NullNode : IBuddyNode
    {
        public Task<string?> SayAsync(string text, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AskAsync(string question, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> ChatNowAsync(string sendId, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<string?> AnswerAskAsync(string requestId, string decision, string? words, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

        public Task<ChatPage?> GetChatAsync(int after, CancellationToken cancellationToken) => Task.FromResult<ChatPage?>(null);
    }

    [Fact]
    public async Task APressOnACardItemHandsTheGuiItsCardLinkAndTheDeskDrawsTheDigestAsACard()
    {
        var rig = new Rig();
        rig.Show(new BuddyNotice("card:abc", NoticeKind.Trouble, "CI failed", "pilot"), new BuddyNotice("flight:PIL1", NoticeKind.GoodNews, "Landed", "pilot"));
        rig.Desk.Geometry.ShouldNotBeNull().Layout.Card.ShouldBeOfType<DigestCard>();

        rig.Click(rig.Inside("row:0"));

        var link = await rig.Gui.Link.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        link.ShouldBe(BuddyFeed.CardLink("abc"));
    }

    [Fact]
    public async Task APressOnALandedItemHandsTheGuiItsFlight()
    {
        var rig = new Rig();
        rig.Show(new BuddyNotice("flight:PIL1", NoticeKind.GoodNews, "Landed", "pilot"));

        rig.Click(rig.Inside("row:0"));

        var link = await rig.Gui.Link.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        link.ShouldBe(rig.Feed.DigestLink(rig.Model.Digest.ShouldNotBeNull().Items[0]));
        link.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public void APressOnASayItemOpensTheChat()
    {
        var rig = new Rig();
        rig.Show(new BuddyNotice("say:1", NoticeKind.Ask, "Look at this", "watchtower"));

        rig.Click(rig.Inside("row:0"));

        rig.Desk.Card.ShouldBe(DeskCard.Chat);
    }

    [Fact]
    public void TheLaterButtonEndsTheDigest()
    {
        var rig = new Rig();
        rig.Show(new BuddyNotice("card:abc", NoticeKind.Ask, "Asks", "pilot"));
        var before = rig.Desk.Version;

        rig.Click(rig.Inside(DigestCard.LaterId));

        rig.Model.Digest.ShouldBeNull();
        rig.Model.Current.ShouldBeNull();
        rig.Desk.Version.ShouldBeGreaterThan(before);
        rig.Draw().Card.ShouldBeNull();
    }

    [Fact]
    public void TheCursorIsTheHandOverAnItemAndOverLaterAndTheContentKeyFollowsTheItems()
    {
        var rig = new Rig();
        rig.Show(new BuddyNotice("card:a", NoticeKind.Ask, "A", "x"), new BuddyNotice("card:b", NoticeKind.Ask, "B", "y"));
        var key = rig.Desk.ContentKey();
        key.ShouldStartWith("digest|");

        var (rx, ry) = rig.Inside("row:1");
        rig.Desk.PointerMoved(rx, ry);
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Hand);
        var (lx, ly) = rig.Inside(DigestCard.LaterId);
        rig.Desk.PointerMoved(lx, ly);
        rig.Desk.Cursor.ShouldBe(BuddyCursor.Hand);

        rig.Model.Clear("card:a");
        rig.Desk.ContentKey().ShouldNotBe(key, "an item leaving repaints the digest");
    }

    [Fact]
    public void HoveringACutDigestRowDrawsItsWholeTextAsATipAndTheContentKeyFollowsTheHover()
    {
        var rig = new Rig();
        rig.Show(new BuddyNotice("card:f1", NoticeKind.Trouble, "CI failed: " + LongWord + " and then some more words of the very long title", "SE1"));
        rig.Layout().Card.ShouldBeOfType<DigestCard>().Tooltips.ShouldContainKey("row:0");
        var before = rig.Desk.ContentKey();
        var plain = rig.Layout().Card.ShouldBeOfType<DigestCard>().Items.Count(i => i.Kind == CardItemKind.TipBox);
        plain.ShouldBe(0);

        var (x, y) = rig.Inside("row:0");
        rig.Desk.PointerMoved(x, y);
        rig.Desk.HoveredHit.ShouldBe("row:0");
        rig.Desk.ContentKey().ShouldNotBe(before, "a hover repaints the digest");
        var card = rig.Draw().Card.ShouldBeOfType<DigestCard>();

        card.Items.Count(i => i.Kind == CardItemKind.TipBox).ShouldBe(1);
        card.Items.ShouldContain(i => i.Kind == CardItemKind.RowHover);
        card.Items.Where(i => i.Kind == CardItemKind.Text).Select(i => i.Text).Any(t => t is not null && t.Contains("CI failed")).ShouldBeTrue();

        rig.Desk.PointerLeft();
        rig.Desk.HoveredHit.ShouldBeNull();
    }
}
