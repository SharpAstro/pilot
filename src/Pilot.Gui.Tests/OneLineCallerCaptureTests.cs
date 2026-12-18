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
/// fix is diffed against. Without a folder it still draws each caller and asserts the caller's whole text is on hover.
/// <para>
/// The callers, by file and member: <c>TopBar.cs</c> Build (counts line, Far and Far), <c>EmptyState.cs</c> Choice (Center and Center),
/// <c>LinkedThing.cs</c> Chip (cut), <c>PullRequestsView.Drawing.cs</c> OrgRow (an org's count), <c>ChatView.Meter.cs</c> the switch note (cut),
/// <c>ChatView.cs</c> the title row (line 1916) and the named row (line 2135), <c>DesignVersionNotice.cs</c> Row, <c>DesignsView.Build.cs</c>
/// the state row (line 195), <c>DesignsView.Links.cs</c> the picker row (cut), <c>DesignsView.cs</c> the back row (cut, in BackRow.Middle),
/// the rows at lines 1104, 1138, 1393, 1507 and 1716 (Row, Idea, Line, Caption, Heading).
/// </para>
/// A builder a view keeps private is drawn by the same <c>OneLine</c> call with the arguments, wrapper and cell the view gives it (its source line
/// is named in each entry); the internal builders (TopBar, EmptyState, LinkedThing) are the views' own.
/// </summary>
public sealed class OneLineCallerCaptureTests
{
    private const string Long = "SharpAstro/pilot-flight-planner and 14 other repos: 85 open pull requests, 12 waiting on review, 9 failing checks, 3 held by the merge queue";
    private const string LongTitle = "Wrapped prose ignores its vertical alignment on a line over eighty characters, so an org's long count sits above the name's middle";

    private sealed record Caller(string Name, Func<Palette, Layout.Node> Build, string Whole, float Height, TextAlign V = TextAlign.Center, TextAlign H = TextAlign.Near);

    private static readonly Caller[] Callers =
    [
        new("topbar-counts", p => TopBar.Build(new PageHeader("Pull requests") { Counts = Long, CountsFit = true, CountsCut = false }, new TopBarParts(null, null, null, null)), Long, 80f, TextAlign.Far, TextAlign.Far),
        new("topbar-counts-cut", p => TopBar.Build(new PageHeader("Pull requests") { Counts = Long, CountsFit = true, CountsCut = true }, new TopBarParts(null, null, null, null)), Long, 80f, TextAlign.Far, TextAlign.Far),
        new("emptystate-choice", p => EmptyState.Choice(Long, "Show all", "flights:play-all", () => { }, p), Long, 100f, TextAlign.Center, TextAlign.Center),
        new("linkedthing-chip", p => LinkedThing.Chip("design-link", "DSN-12", LongTitle, "planned", p.Bright, p.RowHoverBg, p.Dim, "Open", _ => { }, wide: false), $"DSN-12 {LongTitle} · planned", 30f),
        new("linkedthing-chip-wide", p => LinkedThing.Chip("design-link", "DSN-12", LongTitle, "planned", p.Bright, p.RowHoverBg, p.Dim, "Open", _ => { }, () => { }, "Unlink"), $"DSN-12 {LongTitle} · planned", 30f),
        // PullRequestsView.Drawing.cs:376 OrgRow: fold mark, org name, then the org's counts, in one HStack.
        new("pullrequests-org", p => Layout.Builder.HStack(
                Layout.Builder.Icon(Layout.IconKind.CaretDown, 12f, p.Bright).WFixed(16f).HStar(),
                Layout.Builder.Text("SharpAstro", 14f, p.Bright).WAuto().HStar(),
                WrappedProse.OneLine(Long, 13f, p.Body, vAlign: TextAlign.Center, selectable: false).WithTooltip(Long).HStar()).WithGap(8f).Pad(8f, 8f).Bg(p.HeaderBg).WStar(), Long, 40f),
        // ChatView.Meter.cs:94 the switch note, cut.
        new("chat-meter-note", p => WrappedProse.OneLine(Long, 11f, p.Dim, vAlign: TextAlign.Center, cut: true).Whole(Long).RowH(30f), Long, 30f),
        // ChatView.cs:1916 a title row, 22 high.
        new("chat-title", p => WrappedProse.OneLine(LongTitle, 12f, p.Body, vAlign: TextAlign.Center).WStar().HFixed(22f).Whole(LongTitle), LongTitle, 30f),
        // ChatView.cs:2135 a named row, 24 high.
        new("chat-named", p => WrappedProse.OneLine(LongTitle, 12f, p.Body, vAlign: TextAlign.Center).WStar().RowH(24f).Whole(LongTitle), LongTitle, 30f),
        // DesignVersionNotice.cs:60 the notice's words.
        new("design-version-notice", p => WrappedProse.OneLine(LongTitle, 12f, p.Held, selectable: true, vAlign: TextAlign.Center).WStar().HFixed(30f).Whole(LongTitle).RowH(30f), LongTitle, 40f),
        // DesignsView.Build.cs:195 the build state row, 26 high.
        new("designs-build-state", p => WrappedProse.OneLine(LongTitle, 12f, p.Dim, selectable: false, vAlign: TextAlign.Center).WStar().HFixed(26f).Whole(LongTitle), LongTitle, 34f),
        // DesignsView.Links.cs:89 a picker row, cut, 26 high.
        new("designs-links-row", p => WrappedProse.OneLine(LongTitle, 12f, p.Bright, vAlign: TextAlign.Center, selectable: false, cut: true).Pad(10f, 0f).RowH(26f).Whole(LongTitle), LongTitle, 34f),
        // DesignsView.cs:959 the back row's middle, cut.
        new("designs-back-row", p => BackRow.Middle(WrappedProse.OneLine(LongTitle, 14f, p.Bright, vAlign: TextAlign.Center, cut: true).Whole(LongTitle), 34f), LongTitle, 40f),
        // DesignsView.cs:1104, 1138, 1393, 1507 and 1716.
        new("designs-row-1104", p => WrappedProse.OneLine(LongTitle, 12f, p.Bright, vAlign: TextAlign.Center, selectable: false).WStar().HFixed(26f).Whole(LongTitle), LongTitle, 34f),
        new("designs-idea-1138", p => WrappedProse.OneLine(LongTitle, 13f, p.Bright, vAlign: TextAlign.Center).WStar().HFixed(26f).Whole(LongTitle), LongTitle, 34f),
        new("designs-line-1393", p => WrappedProse.OneLine(LongTitle, 12f, p.Body, vAlign: TextAlign.Center).WStar().RowH(22f).Whole(LongTitle), LongTitle, 30f),
        new("designs-caption-1507", p => WrappedProse.OneLine(LongTitle, 11f, p.Dim, vAlign: TextAlign.Center).RowH(30f).Whole(LongTitle), LongTitle, 40f),
        new("designs-heading-1716", p => WrappedProse.OneLine(LongTitle, 14f, p.Bright, vAlign: TextAlign.Center).RowH(26f).Whole(LongTitle), LongTitle, 34f),
    ];

    [Fact]
    public void EveryCallerIsDrawnWithItsWholeTextOnHoverAndCapturedWhereAFolderIsGiven()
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
                        var arranged = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
                        arranged.Select(n => n.Node.Tooltip).OfType<string>().ShouldContain(t => t.StartsWith(caller.Whole, StringComparison.Ordinal), $"{caller.Name} {paletteName} {width}: the whole text is on hover");
                        AssertPlaced(caller, arranged, $"{caller.Name} {paletteName} {width}");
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

    // PIL1696: the words sit where the caller asks: the middle, bottom or right of the cell OneLine made (the stack that holds its wrap), within 1 px.
    // A caller whose cell is no taller or wider than the line (the cut or a full-width line) is held to the same edge, which then is its own.
    private static void AssertPlaced(Caller caller, IReadOnlyList<Layout.ArrangedNode<float>> arranged, string label)
    {
        var wrapped = arranged.Where(a => a.Node is Layout.Node.Wrap { MaxLines: 1 } && a.Node.Tooltip is { } t && t.StartsWith(caller.Whole[..20], StringComparison.Ordinal)).ToList();
        wrapped.ShouldNotBeEmpty($"{label}: the words form is drawn");
        foreach (var wrap in wrapped)
        {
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
            switch (caller.H)
            {
                case TextAlign.Center when w.Width < c.Width - 1f:
                    (w.X + w.Width / 2f).ShouldBe(c.X + c.Width / 2f, 1f, $"{label}: the line is on the cell's middle");
                    break;
                case TextAlign.Far when w.Width < c.Width - 1f:
                    (w.X + w.Width).ShouldBe(c.X + c.Width, 1f, $"{label}: the line is on the cell's right");
                    break;
            }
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
