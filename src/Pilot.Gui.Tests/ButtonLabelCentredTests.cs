using System.Collections.Immutable;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1807: a button of a fixed width shows its label in the middle of it, in the pixel GUI (within 1 design unit) and in pilot-tui's
/// grid (within 1 cell). The label is read back from the arranged tree: the leaf with the label's text inside the button's bounds, its
/// drawn extent from its alignment and its measured width. Before DIR.Lib 11.139's Builder.Button width: and fill:, the call sites
/// widened the button with .WFixed( / .WStar( and the label sat at the left; these tests failed on those call sites.
/// </summary>
public sealed class ButtonLabelCentredTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(3);
    private static readonly NodeMark Here = new("a", "a", "SE1", true);
    private static readonly NodeMark Other = new("b", "b", "LE1", false);
    private const string Kept = "## Needs you\n- Card c12: PR #7 waits for your merge.";
    private const int Width = 1280;
    private const int Height = 1200;

    private static SummaryRow Row(long tokens = 8213, double? cost = 0.0041, string? notFollowing = null) =>
        new() { Scope = SummaryRow.FleetScope, Markdown = Kept, MadeAt = Now.AddMinutes(-12), Tokens = tokens, Cost = cost, NotFollowing = notFollowing };

    private static SummaryShelf Shelf(NodeMark[] marks, NodeMark node, SummaryRow row) =>
        new(marks, new Dictionary<(string, string), SummaryRow> { [(node.Key, row.Scope)] = row });

    private static PilotChrome<RgbaImage> NewChrome(RgbaImageRenderer renderer)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Cards.Clock = () => Now;
        chrome.PullRequests.OnRefresh = _ => Task.CompletedTask;
        return chrome;
    }

    private static HomeScreen HomeOf(PageData data, IReadOnlyList<MachineLine>? machines = null) =>
        new(data.Flights, data.Sessions, data.Jobs, data.Cards, machines);

    /// <summary>How a button is found: by its hit's action prefix, or (a disabled one has no hit) by its label's leaf and the button-wide box around it.</summary>
    private sealed record Target(string Label, string? ActionPrefix, float? DisabledWidth = null, bool MayEndInEllipsis = false);

    /// <summary>The gaps, as (left, right), between a button's box and the label drawn in it, in the context's own unit.</summary>
    private static (double Left, double Right) Gaps<T>(ImmutableArray<Layout.ArrangedNode<T>> arranged, Layout.IMeasureContext<T> context, Target target)
        where T : struct, System.Numerics.INumber<T>
    {
        // A chip too long for its column ends in an ellipsis with the whole label on hover (the UI checklist's rule): it is the one label allowed to be cut.
        bool Shows(string v) => v == target.Label || (target.MayEndInEllipsis && v.EndsWith('…') && target.Label.StartsWith(v[..^1], StringComparison.Ordinal));
        var leaves = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && Shows(t.Value)).ToList();
        leaves.Count.ShouldBeGreaterThan(0, $"no leaf with the label '{target.Label}' in {(context.IsCellGrid ? "the cell grid" : "pixels")}: it is cut or wrapped there; "
            + string.Join(" | ", arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).Where(v => v.StartsWith("Refresh", StringComparison.Ordinal))));
        Layout.ArrangedNode<T> button;
        Layout.ArrangedNode<T> leaf;
        if (target.ActionPrefix is { } prefix)
        {
            // Several buttons share a prefix (the chips of Home's machine rows): the one that holds the label.
            button = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action.StartsWith(prefix, StringComparison.Ordinal)
                && leaves.Any(l => Inside(a.Bounds, l.Bounds)));
            leaf = leaves.First(l => Inside(button.Bounds, l.Bounds));
        }
        else
        {
            leaf = leaves[0];
            button = arranged.Where(a => a.Node is not Layout.Node.Leaf && Inside(a.Bounds, leaf.Bounds) && Math.Abs(Convert.ToDouble(a.Bounds.Width) - Convert.ToDouble(context.ToSurfaceX(target.DisabledWidth.ShouldNotBeNull().Value))) < 1.5)
                .OrderBy(a => Convert.ToDouble(a.Bounds.Width)).First();
        }
        var text = (Layout.Content.Text)((Layout.Node.Leaf)leaf.Node).Content;
        var wide = Convert.ToDouble(context.MeasureText(text.Value.AsSpan(), text.FontSize).Width);
        double x = Convert.ToDouble(leaf.Bounds.X), w = Convert.ToDouble(leaf.Bounds.Width);
        var start = text.HAlign switch
        {
            TextAlign.Center => x + (w - wide) / 2,
            TextAlign.Far => x + w - wide,
            _ => x,
        };
        double bx = Convert.ToDouble(button.Bounds.X), bw = Convert.ToDouble(button.Bounds.Width);
        if (text.Value != target.Label)
        {
            button.Node.Tooltip.ShouldBe(target.Label, "a cut label carries its whole text on hover");
        }
        // The label is whole: it is never wider than the room it was given.
        wide.ShouldBeLessThanOrEqualTo(w + 0.5, $"'{target.Label}' is cut: {wide} in {w}");
        return (start - bx, bx + bw - (start + wide));
    }

    private static bool Inside<T>(Rect<T> outer, Rect<T> inner) where T : struct, System.Numerics.INumber<T> =>
        inner.X >= outer.X && inner.Y >= outer.Y && inner.X + inner.Width <= outer.X + outer.Width && inner.Y + inner.Height <= outer.Y + outer.Height;

    private static void Centred(Layout.Node tree, RgbaImageRenderer renderer, Target target)
    {
        var pixels = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);
        var (left, right) = Gaps(Layout.Engine.Arrange(tree, new Rect<float>(0, 0, Width, Height), pixels), pixels, target);
        Math.Abs(left - right).ShouldBeLessThanOrEqualTo(1.0, $"pixels: '{target.Label}' has {left} left and {right} right");
        var columns = Width / 8;
        var cells = CellMeasureContext.PixelAuthored;
        var (cl, cr) = Gaps(Layout.Engine.Arrange(tree, new Rect<int>(0, 0, columns, 60), cells), cells, target);
        Math.Abs(cl - cr).ShouldBeLessThanOrEqualTo(1.0, $"cells: '{target.Label}' has {cl} left and {cr} right");
    }

    public static TheoryData<string> SummaryStates => ["up", "cost", "tokens", "call", "running", "watchonly"];

    [Theory]
    [MemberData(nameof(SummaryStates))]
    public void TheSummaryRefreshShowsItsLabelInTheMiddle(string state)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        using var renderer = new RgbaImageRenderer(Width, Height);
        var chrome = NewChrome(renderer);
        var down = "the watchtower is down (no running process)";
        chrome.Summaries.Send = _ => new TaskCompletionSource<string?>().Task;
        chrome.Summaries.Track = (run, why) => _ = run();
        chrome.Summaries.Shelf = state switch
        {
            "up" or "running" => Shelf([Here], Here, Row()),
            "cost" => Shelf([Here], Here, Row(notFollowing: down)),
            "tokens" => Shelf([Here], Here, Row(cost: null, notFollowing: down)),
            "call" => Shelf([Here], Here, Row(tokens: 0, cost: null, notFollowing: down)),
            _ => Shelf([Here, Other], Other, Row()),
        };
        if (state == "watchonly")
        {
            chrome.Summaries.CanSteer = n => n?.Here ?? true;
            chrome.Nodes.Choices = chrome.Summaries.Shelf.Marks;
            chrome.Nodes.Pick(Other.Key, InputModifier.None);
        }
        chrome.Show(PilotPage.Home);
        var data = PageData.For("sample");
        var bounds = new RectF32(0, 0, Width, Height);
        chrome.Render(data.Sessions, data.Flights, null, data.Jobs, null, null, null, bounds);
        if (state == "running")
        {
            var regions = new List<ClickableRegion>();
            chrome.Home.CollectPaintedRegions(regions);
            regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action.StartsWith("summary:", StringComparison.Ordinal)).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
            chrome.Render(data.Sessions, data.Flights, null, data.Jobs, null, null, null, bounds);
        }
        var tree = chrome.Home.Tree(HomeOf(data));
        var arranged = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, Width, Height), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        // The label is whatever the card drew: the one text leaf of the button's width box that starts with Refresh.
        var label = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>()
            .Select(t => t.Value).First(v => v.StartsWith("Refresh", StringComparison.Ordinal));
        var target = state == "watchonly"
            ? new Target(label, null, SummaryCard.ButtonWidth)
            : new Target(label, "summary:") ;
        // A running button is the library's disabled one too: no hit.
        if (state == "running")
        {
            target = new Target(label, null, SummaryCard.ButtonWidth);
        }
        Centred(tree, renderer, target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThePullRequestsRefreshShowsItsLabelInTheMiddle(bool running)
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        using var renderer = new RgbaImageRenderer(Width, Height);
        var chrome = NewChrome(renderer);
        var pending = new TaskCompletionSource();
        chrome.PullRequests.OnRefresh = _ => pending.Task;
        chrome.Show(PilotPage.PullRequests);
        if (running)
        {
            _ = chrome.PullRequests.RefreshAsync();
        }
        var data = PageData.For("sample");
        Centred(chrome.PullRequests.Tree(data.PullRequests.ShouldNotBeNull(), Width), renderer, new Target(running ? "Refreshing…" : "Refresh", "prs:refresh"));
        pending.TrySetResult();
    }

    [Fact]
    public void TheAboutQuestionMarkShowsItsLabelInTheMiddle()
    {
        using var renderer = new RgbaImageRenderer(Width, Height);
        var chrome = NewChrome(renderer);
        Centred(chrome.About.Button(), renderer, new Target("?", "about:toggle"));
    }

    [Fact]
    public void AHomeOwnerChipShowsItsLabelInTheMiddleWhetherShortOrLong()
    {
        PageTime.Zone = TimeZoneInfo.Utc;
        var data = PageData.For("sample");
        var live = data.Sessions.Lines.Where(l => l.IsLive).OrderBy(l => l.Row.Name.Length).ToList();
        var job = data.Jobs.Lines.FirstOrDefault(l => l.Live);
        var machine = new MachineRow
        {
            SampledAt = Live.At, CpuPercent = 34, Cores = 16, MemoryUsed = 21L << 30, MemoryTotal = 32L << 30,
            Processes =
            [
                new() { Pid = 4012, Name = "claude", CpuPercent = 11.4, MemoryBytes = 1_500_000_000, Owner = live.First().Row.Name },
                new() { Pid = 4013, Name = "claude", CpuPercent = 9.1, MemoryBytes = 1_200_000_000, Owner = live.Last().Row.Name },
            ],
        };
        var home = HomeOf(data, [new MachineLine(null, machine)]);
        using var renderer = new RgbaImageRenderer(Width, Height);
        var chrome = NewChrome(renderer);
        chrome.Show(PilotPage.Home);
        var tree = chrome.Home.Tree(home);
        foreach (var line in new[] { live.First(), live.Last() })
        {
            var label = home.OwnerChip(home.Machines.ShouldNotBeNull()[0], machine.Processes.ShouldNotBeNull()[line == live.First() ? 0 : 1]).ShouldNotBeNull().Label;
            Centred(tree, renderer, new Target(label, "home:machine:", MayEndInEllipsis: true));
        }
    }
}
