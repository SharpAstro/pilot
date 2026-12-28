using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot#2229: the job a stray card names is a link to it. The card's subject is the process, so the id is read from its words, once: where the title
/// or the summary first names it, else in a small row of its own. The route the click takes is <see cref="JobCardLinkTests"/>'s.
/// </summary>
public sealed class StrayJobLinkTests
{
    private const string Detail = "still running 5m after job j5 ended (its parent)\nProcess 18244 (dotnet) of job j5, started 2026-12-29 01:00Z, running 5m. Command line: dotnet exec x.dll. Kill command: taskkill /F /PID 18244";

    private static CardRow Card(string kind, string title, string? summary = null, string detail = "d", CardBin bin = CardBin.ForYou) => new()
    {
        Id = "c1", Bin = bin, Kind = kind, Subject = "process:18244@638712000000000000", Title = title, Summary = summary, Detail = detail,
        At = Live.At, State = CardState.Open,
    };

    private static (CardsView<RgbaImage> View, List<string> Opened) View(RgbaImageRenderer renderer)
    {
        var opened = new List<string>();
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
        view.OnJob = (_, job) => opened.Add(job);
        return (view, opened);
    }

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange(Layout.Node tree, RgbaImageRenderer renderer) =>
        Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 420, 3000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static readonly HitResult.ButtonHit JobHit = new("card:c1:job");

    private static string[] LinkWords(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Where(a => a.Node.Hit == JobHit).Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value.Trim() : null).OfType<string>()];

    [Theory]
    [InlineData("stray-process", "Stray dotnet 18244 of job j20007 is still running", "Press the button: still running after job j20007 ended", "j20007")]
    [InlineData("stray-killed", "Ended stray dotnet 18244 of job j20007", null, "j20007")]
    [InlineData("busy-process", "dotnet 9120 has computed without a break for 45m", "Process 9120 (dotnet), of job j39: it computes on.", "j39:")]
    public void TheIdInTheTitleOrTheSummaryIsTheOneLinkAndOpensTheJob(string kind, string title, string? summary, string word)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (view, opened) = View(renderer);
        var arranged = Arrange(view.PanelCard(Card(kind, title, summary), null), renderer);

        LinkWords(arranged).ShouldBe([word]);
        arranged.First(a => a.Node.Hit == JobHit).Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        opened.ShouldBe([word.TrimEnd(':')]);
    }

    [Fact]
    public void WhereOnlyTheDetailNamesTheJobASmallRowIsTheLink()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (view, opened) = View(renderer);
        var card = Card("busy-process", "dotnet 9120 has computed without a break for 45m", "It computes on.", Detail);

        var arranged = Arrange(view.PanelCard(card, null), renderer);

        LinkWords(arranged).ShouldBe(["job j5"]);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.First(a => a.Node.Hit == JobHit).Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        opened.ShouldBe(["j5"]);
    }

    [Theory]
    [InlineData("stray-process", "Stray dotnet 18244 of session de1-pil1-x is still running", "Press the button: still running after session de1-pil1-x ended")]
    [InlineData("job-kept-ended", "the node kept a process of job j7", "of job j7")]
    public void AStrayOfASessionAndAnyOtherCardHaveNoLinkEvenWhereTheCommandLineSaysAJob(string kind, string title, string summary)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (view, _) = View(renderer);
        var card = Card(kind, title, summary, "Process 18244 (dotnet) of session de1-pil1-x, started now. Command line: claude \"fix the output of job j5\". Kill command: x");

        LinkWords(Arrange(view.PanelCard(card, null), renderer)).ShouldBeEmpty();
    }

    [Fact]
    public void WithNoPageForJobsTheWordsStayWords()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };

        LinkWords(Arrange(view.PanelCard(Card("stray-process", "Stray dotnet 18244 of job j7 is still running"), null), renderer)).ShouldBeEmpty();
    }

    [Fact]
    public void APressOnTheIdOfACutTitleOpensTheJobAndDoesNotUnfoldTheTitle()
    {
        using var renderer = new RgbaImageRenderer(420, 1200);
        var (view, opened) = View(renderer);
        var title = "Stray testhost.net10.0 18244 of job j20007 is still running after a long while";
        view.Render(CardsScreen.From([Card("stray-process", title)]), new RectF32(0, 0, 420, 1200));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        var id = regions.First(r => r.Result == JobHit);

        // The press goes to the last region painted over the point: the id's own, not the fold's around the title.
        var (x, y) = (id.X + id.Width / 2, id.Y + id.Height / 2);
        var top = regions.Last(r => x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height);
        top.Result.ShouldBe(JobHit);
        top.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        opened.ShouldBe(["j20007"]);
        regions.ShouldContain(r => r.Result == new HitResult.ButtonHit("card:c1:titletext"));
    }

    [Fact]
    public void TheHandledLineAndTheClosedRowOfAnEndedStrayHaveTheLink()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (view, opened) = View(renderer);
        var card = Card("stray-killed", "Ended stray dotnet 18244 of job j20007", bin: CardBin.Handled);

        var panel = Arrange(view.Tree(CardsScreen.From([card])), renderer);
        LinkWords(panel).ShouldBe(["j20007"]);
        var closed = Arrange(view.FullCard(card with { State = CardState.Closed }, null, closed: true), renderer);
        LinkWords(closed).ShouldBe(["j20007"]);
        closed.First(a => a.Node.Hit == JobHit).Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        opened.ShouldBe(["j20007"]);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(160)]
    public void InATerminalTheIdIsALinkThatCanBePressed(int columns)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (view, opened) = View(renderer);
        var arranged = Layout.Engine.Arrange(view.Tree(CardsScreen.From([Card("stray-process", "Stray dotnet 18244 of job j20007 is still running")])),
            new Rect<int>(0, 0, columns, 200), CellMeasureContext.PixelAuthored);

        var link = arranged.First(a => a.Node.Hit == JobHit);
        link.Bounds.Width.ShouldBeGreaterThan(0);
        link.Node.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        opened.ShouldBe(["j20007"]);
    }
}
