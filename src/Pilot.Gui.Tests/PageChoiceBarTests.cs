using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// The PR page's filter row and the Spend page's window row (PIL1728): each one joined accent bar, drawn by the same shared builder as the node
/// bars (NodeFilter.Bar, DIR.Lib Segmented in SegmentedLook.Accent), keeping its hits (<c>prs:filter:*</c>, <c>spend:window:*</c>), a click picks,
/// the PR filter is cleared by clicking the chosen segment again, segment widths do not change with the choice, and the bar shares height and
/// middle with what is beside it. CPU-rendered from fakes; nothing waits on a clock.
///
/// Every other one-of-few HeaderPill row was searched for (src/Pilot.Ui): none is left. What stays a button or switch: Refresh, Sync, Archive
/// landed, Clear, Open transcript, Jump to end, Fleet chat, the chat's restart confirm pair, New watchtower and Start it now (actions); ReposView "All repos"
/// and SessionsView "Show archived" (on/off switches); SessionsView.NodeButton (an action on a node); the PriorityPicker (a dropdown menu of a
/// row's field, not a header row, which opens a list).
/// </summary>
public sealed class PageChoiceBarTests
{
    private static readonly DateTimeOffset Now = PageData.Now;
    private static readonly string[] PrActions = ["prs:filter:mine", "prs:filter:flights", "prs:filter:needs-me"];
    private static readonly string[] SpendActions = ["spend:window:5h", "spend:window:today", "spend:window:week"];

    private static PilotChrome<RgbaImage> ChromeOn(RgbaImageRenderer renderer, PilotPage page, bool night, int nodes)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Cards.Clock = () => Now;
        chrome.Night.On = night;
        chrome.PullRequests.OnRefresh = _ => Task.CompletedTask;
        chrome.Nodes.Choices = new[]
        {
            new NodeMark("node.sock", "node.sock", "SE1", true),
            new NodeMark("10.0.0.9:47731", "10.0.0.9:47731", "DE1", false),
            new NodeMark("10.0.0.10:47731", "10.0.0.10:47731", "LE1", false),
        }.Take(nodes).ToList();
        chrome.Show(page);
        return chrome;
    }

    private static void Draw(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, float width, float height)
    {
        var data = PageData.For("sample");
        // The page itself, at the origin (as its arranged tree is), so a segment's bounds are where its pixels are.
        renderer.Surface.Clear(chrome.Night.On ? Palette.Night.HeaderBg : Palette.Standard.HeaderBg);
        if (chrome.Page == PilotPage.Spend)
        {
            chrome.Spend.Render(data.Spend, new RectF32(0, 0, width, height));
        }
        else
        {
            chrome.PullRequests.Render(data.PullRequests, new RectF32(0, 0, width, height));
        }
    }

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, float width, float height)
    {
        Draw(chrome, renderer, width, height);
        var data = PageData.For("sample");
        var tree = chrome.Page == PilotPage.Spend ? chrome.Spend.Tree(data.Spend) : chrome.PullRequests.Tree(data.PullRequests, width);
        return Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    private static Rect<float> Segment(ImmutableArray<Layout.ArrangedNode<float>> arranged, string action)
    {
        var found = arranged.Where(a => HeaderBar.Is(a.Node, action)).ToList();
        found.Count.ShouldBe(1, action);
        return found[0].Bounds;
    }

    private static void Click(ImmutableArray<Layout.ArrangedNode<float>> arranged, string action)
    {
        var node = arranged.Single(a => HeaderBar.Is(a.Node, action)).Node;
        (node.OnClick ?? throw new InvalidOperationException($"{action} has no click")).Invoke(InputModifier.None);
    }

    private static bool Seen(RgbaImageRenderer renderer, Rect<float> r, RGBAColor32 color, int width)
    {
        var pixels = renderer.Surface.Pixels;
        for (var y = (int)r.Y; y < (int)(r.Y + r.Height); y++)
        {
            for (var x = (int)r.X; x < (int)(r.X + r.Width); x++)
            {
                var i = (y * width + x) * 4;
                if (pixels[i] == color.Red && pixels[i + 1] == color.Green && pixels[i + 2] == color.Blue)
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static void AssertJoinedAccentBar(RgbaImageRenderer renderer, ImmutableArray<Layout.ArrangedNode<float>> arranged, string[] actions, string chosen, bool night, int width)
    {
        var palette = night ? Palette.Night : Palette.Standard;
        var style = UiThemes.For(palette).Controls.SegmentedAccentOrDerived;
        var rects = actions.Select(a => Segment(arranged, a)).ToList();
        for (var i = 1; i < rects.Count; i++)
        {
            (rects[i].X - (rects[i - 1].X + rects[i - 1].Width)).ShouldBeLessThanOrEqualTo(6f, "joined, not separate pills");
        }
        var chosenRect = Segment(arranged, chosen);
        var other = Segment(arranged, actions.First(a => a != chosen));
        Seen(renderer, chosenRect, style.ChosenFill, width).ShouldBeTrue("the chosen accent fill is drawn");
        Seen(renderer, other, style.TintFill, width).ShouldBeTrue("an unchosen segment's tint is drawn");
        Contrast.Ratio(style.ChosenInk, style.ChosenFill).ShouldBeGreaterThanOrEqualTo(4.5);
        Contrast.Ratio(style.TintInk, style.TintFill).ShouldBeGreaterThanOrEqualTo(4.5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePullRequestFilterIsTheSharedAccentBarWithItsHitsKeptAndTheChosenOneLit(bool night)
    {
        const int width = 1280;
        using var renderer = new RgbaImageRenderer(width, 400u);
        var chrome = ChromeOn(renderer, PilotPage.PullRequests, night, 2);
        chrome.PullRequests.Filter = PullRequestFilter.Flights;

        var arranged = Arrange(chrome, renderer, width, 400);
        AssertJoinedAccentBar(renderer, arranged, PrActions, "prs:filter:flights", night, width);
        arranged.Single(a => HeaderBar.Is(a.Node, "prs:filter:mine")).Node.Tooltip.ShouldBe("Show only Mine");
        arranged.Single(a => HeaderBar.Is(a.Node, "prs:filter:flights")).Node.Tooltip.ShouldBe("Showing only Flights; click again to show every pull request");
    }

    [Fact]
    public void AClickPicksAFilterAndTheChosenOneClickedAgainClearsItWithoutMovingASegment()
    {
        const int width = 1280;
        using var renderer = new RgbaImageRenderer(width, 400u);
        var chrome = ChromeOn(renderer, PilotPage.PullRequests, false, 1);
        var page = chrome.PullRequests;

        var arranged = Arrange(chrome, renderer, width, 400);
        var before = PrActions.Select(a => Segment(arranged, a)).ToList();
        Click(arranged, "prs:filter:mine");
        page.Filter.ShouldBe(PullRequestFilter.Mine);

        arranged = Arrange(chrome, renderer, width, 400);
        Click(arranged, "prs:filter:needs-me");
        page.Filter.ShouldBe(PullRequestFilter.NeedsMe);

        arranged = Arrange(chrome, renderer, width, 400);
        PrActions.Select(a => Segment(arranged, a)).ShouldBe(before, "widths and places do not change with the choice");

        Click(arranged, "prs:filter:needs-me");
        page.Filter.ShouldBeNull();
        arranged = Arrange(chrome, renderer, width, 400);
        PrActions.Select(a => Segment(arranged, a)).ShouldBe(before);
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1600)]
    public void ThePullRequestBarSharesHeightAndMiddleWithTheSearchBoxAndRefresh(int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 400u);
        var chrome = ChromeOn(renderer, PilotPage.PullRequests, false, 2);
        chrome.PullRequests.Filter = PullRequestFilter.Mine;

        var arranged = Arrange(chrome, renderer, width, 400);
        var search = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.TextInput }).Bounds;
        var refresh = Segment(arranged, "prs:refresh");
        foreach (var action in PrActions)
        {
            var seg = Segment(arranged, action);
            // A segment fills the bar inside the bar's 1-unit ring, so the bar itself is the search box's height.
            (seg.Y - 1f, seg.Height + 2f).ShouldBe((search.Y, search.Height), action);
            (seg.Y + seg.Height / 2f).ShouldBe(search.Y + search.Height / 2f, 0.5f, action);
        }
        refresh.Width.ShouldBe(PullRequestsView<RgbaImage>.RefreshWidth, "Refresh keeps its fixed width");
        refresh.Height.ShouldBe(search.Height);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSpendWindowIsTheSharedAccentBarWithItsHitsAndTooltipsKept(bool night)
    {
        const int width = 1280;
        using var renderer = new RgbaImageRenderer(width, 400u);
        var chrome = ChromeOn(renderer, PilotPage.Spend, night, 2);

        var arranged = Arrange(chrome, renderer, width, 400);
        AssertJoinedAccentBar(renderer, arranged, SpendActions, "spend:window:today", night, width);
        arranged.Single(a => HeaderBar.Is(a.Node, "spend:window:5h")).Node.Tooltip.ShouldBe("Spend over the last 5 hours");
        arranged.Single(a => HeaderBar.Is(a.Node, "spend:window:week")).Node.Tooltip.ShouldBe("Spend over this 7-day window");
    }

    [Fact]
    public void AClickOnASpendWindowPicksItAndAsksTheHostWithoutMovingASegment()
    {
        const int width = 1280;
        using var renderer = new RgbaImageRenderer(width, 400u);
        var chrome = ChromeOn(renderer, PilotPage.Spend, false, 2);
        var asked = new List<string>();
        chrome.Spend.OnWindow = asked.Add;

        var arranged = Arrange(chrome, renderer, width, 400);
        var before = SpendActions.Select(a => Segment(arranged, a)).ToList();
        Click(arranged, "spend:window:week");
        chrome.Spend.Window.ShouldBe("week");
        asked.ShouldBe(["week"]);

        arranged = Arrange(chrome, renderer, width, 400);
        SpendActions.Select(a => Segment(arranged, a)).ShouldBe(before, "widths and places do not change with the choice");
    }

    [Theory]
    [InlineData(480)]
    [InlineData(1600)]
    public void TheSpendWindowBarSharesHeightAndMiddleWithTheNodeBarBesideIt(int width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 400u);
        var chrome = ChromeOn(renderer, PilotPage.Spend, false, 3);

        var arranged = Arrange(chrome, renderer, width, 400);
        var node = Segment(arranged, "nodes:all");
        foreach (var action in SpendActions)
        {
            var seg = Segment(arranged, action);
            // Two bars on one line: where they share a line they share height and middle; where the narrow header wraps, each is as tall as the other.
            seg.Height.ShouldBe(node.Height, 0.5f, action);
            if (Math.Abs(seg.Y - node.Y) < node.Height)
            {
                (seg.Y + seg.Height / 2f).ShouldBe(node.Y + node.Height / 2f, 0.5f, action);
            }
        }
    }
}
