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
    // The library button's fills: Accent is the lit one (the current choice, the open pill), Standard the plain one.
    private static readonly UiTheme Theme = UiThemes.Current;
    private static RGBAColor32? Lit => Theme.Controls.Accent.RestFill;
    private static RGBAColor32? Tint => Theme.Controls.Standard.RestFill;

    private static List<Layout.Node> Build(IssuePriority? current, bool open, bool busy = false) =>
        [.. PriorityPicker<object>.Nodes(current, open, busy, "ideas", "k1", () => { }, _ => { })];

    private static string Text(Layout.Node n) => FirstText(n) ?? "";

    // The word of a library button: the first text leaf in its row. Since DIR.Lib 11.134 a Builder.Button's label sits in a one-line Wrap
    // (it ends in an ellipsis when the room is short), one level under the row, so the walk looks through a Wrap as through a Stack.
    private static string? FirstText(Layout.Node n) => n switch
    {
        Layout.Node.Leaf { Content: Layout.Content.Text t } => t.Value,
        Layout.Node.Stack st => st.Children.Select(FirstText).FirstOrDefault(v => v is not null),
        Layout.Node.Wrap w => w.Children.Select(FirstText).FirstOrDefault(v => v is not null),
        _ => null,
    };

    private static string Action(Layout.Node n) => ((HitResult.ButtonHit)n.Hit.ShouldNotBeNull()).Action;

    [Fact]
    public void ClosedWithALevelNamesItAndAnArrowDown()
    {
        var nodes = Build(IssuePriority.High, open: false);
        nodes.Count.ShouldBe(1);
        Text(nodes[0]).ShouldBe("Priority: High ▾");
        Action(nodes[0]).ShouldBe("ideas:priority:k1");
        nodes[0].Background.ShouldBe(Tint);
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
        nodes[0].Background.ShouldBe(Lit);
        nodes.Skip(1).Where(n => n.Background == Lit).Select(Text).ShouldBe(["✓ Medium"]);
    }

    [Fact]
    public void OpenWithNoneLightsAndMarksTheClearChoice()
    {
        var nodes = Build(null, open: true);
        nodes.Skip(1).Where(n => n.Background == Lit).Select(Text).ShouldBe(["✓ " + PriorityPicker<object>.NoPriorityLabel]);
        nodes.Skip(1).Count(n => Text(n).StartsWith('✓')).ShouldBe(1);
    }

    [Fact]
    public void BusyShowsOnlyADeadNote()
    {
        var nodes = Build(IssuePriority.Low, open: true, busy: true);
        nodes.Count.ShouldBe(1);
        Text(nodes[0]).ShouldBe("Setting priority…");
        nodes[0].IsDisabled.ShouldBeTrue();
    }
}
