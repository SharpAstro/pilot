using System.Diagnostics;
using DIR.Lib;
using Pilot.Buddy;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;


namespace Pilot.Gui.Tests;

/// <summary>
/// Every card and bubble of the desktop cat at Windows' text size 1.0 and 2.25, bright and dark, at the default and the largest cat, drawn through
/// <see cref="BuddyScene.Draw"/> in the window <see cref="BuddyWindowSize.Measure"/> gives for that scale: no text over text, every line inside its card or bubble,
/// an over-long line ended in an ellipsis with the whole text in the tooltip, the box inside the window above the cat, and a hit found where it is drawn.
/// The PNGs (card-scale-palette-cat) go under pilot-buddy-captures/text-scale in PILOT_JOB_ARTIFACTS or the temp folder, never into the plane.
/// </summary>
public sealed class BuddyTextScaleCaptureTests(ITestOutputHelper output)
{
    private static readonly string OutFolder = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-buddy-captures", "text-scale");

    private static string Font => SessionsCapture.FontPath;

    private const float Big = 2.25f;

    private static readonly string[] Cards =
    [
        "peek-empty", "peek-many", "peek-long", "settings", "chat-idle", "chat-ask", "chat-prompt", "chat-prompt-long", "chat-answer", "chat-markdown",
        "chat-long-scrolled", "chat-down", "chat-down-starts", "chat-down-answer", "chat-typing", "hover", "hover-long", "digest-one", "digest-many", "digest-long",
    ];

    // The bubbles: the ask, the trouble, good news and the hover summary, short and long.
    private static readonly string[] Bubbles = ["attention-short", "attention-long", "trouble-short", "trouble-long", "good-news-short", "good-news-long", "asleep-short", "asleep-long"];

    private static readonly string[] CardsLong = ["peek-long", "chat-ask", "chat-prompt-long", "chat-typing", "hover-long", "digest-long"];

    public static TheoryData<string, float, bool, bool> Cases()
    {
        var data = new TheoryData<string, float, bool, bool>();
        foreach (var name in Cards.Concat(Bubbles))
        {
            foreach (var scale in new[] { 1f, Big })
            {
                foreach (var dark in new[] { false, true })
                {
                    foreach (var largestCat in new[] { false, true })
                    {
                        data.Add(name, scale, dark, largestCat);
                    }
                }
            }
        }
        return data;
    }

    private static BuddyCard CardOf<TSurface>(Pen<TSurface> pen, string name)
    {
        if (name.StartsWith("hover", StringComparison.Ordinal))
        {
            var isLong = name == "hover-long";
            var rows = Enumerable.Range(0, isLong ? 8 : 2).Select(i => new HoverRow(
                isLong ? "CI failed on the parser leg and the watchtower asks you " + BuddyPeekSettingsCaptureTests.LongWord : "flight/PIL1377/watchdog",
                isLong ? "flight DIR330 leg " + BuddyPeekSettingsCaptureTests.LongWord : "SE1", $"since {i + 1} min", null)).ToList();
            return HoverCard.Build(pen, new HoverView(isLong ? "9 need you " + BuddyPeekSettingsCaptureTests.LongWord : "2 need you", "12 sessions working on 3 nodes.", rows));
        }
        if (name.StartsWith("digest-", StringComparison.Ordinal))
        {
            return DigestCard.Build(pen, BuddyDigestCaptureTests.DigestOf(name["digest-".Length..]), "row:0");
        }
        return BuddyPeekSettingsCaptureTests.Build(pen, name);
    }

    private static float CatSize(bool largest) => largest ? BuddySettings.SizeScales.Max() : 1f;

    private static (float W, float H) WindowFor(float catSize, float textScale)
    {
        var (w, h) = BuddyWindowSize.Measure(Font, catSize, textScale);
        return (MathF.Ceiling(w), MathF.Ceiling(h));
    }

    private static SceneLayout DrawScene(RgbaImageRenderer renderer, string name, BuddyPalette palette, float catSize, float textScale)
    {
        if (Cards.Contains(name))
        {
            return BuddyScene.Draw(renderer, Font, palette, BuddyScene.ViewOf(new BuddyModel(TimeProvider.System)), 1f, true, 0, pen => CardOf(pen, name), catSize, textScale);
        }
        var parts = name.Split('-');
        var isLong = parts[^1] == "long";
        var screen = string.Join('-', parts[..^1]);
        return BuddyScene.Draw(renderer, Font, palette, BuddyCatCaptureTests.ViewOf(screen, isLong), 1f, true, 0, null, catSize, textScale);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void TheCardOrBubbleDrawsWholeInTheMeasuredWindowAtTheTextScale(string name, float textScale, bool dark, bool largestCat)
    {
        var catSize = CatSize(largestCat);
        var palette = BuddyPalette.For(dark);
        var (winW, winH) = WindowFor(catSize, textScale);
        using var renderer = new RgbaImageRenderer((uint)winW, (uint)winH);
        var layout = DrawScene(renderer, name, palette, catSize, textScale);
        Directory.CreateDirectory(OutFolder);
        var path = Path.Combine(OutFolder, $"{name}-{textScale:0.##}-{(dark ? "dark" : "light")}-cat{catSize:0.0}.png");
        File.WriteAllBytes(path, PngWriter.Encode(renderer.Surface.Pixels, (int)winW, (int)winH));
        output.WriteLine($"buddy text-scale capture: {path}");

        layout.TextScale.ShouldBe(textScale);
        layout.CardScale.ShouldBe(layout.Scale * textScale);
        var cs = layout.CardScale;
        var isBubble = Bubbles.Contains(name);
        var (boxX, boxY, boxW, boxH, lines, tooltips) = isBubble
            ? Box(layout.Bubble.ShouldNotBeNull(), layout)
            : Box(layout.Card.ShouldNotBeNull(), layout);

        // The box is inside the window and above the cat.
        boxX.ShouldBeGreaterThanOrEqualTo(0);
        boxY.ShouldBeGreaterThanOrEqualTo(0, "the tallest card still has its top on the window");
        (boxX + boxW).ShouldBeLessThanOrEqualTo(winW + 0.5f);
        (boxY + boxH).ShouldBeLessThanOrEqualTo(layout.CatY + 0.5f);

        // Every line inside its box, no text over text, and a line is as wide as its room or ended in an ellipsis.
        var designW = boxW / cs;
        var designH = boxH / cs;
        lines.ShouldAllBe(l => l.X >= 0 && l.X + l.Width <= designW + 0.5f && l.Y >= 0 && l.Y + l.Height <= designH + 0.5f);
        Overlaps(lines).ShouldBeEmpty();
        using var measurer = new RgbaImageRenderer(4, 4);
        var pen = new Pen<RgbaImage>(measurer, Font, 0, 0, cs);
        foreach (var line in lines)
        {
            pen.Measure(line.Text, line.Size).Width.ShouldBeLessThanOrEqualTo(line.Width + 0.5f, line.Text);
        }
        var isLong = isBubble ? name.EndsWith("-long", StringComparison.Ordinal) && !name.StartsWith("asleep", StringComparison.Ordinal) : CardsLong.Contains(name);
        if (isLong)
        {
            lines.ShouldContain(l => l.Text.Contains(TextWrap.Ellipsis), "an over-long text ends in an ellipsis");
            tooltips.ShouldBeTrue("with the whole text in the tooltip");
        }
        else if (!isBubble)
        {
            tooltips.ShouldBeFalse("a card that is not cut has no ellipsis to explain");
        }

        // The size follows the text scale: the same box at 1.0 is 1/scale as wide in device pixels.
        using var small = new RgbaImageRenderer((uint)WindowFor(catSize, 1f).W, (uint)WindowFor(catSize, 1f).H);
        var layout1 = DrawScene(small, name, palette, catSize, 1f);
        var width1 = isBubble ? layout1.Bubble.ShouldNotBeNull().Width * layout1.CardScale : layout1.Card.ShouldNotBeNull().Width * layout1.CardScale;
        boxW.ShouldBe(width1 * textScale, 2.5f * textScale, "the card's width grows by the text scale");

        // A hit found where it is drawn, through the geometry the window uses.
        var geometry = new BuddyGeometry(layout);
        if (isBubble)
        {
            var bubble = layout.Bubble.ShouldNotBeNull();
            foreach (var button in bubble.Buttons)
            {
                var at = geometry.At(boxX + (button.X + button.Width / 2) * cs, boxY + (button.Y + button.Height / 2) * cs, false);
                at.Kind.ShouldBe(TargetKind.BubbleButton);
                at.Id.ShouldBe(button.Label);
            }
        }
        else
        {
            var card = layout.Card.ShouldNotBeNull();
            foreach (var hit in card.Hits.Take(40))
            {
                var (cx, cy) = (hit.X + hit.Width / 2, hit.Y + hit.Height / 2);
                var expected = card.HitAt(cx, cy).ShouldNotBeNull();
                var at = geometry.At(boxX + cx * cs, boxY + cy * cs, false);
                at.Kind.ShouldBe(TargetKind.CardHit, $"{hit.Id} at the text scale {textScale}");
                at.Id.ShouldBe(expected.Id);
            }
        }
        // The cat itself is not grown by the text scale.
        geometry.CatBody.W.ShouldBe(GrumpCat.Width * layout.CatDevice, 0.01f);
        layout.CatDevice.ShouldBe(layout.Scale * catSize, 0.001f);
    }

    private static (float X, float Y, float W, float H, IReadOnlyList<CardLine> Lines, bool Tooltips) Box(BuddyCard card, SceneLayout layout)
        => (layout.CardX, layout.CardY, card.Width * layout.CardScale, card.Height * layout.CardScale, card.Lines, card.Tooltips.Count > 0);

    private static (float X, float Y, float W, float H, IReadOnlyList<CardLine> Lines, bool Tooltips) Box(SpeechBubble bubble, SceneLayout layout)
        => (layout.BubbleX, layout.BubbleY, bubble.Width * layout.CardScale, bubble.Height * layout.CardScale,
            bubble.Lines.Where(l => l.Role != BubbleText.Button).Select(l => new CardLine(l.Text, l.X, l.Y, l.Width, l.Height, l.Size)).ToList(), bubble.Tooltip is not null);

    [Fact]
    public void TheMeasuredWindowGrowsByTheTextScaleInTheCardPartAndNotInTheCat()
    {
        var (w1, h1) = BuddyWindowSize.Measure(Font, 1f, 1f);
        var (w2, h2) = BuddyWindowSize.Measure(Font, 1f, Big);
        h2.ShouldBeGreaterThan(h1);
        w2.ShouldBeGreaterThan(w1);
        // The fixed part (cat, margins, gap) is the same: the growth is the card part times (scale - 1).
        var (_, h3) = BuddyWindowSize.Measure(Font, 1f, 2f);
        (h3 - h1).ShouldBe((h2 - h1) / (Big - 1f), 3f);
        BuddyWindowSize.Measure(Font, 1f, float.NaN).ShouldBe((w1, h1));
        BuddyWindowSize.Measure(Font, 1f, 9f).ShouldBe((w2, h2));
    }

    [Fact]
    public void SceneDrawTimeAtTheLargestWindowIsRecorded()
    {
        var palette = BuddyPalette.For(false);
        var cat = CatSize(true);
        foreach (var scale in new[] { 1f, Big })
        {
            var (w, h) = WindowFor(cat, scale);
            using var renderer = new RgbaImageRenderer((uint)w, (uint)h);
            DrawScene(renderer, "chat-long-scrolled", palette, cat, scale);
            var times = new List<double>();
            for (var i = 0; i < 7; i++)
            {
                var watch = Stopwatch.StartNew();
                DrawScene(renderer, "chat-long-scrolled", palette, cat, scale);
                times.Add(watch.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            // Recorded, not asserted: a loaded machine inflates wall clock.
            var line = $"BuddyScene.Draw cpu, largest window {w}x{h} px at text scale {scale:0.##}: median {times[3]:0.0} ms (min {times[0]:0.0}, max {times[^1]:0.0})";
            output.WriteLine(line);
            global::System.Console.WriteLine(line);
            // A passing test's output is not shown by the runner, so the line is also kept beside the captures.
            Directory.CreateDirectory(OutFolder);
            File.AppendAllText(Path.Combine(OutFolder, "draw-cpu-time.txt"), line + Environment.NewLine);
        }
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
