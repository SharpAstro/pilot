using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The shared priority dropdown (PIL1491): its words, its action ids and which choice is lit, over the nodes it builds, in memory.</summary>
public sealed class PriorityPickerTests
{
    private static readonly (RGBAColor32 Bg, RGBAColor32 Hover) Tint = (new RGBAColor32(1, 1, 1, 255), new RGBAColor32(2, 2, 2, 255));
    private static readonly (RGBAColor32 Bg, RGBAColor32 Hover) Lit = (new RGBAColor32(9, 9, 9, 255), new RGBAColor32(8, 8, 8, 255));

    private static List<Layout.Node> Build(IssuePriority? current, bool open, bool busy = false) =>
        [.. PriorityPicker<object>.Nodes(current, open, busy, "ideas", "k1", () => { }, _ => { }, Tint, Lit, new RGBAColor32(255, 255, 255, 255))];

    private static string Text(Layout.Node n) => ((Layout.Content.Text)((Layout.Node.Leaf)n).Content).Value;

    private static string Action(Layout.Node n) => ((HitResult.ButtonHit)n.Hit!).Action;

    [Fact]
    public void ClosedWithALevelNamesItAndAnArrowDown()
    {
        var nodes = Build(IssuePriority.High, open: false);
        nodes.Count.ShouldBe(1);
        Text(nodes[0]).ShouldBe("Priority: High ▾");
        Action(nodes[0]).ShouldBe("ideas:priority:k1");
        nodes[0].Background.ShouldBe(Tint.Bg);
    }

    [Fact]
    public void ClosedWithNoneSaysPriorityAndAnEllipsis()
    {
        var nodes = Build(null, open: false);
        nodes.Count.ShouldBe(1);
        Text(nodes[0]).ShouldBe("Priority…");
    }

    [Fact]
    public void OpenListsTheFourLevelsAndTheClearChoiceWithTheCurrentOneLit()
    {
        var nodes = Build(IssuePriority.Medium, open: true);
        // The current choice carries a mark as well as the lit fill, so colour does not tell it alone.
        nodes.Select(Text).ShouldBe(["Priority: Medium ▴", "Urgent", "High", "✓ Medium", "Low", PriorityPicker<object>.NoPriorityLabel]);
        nodes.Select(Action).ShouldBe(["ideas:priority:k1", "ideas:priority-urgent:k1", "ideas:priority-high:k1", "ideas:priority-medium:k1", "ideas:priority-low:k1", "ideas:priority-none:k1"]);
        nodes[0].Background.ShouldBe(Lit.Bg);
        nodes.Skip(1).Where(n => n.Background == Lit.Bg).Select(Text).ShouldBe(["✓ Medium"]);
    }

    [Fact]
    public void OpenWithNoneLightsAndMarksTheClearChoice()
    {
        var nodes = Build(null, open: true);
        nodes.Skip(1).Where(n => n.Background == Lit.Bg).Select(Text).ShouldBe(["✓ " + PriorityPicker<object>.NoPriorityLabel]);
        nodes.Skip(1).Count(n => Text(n).StartsWith('✓')).ShouldBe(1);
    }

    [Fact]
    public void BusyShowsOnlyADeadNote()
    {
        var nodes = Build(IssuePriority.Low, open: true, busy: true);
        nodes.Count.ShouldBe(1);
        Text(nodes[0]).ShouldBe("Setting priority…");
        nodes[0].Hit.ShouldBeNull();
    }
}
