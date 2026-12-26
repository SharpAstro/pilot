using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL261: a worktree's folder on the Repos page is a link that opens it in the file manager (<c>PlaneLink</c>). The capture theory writes the page
/// at 760 and 1600 wide in both palettes, as <c>pil261-repos-{phase}-{palette}-{width}.png</c>, only when PILOT_JOB_ARTIFACTS or PILOT_TEST_CAPTURE
/// names a folder; PILOT_CAPTURE_PHASE (before or after, after by default) names the files.
/// </summary>
public sealed class PlaneLinkTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private const string LongName = "pil261-a-plane-whose-folder-name-is-long-enough-to-be-cut-at-a-narrow-window-and-needs-its-whole-path-on-hover";

    private static WorktreeStatus Worktree(string branch, string name) => new()
    {
        Path = $"/r/orbit/.claude/worktrees/{name}", Branch = branch, Files = 2, Added = 10, Removed = 1,
    };

    private static ReposScreen Screen() => new(RepoLine.Build(
        [
            new RepoStatus
            {
                Name = "orbit", Path = "/r/orbit", GitHub = "example-org/orbit", Tracked = true, DefaultBranch = "main", Branch = "main", UpdatedAt = Now,
                Worktrees = [Worktree("flight/pil1", "pil1"), Worktree("feature/long", LongName)],
            },
        ],
        [], [], [], [], Now), "live", Now);

    private static PilotChrome<RgbaImage> Window(RgbaImageRenderer renderer, List<string> opened)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Autopilot.OnToggle = _ => Task.FromResult<string?>(null);
        chrome.LinkRepos();
        chrome.Repos.OnOpenPath = path => opened.Add(path.Path);
        chrome.Repos.CopyText = _ => { };
        return chrome;
    }

    private static void Draw(PilotChrome<RgbaImage> chrome, ReposScreen screen, float width, float height)
    {
        var bounds = new RectF32(0, 0, width, height);
        chrome.Render(new SessionsScreen([], "test", Now), null, null, null, null, screen, null, bounds);
        chrome.Render(new SessionsScreen([], "test", Now), null, null, null, null, screen, null, bounds);
    }

    [Fact]
    public void CapturesOfTheReposPageWithItsWorktreesNarrowAndWideInBothPalettes()
    {
        var phase = Environment.GetEnvironmentVariable("PILOT_CAPTURE_PHASE") is { Length: > 0 } p ? p : "after";
        var dir = Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } a ? a
            : Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } c ? Path.GetDirectoryName(c) : null;
        var was = Palette.Current;
        try
        {
            foreach (var (name, night) in new[] { ("standard", false), ("night", true) })
            {
                foreach (var width in new[] { 760, 1600 })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, 500);
                    var chrome = Window(renderer, []);
                    chrome.Night.On = night;
                    var screen = Screen();
                    chrome.Show(PilotPage.Repos);
                    chrome.Repos.ExpandAll(screen);
                    Draw(chrome, screen, width, 500f);
                    if (dir is not null)
                    {
                        Directory.CreateDirectory(dir);
                        File.WriteAllBytes(Path.Combine(dir, $"pil261-repos-{phase}-{name}-{width}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 500));
                    }
                }
            }
        }
        finally
        {
            Palette.Current = was;
        }
    }

    private const string Here = "/r/orbit/.claude/worktrees/pil1";

    private static (PilotChrome<RgbaImage> Chrome, ReposScreen Screen, List<string> Opened) Open(RgbaImageRenderer renderer, NodeMark? node = null, float width = 1600f)
    {
        var opened = new List<string>();
        var chrome = Window(renderer, opened);
        var screen = Screen();
        if (node is not null)
        {
            screen = new ReposScreen([.. screen.Lines.Select(l => l with { Worktrees = [.. l.Worktrees.Select(w => w with { Node = node })] })], "live", Now);
        }
        chrome.Show(PilotPage.Repos);
        chrome.Repos.ExpandAll(screen);
        Draw(chrome, screen, width, 500f);
        return (chrome, screen, opened);
    }

    private static List<ClickableRegion> Regions(PilotChrome<RgbaImage> chrome)
    {
        var regions = new List<ClickableRegion>();
        chrome.Repos.CollectPaintedRegions(regions);
        return regions;
    }

    private static string Key(ReposScreen screen, string name) => $"repo:{screen.Lines.Single().Key}:plane:{name}";

    private static ClickableRegion? Link(PilotChrome<RgbaImage> chrome, ReposScreen screen, string name) =>
        Regions(chrome).Where(r => r.Result is HitResult.ButtonHit b && b.Action == Key(screen, name)).Cast<ClickableRegion?>().SingleOrDefault();

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arranged(PilotChrome<RgbaImage> chrome, ReposScreen screen, RgbaImageRenderer renderer, float width)
    {
        var shown = chrome.PageBounds ?? throw new InvalidOperationException("the chrome draws no page");
        chrome.Repos.Table.PageWidth = shown.Width;
        return Layout.Engine.Arrange(chrome.Repos.Tree(screen), new Rect<float>(shown.X, shown.Y, shown.Width, shown.Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    [Fact]
    public void AClickOnAPlanesLinkHandsItsFullPathToTheHost()
    {
        using var renderer = new RgbaImageRenderer(1600, 500);
        var (chrome, screen, opened) = Open(renderer);

        Link(chrome, screen, "pil1").ShouldNotBeNull().OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        opened.ShouldBe([Here]);
    }

    [Fact]
    public void APlaneOfAnotherNodeHasNoClickAndItsTooltipNamesThatNode()
    {
        using var renderer = new RgbaImageRenderer(1600, 500);
        var (chrome, screen, opened) = Open(renderer, new NodeMark("de1", "de1", "DE1", Here: false));

        Regions(chrome).Any(r => r.Result is HitResult.ButtonHit b && b.Action == Key(screen, "pil1")).ShouldBeFalse();
        var tips = Arranged(chrome, screen, renderer, 1600f).Select(a => a.Node.Tooltip).OfType<string>().ToList();
        tips.ShouldContain(t => t.Contains(Here, StringComparison.Ordinal) && t.Contains("DE1's machine", StringComparison.Ordinal) && t.Contains("DE1's own window", StringComparison.Ordinal));
        opened.ShouldBeEmpty();
    }

    [Fact]
    public void ThePlanesRightClickMenuOffersCopyPathAndCopiesTheFullPath()
    {
        using var renderer = new RgbaImageRenderer(1600, 500);
        var (chrome, screen, _) = Open(renderer);
        var copied = new List<string>();
        chrome.Repos.CopyText = copied.Add;
        Draw(chrome, screen, 1600f, 500f);

        Link(chrome, screen, "pil1").ShouldNotBeNull().OnContextMenu.ShouldNotBeNull().Invoke(new PointerPress(40f, 90f, MouseButton.Right, InputModifier.None, 1));

        chrome.Repos.Links.MenuItems.Select(i => i.Label).ShouldBe([PlaneLink.CopyPathLabel]);
        chrome.Repos.Links.MenuItems[0].OnChoose.ShouldNotBeNull()();
        copied.ShouldBe([Here]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AHostWithNoOpenerStillOffersCopyPathAndNamesTheNodeOfAnothersPlane(bool ownNode)
    {
        // A window on a node of another machine (--node): LinkAway gives its Repos page no opener.
        using var renderer = new RgbaImageRenderer(1600, 500);
        var (chrome, screen, _) = Open(renderer, ownNode ? null : new NodeMark("de1", "de1", "DE1", Here: false));
        var copied = new List<string>();
        chrome.Repos.OnOpenPath = null;
        chrome.Repos.CopyText = copied.Add;
        Draw(chrome, screen, 1600f, 500f);

        Link(chrome, screen, "pil1").ShouldBeNull("nothing to click");
        var text = Arranged(chrome, screen, renderer, 1600f).Single(a => a.Node.Tooltip is { } tip && tip.Contains(Here, StringComparison.Ordinal));
        text.Node.Tooltip.ShouldBe(ownNode ? Here : PlaneLink.ElsewhereTip("DE1", Here));
        var (x, y) = (text.Bounds.X + text.Bounds.Width / 2f, text.Bounds.Y + text.Bounds.Height / 2f);
        var region = Regions(chrome)
            .Where(r => r.OnContextMenu is not null && x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height)
            .OrderBy(r => r.Width * r.Height).First();
        region.OnContextMenu.ShouldNotBeNull().Invoke(new PointerPress(x, y, MouseButton.Right, InputModifier.None, 1));

        chrome.Repos.Links.MenuItems.Select(i => i.Label).ShouldBe([PlaneLink.CopyPathLabel]);
        chrome.Repos.Links.MenuItems[0].OnChoose.ShouldNotBeNull()();
        copied.ShouldBe([Here]);
    }

    [Fact]
    public void HoveringALinkLeavesEveryOtherTextAndClickableRegionWhereItWas()
    {
        using var renderer = new RgbaImageRenderer(1600, 500);
        var (chrome, screen, _) = Open(renderer);
        var before = Arranged(chrome, screen, renderer, 1600f).Select(a => (a.Node.GetType(), a.Bounds)).ToList();
        var regions = Regions(chrome).Select(r => (r.X, r.Y, r.Width, r.Height)).ToList();
        var at = Link(chrome, screen, "pil1").ShouldNotBeNull();

        chrome.Repos.Pointer = (at.X + at.Width / 2f, at.Y + at.Height / 2f);
        Draw(chrome, screen, 1600f, 500f);

        // The regions are the hovered draw's own, read from what the renderer painted: Arranged builds a fresh tree, blind to the pointer.
        Regions(chrome).Select(r => (r.X, r.Y, r.Width, r.Height)).ToList().ShouldBe(regions);
        Arranged(chrome, screen, renderer, 1600f).Select(a => (a.Node.GetType(), a.Bounds)).ToList().ShouldBe(before);
    }

    [Fact]
    public void ALongFolderNameAtNarrowWidthKeepsItsWholePathOnHoverAndOverlapsNoText()
    {
        using var renderer = new RgbaImageRenderer(760, 500);
        var (chrome, screen, _) = Open(renderer, width: 760f);

        var arranged = Arranged(chrome, screen, renderer, 760f);
        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain($"Open /r/orbit/.claude/worktrees/{LongName} in the file manager");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        FlightPlaneLinkTests.CutWithItsMarkShowing(arranged, new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f), LongName, 760f);
    }

    [Fact]
    public void TheLinkColourReadsAgainstTheRowAndItsHoverFillInBothPalettes()
    {
        foreach (var palette in new[] { Palette.Standard, Palette.Night })
        {
            var ink = ReposView<RgbaImage>.PlaneInk(palette);
            Ratio(ink, palette.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5, "link on the worktree row");
            Ratio(ink, palette.RowHoverBg).ShouldBeGreaterThanOrEqualTo(4.5, "link on the row's hover fill");
        }
    }

    private static double Ratio(RGBAColor32 a, RGBAColor32 b)
    {
        double Lum(RGBAColor32 c)
        {
            static double Linear(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }
            return 0.2126 * Linear(c.Red) + 0.7152 * Linear(c.Green) + 0.0722 * Linear(c.Blue);
        }
        var (hi, lo) = (Math.Max(Lum(a), Lum(b)), Math.Min(Lum(a), Lum(b)));
        return (hi + 0.05) / (lo + 0.05);
    }
}
