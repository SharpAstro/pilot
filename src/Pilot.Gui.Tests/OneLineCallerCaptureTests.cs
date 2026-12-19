using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Ui;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1696: captures of every <c>WrappedProse.OneLine</c> caller that asks for a vAlign or hAlign other than Near and can take the word path (a
/// line over 80 characters, or <c>cut: true</c>), each with a realistic long line in the cell its view gives it, at 500 and 1400 wide in the
/// standard and night palettes. Written as <c>{phase}-{caller}-{palette}-{width}.png</c> only when PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE
/// names a folder; PILOT_CAPTURE_PHASE (before or after, after by default) names the phase, so a run on the unfixed code is the before set a
/// fix is diffed against. Without a folder it still draws each caller, holds its words where it asks, and holds the hover over its words to the
/// caller's own whole text.
/// <para>
/// The callers, by file and member: <c>TopBar.cs</c> Build (counts line, Far and Far), <c>EmptyState.cs</c> Choice (Center and Center),
/// <c>LinkedThing.cs</c> Chip (cut), <c>PullRequestsView.Drawing.cs</c> OrgRow (an org's count), <c>ChatView.Meter.cs</c> SwitchRows (the switch
/// note, cut), <c>ChatView.cs</c> ScreenChip and Foot, <c>DesignVersionNotice.cs</c> Row, <c>DesignsView.Build.cs</c> BuiltLine,
/// <c>DesignsView.Links.cs</c> IdeaPicker (a picker row, cut), and <c>DesignsView.cs</c> DesignBackRow (cut, in BackRow.Middle), NoteLine,
/// WaitingRow, SyncText, FrameWell (the caption) and Heading.
/// </para>
/// A builder a view keeps private is drawn by the same <c>OneLine</c> call with the arguments, wrapper, cell and hover text the view gives it (its
/// member is named in each entry); the internal builders (TopBar, EmptyState, LinkedThing) are the views' own.
/// </summary>
public sealed class OneLineCallerCaptureTests
{
    private const string Long = "SharpAstro/pilot-flight-planner and 14 other repos: 85 open pull requests, 12 waiting on review, 9 failing checks, 3 held by the merge queue";
    private const string LongTitle = "Wrapped prose ignores its vertical alignment on a line over eighty characters, so an org's long count sits above the name's middle";
    private static readonly string ChipText = LinkedThing.Text("DSN-12", LongTitle, "planned");
    private static readonly string IdeaText = $"#12  {LongTitle}";
    private const string IdeaWhole = "SharpAstro/pilot#12  " + LongTitle;
    private const string Caption = "Proposed design · " + LongTitle + " · 1280 × 800";
    private const string CaptionExtra = "The first screen a person sees once the flight has landed";

    // Whole is the caller's own hover text over its words (the line itself, or the line with what the caller adds to it); Line is the line drawn,
    // the start of Whole unless the caller hovers another text (the waiting idea, named qualified).
    private sealed record Caller(string Name, Func<Palette, Layout.Node> Build, string Whole, float Height, TextAlign V = TextAlign.Center, TextAlign H = TextAlign.Near, string? Line = null)
    {
        public string Drawn => Line ?? Whole;
    }

    private static readonly Caller[] Callers =
    [
        new("topbar-counts", p => TopBar.Build(new PageHeader("Pull requests") { Counts = Long, CountsFit = true, CountsCut = false }, new TopBarParts(null, null, null, null)), Long, 80f, TextAlign.Far, TextAlign.Far),
        new("topbar-counts-cut", p => TopBar.Build(new PageHeader("Pull requests") { Counts = Long, CountsFit = true, CountsCut = true }, new TopBarParts(null, null, null, null)), Long, 80f, TextAlign.Far, TextAlign.Far),
        new("emptystate-choice", p => EmptyState.Choice(Long, "Show all", "flights:play-all", () => { }, p), Long, 100f, TextAlign.Center, TextAlign.Center),
        new("linkedthing-chip", p => LinkedThing.Chip("design-link", "DSN-12", LongTitle, "planned", p.Bright, p.RowHoverBg, p.Dim, "Open", _ => { }, wide: false), $"{ChipText}\nOpen", 30f),
        new("linkedthing-chip-wide", p => LinkedThing.Chip("design-link", "DSN-12", LongTitle, "planned", p.Bright, p.RowHoverBg, p.Dim, "Open", _ => { }, () => { }, "Unlink"), $"{ChipText}\nOpen", 30f),
        // PullRequestsView.Drawing.cs OrgRow: fold mark, org name, then the org's counts, in one HStack.
        new("pullrequests-org", p => Layout.Builder.HStack(
                Layout.Builder.Icon(Layout.IconKind.CaretDown, 12f, p.Bright).WFixed(16f).HStar(),
                Layout.Builder.Text("SharpAstro", 14f, p.Bright).WAuto().HStar(),
                WrappedProse.OneLine(Long, 13f, p.Body, vAlign: TextAlign.Center, selectable: false).WithTooltip(Long).HStar()).WithGap(8f).Pad(8f, 8f).Bg(p.HeaderBg).WStar(), Long, 40f),
        // ChatView.Meter.cs SwitchRows: the switch note, cut.
        new("chat-meter-note", p => WrappedProse.OneLine(Long, 11f, p.Dim, vAlign: TextAlign.Center, cut: true).Whole(Long).RowH(30f), Long, 30f),
        // ChatView.cs ScreenChip: a title row, 22 high.
        new("chat-title", p => WrappedProse.OneLine(LongTitle, 12f, p.Body, vAlign: TextAlign.Center).WStar().HFixed(22f).Whole(LongTitle), LongTitle, 30f),
        // ChatView.cs Foot: a named row, 24 high.
        new("chat-named", p => WrappedProse.OneLine(LongTitle, 12f, p.Body, vAlign: TextAlign.Center).WStar().RowH(24f).Whole(LongTitle), LongTitle, 30f),
        // DesignVersionNotice.cs Row: the notice's words.
        new("design-version-notice", p => WrappedProse.OneLine(LongTitle, 12f, p.Held, selectable: true, vAlign: TextAlign.Center).WStar().HFixed(30f).Whole(LongTitle).RowH(30f), LongTitle, 40f),
        // DesignsView.Build.cs BuiltLine: the build state row, 26 high.
        new("designs-build-state", p => WrappedProse.OneLine(LongTitle, 12f, p.Dim, selectable: false, vAlign: TextAlign.Center).WStar().HFixed(26f).Whole(LongTitle), LongTitle, 34f),
        // DesignsView.Links.cs IdeaPicker: a picker row, cut, 26 high, whose hover adds the design it links to.
        new("designs-links-row", p => WrappedProse.OneLine(ChipText, 12f, p.Bright, vAlign: TextAlign.Center, selectable: false, cut: true).Pad(10f, 0f).RowH(26f).Whole($"{ChipText}\nLink it to DSN-3"), $"{ChipText}\nLink it to DSN-3", 34f),
        // DesignsView.cs DesignBackRow: the back row's middle, cut.
        new("designs-back-row", p => BackRow.Middle(WrappedProse.OneLine(LongTitle, 14f, p.Bright, vAlign: TextAlign.Center, cut: true).Whole(LongTitle), 34f), LongTitle, 40f),
        // DesignsView.cs NoteLine: a node's note, 26 high.
        new("designs-note-line", p => WrappedProse.OneLine(LongTitle, 12f, p.Bright, vAlign: TextAlign.Center, selectable: false).WStar().HFixed(26f).Whole(LongTitle), LongTitle, 34f),
        // DesignsView.cs WaitingRow: the idea's id and title, whose hover names it qualified.
        new("designs-waiting-idea", p => WrappedProse.OneLine(IdeaText, 13f, p.Bright, vAlign: TextAlign.Center).WStar().HFixed(26f).Whole(IdeaWhole), IdeaWhole, 34f, Line: IdeaText),
        // DesignsView.cs SyncText.
        new("designs-sync-text", p => WrappedProse.OneLine(LongTitle, 12f, p.Body, vAlign: TextAlign.Center).WStar().RowH(22f).Whole(LongTitle), LongTitle, 30f),
        // DesignsView.cs FrameWell: a frame's caption, whose hover adds the frame's own caption.
        new("designs-frame-caption", p => WrappedProse.OneLine(Caption, 11f, p.Dim, vAlign: TextAlign.Center).RowH(30f).Whole($"{Caption}\n{CaptionExtra}"), $"{Caption}\n{CaptionExtra}", 40f),
        // DesignsView.cs Heading.
        new("designs-heading", p => WrappedProse.OneLine(LongTitle, 14f, p.Bright, vAlign: TextAlign.Center).RowH(26f).Whole(LongTitle), LongTitle, 34f),
    ];

    public static IEnumerable<TheoryDataRow<string>> Names() => Callers.Select(c => new TheoryDataRow<string>(c.Name));

    [Fact]
    public void EveryCallerIsDrawnWhereItAsksAndCapturedWhereAFolderIsGiven()
    {
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } ph ? ph : "after";
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
            : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? c : null;
        if (dir is not null)
        {
            Directory.CreateDirectory(dir);
        }
        try
        {
            foreach (var (paletteName, night) in new[] { ("standard", false), ("night", true) })
            {
                var switchOn = new NightSwitch { On = night };
                Palette.Use(switchOn);
                var palette = Palette.Current;
                foreach (var width in new[] { 500, 1400 })
                {
                    foreach (var caller in Callers)
                    {
                        var height = (int)caller.Height;
                        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                        var tree = caller.Build(palette);
                        var widget = new CellWidget(renderer) { FontPath = SessionsCapture.FontPath };
                        widget.Paint(Layout.Builder.HStack(tree).WStar().Bg(palette.HeaderBg), width, height);
                        var arranged = Arrange(tree, renderer, width, height);
                        var label = $"{caller.Name} {paletteName} {width}";
                        AssertPlaced(caller, arranged, width, label);
                        if (dir is not null)
                        {
                            File.WriteAllBytes(Path.Combine(dir, $"{phase}-{caller.Name}-{paletteName}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                        }
                    }
                }
            }
        }
        finally
        {
            Palette.Use(null);
        }
    }

    /// <summary>
    /// Review R1.1: over the middle of its words the pointer reads the caller's own whole text, not the bare line a tooltip inside OneLine's cell
    /// would show (the innermost wins): the chip's open line, the picker's 'Link it to', the waiting idea's qualified name, the frame's caption.
    /// </summary>
    [Theory]
    [MemberData(nameof(Names))]
    public void OverItsWordsThePointerReadsTheCallersOwnWholeText(string name)
    {
        var caller = Callers.Single(c => c.Name == name);
        foreach (var width in new[] { 500, 1400 })
        {
            using var renderer = new RgbaImageRenderer((uint)width, (uint)caller.Height);
            var arranged = Arrange(caller.Build(Palette.Current), renderer, width, (int)caller.Height);
            var wrap = WrapOf(caller, arranged, $"{name} {width}");
            OneLineWords.TipAt(arranged, wrap.Bounds.X + wrap.Bounds.Width / 2f, wrap.Bounds.Y + wrap.Bounds.Height / 2f)
                .ShouldBe(caller.Whole, $"{name} {width}: the hover over the words is the caller's");
        }
    }

    private static List<Layout.ArrangedNode<float>> Arrange(Layout.Node tree, RgbaImageRenderer renderer, int width, int height) =>
        [.. Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))];

    // The caller's line in OneLine's words form: the capped wrap whose first word starts the line (a caller may draw other wraps, a button's label).
    private static Layout.ArrangedNode<float> WrapOf(Caller caller, IReadOnlyList<Layout.ArrangedNode<float>> arranged, string label)
    {
        var wraps = arranged.Where(a => a.Node is Layout.Node.Wrap { MaxLines: 1 } w && w.Children.FirstOrDefault() is Layout.Node.Leaf { Content: Layout.Content.Text { Value: var first } }
            && caller.Drawn.StartsWith(first.TrimEnd(), StringComparison.Ordinal)).ToList();
        wraps.Count.ShouldBe(1, $"{label}: the caller's line is drawn once, in the words form");
        return wraps[0];
    }

    // PIL1696: the words sit where the caller asks: the middle, bottom or right of the cell OneLine made (the stack that holds its wrap), within 1 px.
    // A Center or Far hAlign: at 1400 every such caller's line is narrower than its cell, so where it stands is the hAlign's; at 500 it is
    // wider, so it ends in an ellipsis (the words it keeps may leave it a little short of the cell) and is still placed as asked.
    private static void AssertPlaced(Caller caller, IReadOnlyList<Layout.ArrangedNode<float>> arranged, int width, string label)
    {
        var wrap = WrapOf(caller, arranged, label);
        var cell = arranged.Where(a => a.Node is Layout.Node.Stack s && s.Children.Any(c => ReferenceEquals(c, wrap.Node))).Select(a => a.Bounds).ToList();
        cell.Count.ShouldBe(1, $"{label}: the wrap sits in OneLine's cell");
        var (w, c) = (wrap.Bounds, cell[0]);
        switch (caller.V)
        {
            case TextAlign.Center:
                (w.Y + w.Height / 2f).ShouldBe(c.Y + c.Height / 2f, 1f, $"{label}: the line is on the cell's middle");
                break;
            case TextAlign.Far:
                (w.Y + w.Height).ShouldBe(c.Y + c.Height, 1f, $"{label}: the line is on the cell's bottom");
                break;
        }
        if (caller.H == TextAlign.Near)
        {
            return;
        }
        if (width < 1400)
        {
            w.Width.ShouldBeLessThanOrEqualTo(c.Width + 0.5f, $"{label}: the line is held to its cell");
            arranged.ShouldContain(a => a.Truncated, $"{label}: the line is wider than its cell, so it ends in an ellipsis");
        }
        else
        {
            w.Width.ShouldBeLessThan(c.Width - 1f, $"{label}: at 1400 the line is narrower than its cell, so where it stands is the hAlign's");
        }
        if (caller.H == TextAlign.Center)
        {
            (w.X + w.Width / 2f).ShouldBe(c.X + c.Width / 2f, 1f, $"{label}: the line is on the cell's middle");
        }
        else
        {
            (w.X + w.Width).ShouldBe(c.X + c.Width, 1f, $"{label}: the line is on the cell's right");
        }
    }

    private sealed class CellWidget(Renderer<RgbaImage> renderer) : PixelWidgetBase<RgbaImage>(renderer)
    {
        public void Paint(Layout.Node tree, float width, float height)
        {
            BeginFrame();
            RenderLayout(tree, new RectF32(0, 0, width, height), FontPath, DesignScale.One);
        }
    }
}
