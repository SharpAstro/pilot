using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A list row under the pointer that is also the list cursor's row paints its own fill (RowFocusHoverBg, FailedFocusHoverBg for a failed
/// flight), not the plain hover fill (pilot#1655). The standard palettes lift it brighter than the focus fill; Night's is deliberately darker than RowFocusBg
/// (between it and the plain hover), because pure red reads at AA only on a red channel of 0x37 or below (pilot#1683, a deviation from the issue's "brightest" wording, for the owner's eye). Each list page is drawn on the CPU from the long sample data in the standard palette, a red
/// accent and Night; the row's fill is the commonest colour inside its rect. The captures go beside the test's output, outside the plane.
/// </summary>
public sealed class RowFocusHoverTests
{
    private static readonly RGBAColor32 Red = new(0xe8, 0x1e, 0x2a, 0xff);
    private static readonly string OutFolder = Path.Combine(AppContext.BaseDirectory, "text-overlap", "row-focus-hover");
    private static readonly string[] Pages = ["sessions", "flights table", "flights grid", "jobs", "fleet", "repos", "pull requests"];
    private static readonly string[] Palettes = ["standard", "red", "night"];
    private static readonly int[] Widths = [1280, 900];

    public static TheoryData<string, string, int> Cases()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var page in Pages)
        {
            foreach (var palette in Palettes)
            {
                foreach (var width in Widths)
                {
                    data.Add(page, palette, width);
                }
            }
        }
        return data;
    }

    public static TheoryData<string, string> FailedCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var page in new[] { "flights table", "flights grid" })
        {
            foreach (var palette in Palettes)
            {
                data.Add(page, palette);
            }
        }
        return data;
    }

    private static Palette PaletteOf(string name) => name switch
    {
        "night" => Palette.Night,
        "red" => Palette.StandardFor(Red),
        _ => Palette.StandardFor(null),
    };

    private sealed class Rig : IDisposable
    {
        private readonly IDisposable _scope;
        private readonly RgbaImageRenderer _renderer;
        private readonly PageData _data;
        private FlightsScreen _flights;
        private readonly string _page;
        private readonly int _width, _height;

        public Rig(string page, string palette, int width, bool withFailed)
        {
            _page = page;
            _width = width;
            _height = 800;
            _scope = Palette.StandardForCapture(palette == "red" ? Red : null);
            _renderer = new RgbaImageRenderer((uint)width, 800u);
            _data = PageData.For("long");
            _flights = _data.Flights;
            if (withFailed)
            {
                var at = PageData.Now;
                var failed = new FlightRow
                {
                    Code = "TIA1611", Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1611, Title = "Planets on the GPU, with a title long enough to need its hover text",
                    Branch = "flight/tia1611", Worktree = "/r/tianwen/.claude/worktrees/tia1611", Base = "main", State = FlightState.Flying, CreatedAt = at.AddHours(-3),
                    MoveFailure = "No node took TIA1611: DE1 refused it and SE2 does not answer. Turn accept-fleet-flights on at DE1, or wake SE2, then Retry move.",
                };
                var line = FlightLine.Build([failed], [], at, []).Single();
                line.MoveMark.ShouldNotBeNull();
                _flights = _data.Flights with { Lines = [line, .. _data.Flights.Lines] };
            }
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Play.ShowEverything();
            Chrome.Flights.CanCommand = true;
            Chrome.Jobs.CanCommand = true;
            Chrome.Night.On = palette == "night";
            Chrome.Show(page switch
            {
                "sessions" => PilotPage.Sessions,
                "flights table" or "flights grid" => PilotPage.Flights,
                "jobs" => PilotPage.Jobs,
                "fleet" => PilotPage.Fleet,
                "repos" => PilotPage.Repos,
                _ => PilotPage.PullRequests,
            });
            if (page == "flights grid")
            {
                Chrome.Flights.Mode = FlightsViewMode.Grid;
            }
            else if (page == "flights table")
            {
                Chrome.Flights.Mode = FlightsViewMode.List;
            }
            Frame();
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        public PixelWidgetBase<RgbaImage> Widget => _page switch
        {
            "sessions" => Chrome.Sessions,
            "flights table" or "flights grid" => Chrome.Flights,
            "jobs" => Chrome.Jobs,
            "fleet" => Chrome.Fleet,
            "repos" => Chrome.Repos,
            _ => Chrome.PullRequests,
        };

        public void Frame() =>
            Chrome.Render(_data.Sessions, _flights, _data.Cards, _data.Jobs, _data.Fleet, _data.Repos, _data.PullRequests, new RectF32(0, 0, _width, _height), _data.Machines, null, _data.Spend);

        public Rect<float> PageRect
        {
            get
            {
                var b = Chrome.PageBounds ?? throw new InvalidOperationException("the chrome draws no page");
                return new Rect<float>(b.X, b.Y, b.Width, b.Height);
            }
        }

        private Layout.Node Tree()
        {
            var pageWidth = PageRect.Width;
            Chrome.Sessions.Table.PageWidth = Chrome.Flights.Table.PageWidth = Chrome.Jobs.Table.PageWidth = Chrome.Repos.Table.PageWidth = Chrome.Fleet.Table.PageWidth = pageWidth;
            Chrome.Flights.PageWidth = pageWidth;
            return _page switch
            {
                "sessions" => Chrome.Sessions.Tree(_data.Sessions),
                "flights table" or "flights grid" => Chrome.Flights.Tree(_flights),
                "jobs" => Chrome.Jobs.Tree(_data.Jobs),
                "fleet" => Chrome.Fleet.Tree(_data.Fleet),
                "repos" => Chrome.Repos.Tree(_data.Repos),
                _ => Chrome.PullRequests.Tree(_data.PullRequests, pageWidth),
            };
        }

        /// <summary>The page arranged where it is painted.</summary>
        public Layout.Node ArrangedTree(out System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged)
        {
            var tree = Tree();
            var ctx = new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f);
            arranged = Layout.Engine.Arrange(tree, PageRect, ctx);
            return tree;
        }

        /// <summary>The list rows that carry a selected-hover fill and are wholly in view, by index, with their rects.</summary>
        public List<(int Index, Rect<float> Bounds)> Rows()
        {
            ArrangedTree(out var arranged);
            var page = PageRect;
            var rows = new List<(int, Rect<float>)>();
            foreach (var a in arranged)
            {
                if (a.Node.Hit is HitResult.ListItemHit hit && a.Node.FocusHoverBackground is not null && a.Bounds.Y >= page.Y && a.Bounds.Y + a.Bounds.Height <= page.Y + page.Height
                    && rows.All(r => r.Item1 != hit.Index))
                {
                    rows.Add((hit.Index, a.Bounds));
                }
            }
            return rows;
        }

        public IReadOnlyList<TextFault> Faults()
        {
            ArrangedTree(out var arranged);
            return TextOverlap.Faults(arranged);
        }

        /// <summary>The commonest colour inside a rect: the row's fill, with its text and chips a minority.</summary>
        public RGBAColor32 FillOf(Rect<float> r)
        {
            var pixels = _renderer.Surface.Pixels;
            var counts = new Dictionary<uint, int>();
            for (var y = Math.Max(0, (int)r.Y); y < Math.Min(_height, (int)(r.Y + r.Height)); y++)
            {
                for (var x = Math.Max(0, (int)r.X + 12); x < Math.Min(_width, (int)(r.X + r.Width)); x++)
                {
                    var i = (y * _width + x) * 4;
                    var key = (uint)(pixels[i] << 16 | pixels[i + 1] << 8 | pixels[i + 2]);
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
            var best = counts.MaxBy(c => c.Value).Key;
            return new RGBAColor32((byte)(best >> 16), (byte)(best >> 8), (byte)best, 0xff);
        }

        public string Save(string name)
        {
            Directory.CreateDirectory(OutFolder);
            var path = Path.Combine(OutFolder, name + ".png");
            File.WriteAllBytes(path, PngWriter.Encode([.. _renderer.Surface.Pixels], _width, _height));
            return path;
        }

        public void Dispose()
        {
            _renderer.Dispose();
            _scope.Dispose();
        }
    }

    private static (float X, float Y) Middle(Rect<float> r) => (r.X + r.Width / 2f, r.Y + r.Height / 2f);

    private static void Check(string page, string paletteName, int width, bool failed)
    {
        var p = PaletteOf(paletteName);
        using var rig = new Rig(page, paletteName, width, failed);
        var rows = rig.Rows();
        rows.Count.ShouldBeGreaterThanOrEqualTo(2, $"{page} draws two rows with a selected-hover fill");
        var (a, boundsA) = failed ? rows.First(r => r.Index == 0) : rows[0];
        var (b, boundsB) = rows.First(r => r.Index != a);
        var wantFocus = failed ? p.FailedFocusBg : p.RowFocusBg;
        var wantFocusHover = failed ? p.FailedFocusHoverBg : p.RowFocusHoverBg;
        var key = $"{page.Replace(' ', '-')}-{paletteName}-{width}" + (failed ? "-failed" : "");

        // The cursor on row A (as a click leaves it: the selection and the list cursor are one), the pointer over it.
        rig.Widget.ListCursor.MoveTo(a);
        rig.Widget.Pointer = Middle(boundsA);
        rig.Frame();
        rig.FillOf(boundsA).ShouldBe(wantFocusHover, $"{key}: the selected row under the pointer");
        rig.Save(key + "-selected-hovered");

        // Selected only.
        rig.Widget.Pointer = null;
        rig.Frame();
        rig.FillOf(boundsA).ShouldBe(wantFocus, $"{key}: the selected row alone");
        rig.Save(key + "-selected");

        // The pointer on another row: that row is plain hover, the selected one keeps its focus fill.
        rig.Widget.Pointer = Middle(boundsB);
        rig.Frame();
        rig.FillOf(boundsB).ShouldBe(p.RowHoverBg, $"{key}: another row under the pointer");
        rig.FillOf(boundsA).ShouldBe(wantFocus, $"{key}: the selected row with the pointer elsewhere");
        rig.Save(key + "-hovered-selection-elsewhere");

        PageTextOverlapTests.Failures(key, rig.Faults(), TextOverlapAllowList.Covers).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ASelectedRowUnderThePointerPaintsItsOwnFillAndAnotherRowThePlainHover(string page, string palette, int width) => Check(page, palette, width, failed: false);

    /// <summary>Night's hovered selection is told apart from both neighbours: strictly between the plain hover and the focus fill, red only (pilot#1683).</summary>
    [Fact]
    public void NightsFocusHoverFillLiesStrictlyBetweenThePlainHoverAndTheFocusFill()
    {
        var n = Palette.Night;
        n.RowFocusHoverBg.ShouldNotBe(n.RowHoverBg);
        n.RowFocusHoverBg.ShouldNotBe(n.RowFocusBg);
        n.RowFocusHoverBg.Red.ShouldBeGreaterThan(n.RowHoverBg.Red);
        n.RowFocusHoverBg.Red.ShouldBeLessThan(n.RowFocusBg.Red);
        n.RowFocusHoverBg.Green.ShouldBe((byte)0);
        n.RowFocusHoverBg.Blue.ShouldBe((byte)0);
    }

    [Theory]
    [MemberData(nameof(FailedCases))]
    public void AFailedFlightsSelectedRowUnderThePointerPaintsFailedFocusHoverBg(string page, string palette) => Check(page, palette, 1280, failed: true);
}
