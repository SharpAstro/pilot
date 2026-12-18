using DIR.Lib;

namespace Pilot.Ui;

// The List view's first frame builds what is on screen, not the list's length (#1428): each pane builds its nodes from the top down to the first
// one past its reach (the viewport plus one viewport below, as the scrolled stack arranges), plus one batch, and the rest is one spacer of the
// estimated height under a line that says how many are still to come. While a pane has nodes left the frame asks for one more (Changed) and the
// next builds another batch; once every node is built nothing is asked, so an idle page draws no frames (#1406). Only the painted frame defers:
// Tree() builds every row, as the terminal and the tests arrange it.
internal sealed partial class IdeasView<TSurface>
{
    // What a pane remembers from its last frame: how many units it built, the estimated height it left, and what a unit cost to build.
    private sealed class PaneFill
    {
        public int Built;
        public int Lead;
        public float SpacerDesign;
        public float StubDesign;
        public float MsPerUnit;
        public bool Pending;
        // The look the built nodes were made in (palette and theme): a node kept in another look is rebuilt, so a pane built in one is refilled from its top.
        public (Same Palette, Same Theme)? Look;

        /// <summary>Forgets what was built, so the next frame builds from the top as a fresh page does.</summary>
        public void Reset()
        {
            Built = 0;
            Lead = 0;
            SpacerDesign = StubDesign = 0f;
            Look = null;
        }
    }

    private readonly PaneFill _upperFill = new();
    private readonly PaneFill _lowerFill = new();

    // A row of a list that has not been measured is guessed at this tall (design units); the mean of the built ones replaces it from the next frame.
    private const float GuessPitch = 110f;
    private const float MinPitch = 30f;
    private const float StubHeight = 20f;
    private const float FillBudgetMs = 12f;
    private const int MinBatch = 4;
    private const int MaxBatch = 60;
    private const int FirstBatch = 8;

    /// <summary>Whether the tree being built is the painted frame's, which builds only what is within reach of each pane. Off, every row is built.</summary>
    internal bool DeferRows { get; set; }

    /// <summary>Whether the painted frame defers rows (the default). Off, a frame builds every row as it did before #1428: the timing test measures both.</summary>
    internal bool FillFirstFrame { get; set; } = true;

    /// <summary>The two panes of the List view's last tree, for the timing test to arrange one at a time (the lower is null with nothing below the split).</summary>
    internal (Layout.Node Upper, Layout.Node? Lower) LastPanes { get; private set; }

    /// <summary>Markdown bodies parsed (a miss of the kept bodies) and the time they took, in all.</summary>
    internal int BodyParses { get; private set; }

    internal TimeSpan BodyParseTime { get; private set; }

    /// <summary>What the last build of the board from a screen took.</summary>
    internal TimeSpan LastBoardBuild { get; private set; }

    /// <summary>The upper pane's scroll, for the tests that jump it.</summary>
    internal ListScrollController UpperScroll => _scroll;

    /// <summary>The lower pane's scroll.</summary>
    internal ListScrollController LowerScroll => _boardScroll;

    /// <summary>How far down the upper pane's laid-out content is built, in design units: what the pane laid out less the stub and spacer standing for the rest.</summary>
    internal float UpperBuiltExtent => Scale.ToDesignY(_scroll.TotalAtoms) - _upperFill.SpacerDesign - _upperFill.StubDesign;

    /// <summary>The same for the lower pane.</summary>
    internal float LowerBuiltExtent => Scale.ToDesignY(_boardScroll.TotalAtoms) - _lowerFill.SpacerDesign - _lowerFill.StubDesign;

    /// <summary>The units (rows and section heads) the upper pane built in its last frame.</summary>
    internal int UpperBuilt => _upperFill.Built;

    /// <summary>The units the lower pane built in its last frame.</summary>
    internal int LowerBuilt => _lowerFill.Built;

    /// <summary>Forgets both panes' fill: another view was shown, so the List's rows were let go and a return builds a first frame again (R1.1).</summary>
    internal void ResetFill()
    {
        _upperFill.Reset();
        _lowerFill.Reset();
    }

    /// <summary>Whether a pane still has nodes to fill in below its window: the frame then asks for another.</summary>
    internal bool FillPending => _upperFill.Pending || _lowerFill.Pending;

    private int BatchOf(PaneFill fill) =>
        fill.MsPerUnit > 0f ? Math.Clamp((int)(FillBudgetMs / fill.MsPerUnit), MinBatch, MaxBatch) : FirstBatch;

    // The lead nodes (always built), then the units from the top down to the reach plus one batch, then the stub and spacer standing for the rest.
    private List<Layout.Node> Fill(List<Layout.Node> lead, List<Func<IEnumerable<Layout.Node>>> units, PaneFill fill, ListScrollController scroll)
    {
        var rows = lead;
        fill.Pending = false;
        if (!DeferRows)
        {
            foreach (var unit in units)
            {
                rows.AddRange(unit());
            }
            fill.Built = units.Count;
            fill.Lead = lead.Count;
            fill.SpacerDesign = fill.StubDesign = 0f;
            return rows;
        }

        var total = units.Count;
        var content = Scale.ToDesignY(scroll.TotalAtoms) - fill.SpacerDesign - fill.StubDesign;
        var pitch = fill.Built + fill.Lead > 0 && scroll.TotalAtoms > 0 ? Math.Max(MinPitch, content / (fill.Built + fill.Lead)) : GuessPitch;
        // A look that changed (Night, an accent) rebuilds every kept node: build from the top to the reach plus a batch, as a fresh page does, and fill the rest (R1.6).
        var look = (new Same(P), new Same(UiThemes.Current));
        var jumped = fill.Built > 0 && scroll.TotalAtoms > 0 && Scale.ToDesignY(scroll.Offset + scroll.Viewport.Height) > content + 1f;
        if (fill.Look is { } was && was != look)
        {
            fill.Built = 0;
        }
        fill.Look = look;
        // The reach, from where the pane was last framed: before its first paint there is no viewport, and the page's height stands in for it.
        var viewport = scroll.Viewport.Height > 0f ? scroll.Viewport.Height : _pageHeight;
        var reach = Scale.ToDesignY(scroll.Offset + 2f * viewport);
        // A jump into the spacer (the end key, a dragged bar) is a window of nodes not built: count them by the shortest a node can be, so the window never shows the spacer (R1.2).
        var needed = (int)Math.Ceiling(reach / (jumped ? MinPitch : pitch)) - lead.Count;
        var batch = BatchOf(fill);
        var target = fill.Built == 0 ? needed + batch : Math.Max(needed, fill.Built + batch);
        target = Math.Clamp(target, 0, total);

        var before = fill.Built;
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        for (var i = 0; i < target; i++)
        {
            rows.AddRange(units[i]());
        }
        if (target > before)
        {
            var spent = System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            fill.MsPerUnit = Math.Max(0.02f, (float)(spent / (target - before)));
        }
        fill.Built = target;
        fill.Lead = lead.Count;
        fill.SpacerDesign = fill.StubDesign = 0f;
        var left = total - target;
        if (left > 0)
        {
            fill.Pending = true;
            fill.SpacerDesign = pitch * left;
            fill.StubDesign = StubHeight;
            rows.Add(Layout.Builder.Text($"{left} more still to come…", 12f, P.Dim).RowH(StubHeight));
            rows.Add(Layout.Builder.Spacer().HFixed(fill.SpacerDesign).WStar());
        }
        return rows;
    }
}
