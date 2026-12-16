using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL1780: Home's Queue says each group's reason once, wrapped and never cut, then its flights as chips. In memory, CPU render: Home's tree is
/// arranged (as AdmissionViewsTests does) and its leaves, hits and tooltips read. The scenario builders are HomeQueueCaptureTests'.
/// </summary>
public sealed class HomeQueueGroupTests
{
    private static readonly DateTimeOffset Now = HomeQueueCaptureTests.Now;

    private static HomeScreen Home(FlightsScreen flights) =>
        new(flights, new SessionsScreen([], "t", Now), new JobsScreen([], "t", Now), CardsScreen.Empty);

    private static Layout.ArrangedNode<float>[] Arrange(HomeScreen home, float width = 1600)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new HomeView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        return [.. Layout.Engine.Arrange(view.Tree(home), new Rect<float>(0, 0, width, 6000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))];
    }

    private static Layout.ArrangedNode<float>[] Chips(Layout.ArrangedNode<float>[] arranged) =>
        [.. arranged.Where(a => a.Node.Hit is HitResult.ButtonHit { Action: { } act } && act.StartsWith("home:queued:", StringComparison.Ordinal))];

    private static string Code(Layout.ArrangedNode<float> a) => ((HitResult.ButtonHit)a.Node.Hit.ShouldNotBeNull()).Action["home:queued:".Length..];

    private static string Words(Layout.ArrangedNode<float>[] arranged) =>
        string.Concat(arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value));

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private static FlightsScreen With(IEnumerable<FlightRow> flights, Func<int, NodeMark?>? node = null)
    {
        var admission = HomeQueueCaptureTests.Admission();
        var lines = FlightLine.Build(flights, [], Now, [], admission);
        return new FlightsScreen([.. lines.Select((l, i) => node?.Invoke(i) is { } n ? l with { Node = n } : l)], "test", Now) { Admission = admission };
    }

    [Fact]
    public void NineFlightsInTwoGroupsDrawTwoReasonsEachOnceAndNineChipsInAdmissionOrder()
    {
        var home = Home(HomeQueueCaptureTests.TwoGroups());
        var arranged = Arrange(home);
        var words = Words(arranged);

        Count(words, HomeQueueCaptureTests.Limit71).ShouldBe(1);
        Count(words, HomeQueueCaptureTests.Limit98).ShouldBe(1);
        var chips = Chips(arranged);
        chips.Length.ShouldBe(9);
        chips.Select(Code).ShouldBe(home.QueueGroups.SelectMany(g => g.Members).Select(l => l.Code));
        // The node's name leads each reason.
        words.ShouldContain("SE1 · held");
    }

    [Fact]
    public void TheSameReasonOnTwoNodesDrawsTwoGroups()
    {
        var reasons = Enumerable.Range(0, 4).Select(i => HomeQueueCaptureTests.Flight(i, HomeQueueCaptureTests.Limit98));
        var home = Home(With(reasons, i => i % 2 == 0 ? HomeQueueCaptureTests.Se1 : HomeQueueCaptureTests.De1));

        home.QueueGroups.Count.ShouldBe(2);
        home.QueueGroups.Select(g => g.Node).ShouldBe(["se1", "de1"], ignoreOrder: true);
        var words = Words(Arrange(home));
        Count(words, HomeQueueCaptureTests.Limit98).ShouldBe(2);
        words.ShouldContain("SE1 · ");
        words.ShouldContain("DE1 · ");
    }

    [Fact]
    public void AGroupOfOneIsTodaysSingleRow()
    {
        var home = Home(With([HomeQueueCaptureTests.Flight(0, HomeQueueCaptureTests.Connected, IssuePriority.High)]));
        var arranged = Arrange(home);

        var rows = Chips(arranged);
        rows.Length.ShouldBe(1);
        Code(rows[0]).ShouldBe("PIL1700");
        var tip = rows[0].Node.Tooltip.ShouldNotBeNull();
        tip.ShouldContain("high · PIL1700 · ");
        tip.ShouldContain("Flight 0:");
        // One row of words, not a reason with a chip under it.
        arranged.Count(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds.Height > 0 && Words([a]).Contains("Queue", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Fact]
    public void MaxChipsCountsTheFlightsShownAndTheRestIsSaidOnce()
    {
        var home = Home(HomeQueueCaptureTests.ManyQueued());
        var arranged = Arrange(home);

        Chips(arranged).Length.ShouldBe(HomeScreen.MaxChips);
        var queued = home.QueueGroups.Sum(g => g.Members.Length);
        queued.ShouldBe(HomeScreen.MaxChips + 8);
        Count(Words(arranged), $"and {queued - HomeScreen.MaxChips} more on the Flights page").ShouldBe(1);
    }

    [Fact]
    public void EachChipOpensItsFlightCarriesItsTitleAndShowsItsPriorityMark()
    {
        var home = Home(HomeQueueCaptureTests.TwoGroups());
        var chips = Chips(Arrange(home));

        chips.Length.ShouldBe(9);
        foreach (var chip in chips)
        {
            var line = home.Flights.Lines.Single(l => l.Code == Code(chip));
            // An empty title would satisfy ShouldContain whatever the tooltip says, so the title must be real first.
            line.Title.ShouldNotBeNullOrWhiteSpace();
            chip.Node.Tooltip.ShouldNotBeNull().ShouldContain(line.Title);
        }
        // PIL1701 is the one at high: its chip's tooltip leads with the mark and the others' do not.
        chips.Single(c => Code(c) == "PIL1701").Node.Tooltip.ShouldNotBeNull().ShouldStartWith("high · PIL1701");
        chips.Where(c => Code(c) != "PIL1701").Select(c => c.Node.Tooltip.ShouldNotBeNull()).ShouldAllBe(t => !t.StartsWith("high", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("many-queued")]
    [InlineData("mixed-reasons")]
    public void ALongReasonWrapsAt700PxWithNoEllipsisAndNoTextOverText(string scenario)
    {
        var screen = scenario == "many-queued" ? HomeQueueCaptureTests.ManyQueued() : HomeQueueCaptureTests.MixedReasons();
        var arranged = Arrange(Home(screen), 700);
        var words = Words(arranged);

        words.ShouldNotContain("…");
        // many-queued shows twelve chips, so its Opus group is among the eight the page says are more; the Connected group is the long one drawn.
        var drawn = scenario == "many-queued" ? HomeQueueCaptureTests.Connected : HomeQueueCaptureTests.OpusSlot;
        words.Contains(drawn, StringComparison.Ordinal).ShouldBeTrue(words);
        // Nothing past the page's width, and no two text leaves drawn over each other.
        var texts = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds.Width > 0 && a.Bounds.Height > 0).ToArray();
        texts.ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= 700);
        for (var i = 0; i < texts.Length; i++)
        {
            for (var j = i + 1; j < texts.Length; j++)
            {
                var (a, b) = (texts[i].Bounds, texts[j].Bounds);
                var overlap = a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;
                overlap.ShouldBeFalse($"'{Words([texts[i]])}' over '{Words([texts[j]])}'");
            }
        }
    }

    [Fact]
    public void TheChipsOnARowShareOneHeightAndOneMiddle()
    {
        var chips = Chips(Arrange(Home(HomeQueueCaptureTests.TwoGroups()), 700));

        chips.Select(c => c.Bounds.Height).Distinct().Count().ShouldBe(1);
        foreach (var row in chips.GroupBy(c => c.Bounds.Y))
        {
            row.Select(c => c.Bounds.Y + c.Bounds.Height / 2).Distinct().Count().ShouldBe(1);
        }
    }

    [Fact]
    public void AChipRemovedFromAGroupsEndLeavesTheReasonAndTheChipsBeforeItWhereTheyWere()
    {
        var full = HomeQueueCaptureTests.TwoGroups();
        // PIL1704 ends the first group (five flights on Limit71): taking it away moves nothing before it.
        var fewer = full with { Lines = [.. full.Lines.Where(l => l.Code != "PIL1704")] };
        var before = Arrange(Home(full), 700);
        var after = Arrange(Home(fewer), 700);

        var kept = Chips(before).Where(c => Code(c) != "PIL1704" && int.Parse(Code(c)[3..]) < 1704).ToArray();
        foreach (var chip in kept)
        {
            Chips(after).Single(c => Code(c) == Code(chip)).Bounds.ShouldBe(chip.Bounds);
        }
        // The reason above the chips is where it was: every leaf up to the first chip.
        var firstChip = Array.FindIndex(before, a => a.Node.Hit is HitResult.ButtonHit { Action: { } x } && x.StartsWith("home:queued:", StringComparison.Ordinal));
        for (var i = 0; i < firstChip; i++)
        {
            after[i].Bounds.ShouldBe(before[i].Bounds);
        }
    }

    [Fact]
    public void TheFlightsPageStaysOneRowPerFlight()
    {
        var screen = HomeQueueCaptureTests.TwoGroups();
        screen.Lines.Count(l => l.Queued is not null).ShouldBe(9);
        screen.Lines.Select(l => l.Code).Distinct().Count().ShouldBe(9);
    }
}
