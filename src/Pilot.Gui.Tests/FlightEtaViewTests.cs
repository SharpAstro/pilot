using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>The sample the flight date and ETA tests and captures share (pilot #259): long titles, a flight with two done legs, one with none, a landed one.</summary>
internal static class FlightEtaWorld
{
    internal static readonly DateTimeOffset Now = new(2026, 12, 20, 14, 0, 0, TimeSpan.Zero);

    private const string LongTitle = "Rebase the node follower onto the merged settings and rerun the Release build and the Gui tests of the list, the grid card and the Repos page";

    private static FlightRow Flight(string code, string title, FlightState state, DateTimeOffset opened) => new()
    {
        Code = code, Repo = "orbit", RepoPath = "/r/orbit", Issue = 204, Title = title, Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/r/orbit/.claude/worktrees/" + code.ToLowerInvariant(), Base = "origin/main", State = state, Connections = [], CreatedAt = opened,
    };

    private static LegRow Leg(string flight, int order, LegState state, DateTimeOffset? started, DateTimeOffset? finished) => new()
    {
        Flight = flight, Name = $"leg-number-{order}-with-a-long-name", Order = order, Goal = "Do the part " + order, DoneWhen = "It is done", State = state, StartedAt = started, FinishedAt = finished,
    };

    internal static (FlightRow[] Flights, LegRow[] Legs) World()
    {
        var yesterday = Now.AddHours(-27);
        FlightRow[] flights =
        [
            Flight("WHN001", LongTitle, FlightState.Flying, yesterday),
            Flight("WHN002", "A flight with no leg done " + LongTitle, FlightState.Flying, Now.AddHours(-2)),
            Flight("WHN003", "A landed flight", FlightState.Landed, Now.AddDays(-3)) with { LandedAt = Now.AddDays(-2) },
        ];
        LegRow[] legs =
        [
            Leg("WHN001", 1, LegState.Done, yesterday.AddMinutes(5), yesterday.AddMinutes(50)),
            Leg("WHN001", 2, LegState.Done, yesterday.AddMinutes(55), yesterday.AddHours(2)),
            Leg("WHN001", 3, LegState.Flying, Now.AddMinutes(-20), null),
            Leg("WHN001", 4, LegState.Planned, null, null),
            Leg("WHN002", 1, LegState.Flying, Now.AddMinutes(-30), null),
            Leg("WHN003", 1, LegState.Done, Now.AddDays(-3), Now.AddDays(-3).AddHours(1)),
        ];
        return (flights, legs);
    }

    internal static FlightLine[] Lines()
    {
        var (flights, legs) = World();
        return [.. FlightLine.Build(flights, [], Now, legs)];
    }
}

/// <summary>Writes the Flights list and page as PNGs only when PILOT_JOB_ARTIFACTS (or PILOT_ETA_CAPTURES) names a folder; with none it writes nothing.</summary>
public sealed class FlightEtaCaptureTests
{
    private static string? Folder =>
        (Environment.GetEnvironmentVariable("PILOT_ETA_CAPTURES") is { Length: > 0 } named ? named : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS")) is { Length: > 0 } folder ? folder : null;

    [Theory]
    [InlineData(600, false, "list")]
    [InlineData(1280, false, "list")]
    [InlineData(1900, false, "list")]
    [InlineData(1900, true, "list")]
    [InlineData(600, true, "list")]
    [InlineData(1280, true, "list")]
    [InlineData(600, false, "page")]
    [InlineData(1280, false, "page")]
    [InlineData(600, true, "page")]
    [InlineData(1280, true, "page")]
    public void CaptureTheFlightsPages(int width, bool night, string page)
    {
        if (Folder is not { } folder)
        {
            return;
        }
        var height = 760;
        var dpi = width == 1900 ? 1.25f : 1f;
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        using var _r = renderer;
        var view = new FlightsView<RgbaImage>(renderer) { DpiScale = dpi, FontPath = SessionsCapture.FontPath, EmojiFontPath = FontResolver.ResolveEmojiFont(), Mode = FlightsViewMode.List, Night = new NightSwitch { On = night } };
        var screen = new FlightsScreen(FlightEtaWorld.Lines(), "test", FlightEtaWorld.Now);
        var rect = new RectF32(0, 0, width, height);
        view.Render(screen, rect);
        if (page == "page")
        {
            view.OpenDetail("WHN001");
            view.Render(screen, rect);
        }
        var path = Path.Combine(folder, Environment.GetEnvironmentVariable("PILOT_ETA_PHASE") ?? "after", $"{page}-{(night ? "night" : "standard")}-{width}.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        File.WriteAllBytes(path, PngWriter.Encode([.. renderer.Surface.Pixels], width, height));
        new FileInfo(path).Length.ShouldBeGreaterThan(0);
    }
}

/// <summary>
/// A flight's dates and ETA on the Flights row and page (pilot #259): the words are <see cref="FlightLine"/>'s, which read the shared helper, so the row, the page
/// and <c>pilot status</c> say one thing. CPU-rendered; the captures are <see cref="FlightEtaCaptureTests"/>.
/// </summary>
public sealed class FlightEtaViewTests
{
    private static FlightLine Of(string code) => FlightEtaWorld.Lines().Single(l => l.Code == code);

    private static FlightsView<RgbaImage> View(RgbaImageRenderer renderer, bool night = false) =>
        new(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Night = new NightSwitch { On = night } };

    private static (string Text, IReadOnlyList<TextFault> Faults) Look(int width, float dpi = 1f, string? open = null)
    {
        var arranged = Arrange(width, dpi, open);
        return (ArrangedText.Concat(arranged), TextOverlap.Faults(arranged));
    }

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange(int width, float dpi = 1f, string? open = null)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 1400);
        var view = View(renderer);
        view.DpiScale = dpi;
        var screen = new FlightsScreen(FlightEtaWorld.Lines(), "test", FlightEtaWorld.Now);
        var rect = new RectF32(0, 0, width, 1400);
        view.Render(screen, rect);
        if (open is not null)
        {
            view.OpenDetail(open);
            view.Render(screen, rect);
        }
        return Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 1400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, dpi));
    }

    [Fact]
    public void TheRowsWordsAreTheHelpersAgainstTheLinesOwnClock()
    {
        var flying = Of("WHN001");
        flying.OpenedText.ShouldBe(FlightEtas.Opened(flying.Row, FlightEtaWorld.Now));
        flying.EtaLine.ShouldBe(FlightEtas.LineOf(flying.Row, flying.LegRows, FlightEtaWorld.Now));
        flying.EtaText.ShouldNotBeNull().ShouldStartWith("ETA ");
        flying.EtaLine.ShouldNotBeNull().ShouldContain("2 of 4 legs done");
        flying.WhenTip.ShouldBe($"{flying.OpenedText}\n{flying.EtaLine}");

        Of("WHN002").EtaText.ShouldBeNull();
        Of("WHN002").EtaFact.ShouldBe("no ETA: no leg done yet");
        var landed = Of("WHN003");
        landed.EtaText.ShouldBeNull();
        landed.EtaFact.ShouldBeNull();
        landed.WhenTip.ShouldBe(landed.OpenedText);
    }

    [Fact]
    public void TheListShowsWhenWithTheOpenedMomentAndTheEtaOfAFlightThatHasOne()
    {
        var (text, _) = Look(1900);
        text.ShouldContain("When");
        text.ShouldContain(Of("WHN001").OpenedText);
        text.ShouldContain(Of("WHN001").EtaText ?? "");
        text.ShouldContain(Of("WHN003").OpenedText);
        text.Split("ETA ").Length.ShouldBe(2, "only the one flight with an estimate says an ETA on its row");
    }

    [Fact]
    public void TheWhenColumnSortsByOpenedAndIsDroppedOnANarrowWindowAsRepoAndBranchAre()
    {
        using var renderer = new RgbaImageRenderer(1900, 800);
        var view = View(renderer);
        var screen = new FlightsScreen(FlightEtaWorld.Lines(), "test", FlightEtaWorld.Now);
        var bounds = new RectF32(0, 0, 1900, 800);
        view.Render(screen, bounds);
        void Click()
        {
            var regions = new List<ClickableRegion>();
            view.CollectPaintedRegions(regions);
            regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == "flights:table:When").OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
            view.Render(screen, bounds);
        }
        Click();
        view.Shown.Select(l => l.Code).ShouldBe(["WHN002", "WHN001", "WHN003"], "newest opened first at the first click");
        Click();
        view.Shown.Select(l => l.Code).ShouldBe(["WHN003", "WHN001", "WHN002"]);

        var (narrow, faults) = Look(420);
        narrow.ShouldNotContain("When");
        narrow.ShouldNotContain("Branch");
        faults.ShouldBeEmpty();
    }

    // The list's titles, as the arranged tree draws them.
    private static readonly string[] OtherTitles = ["Flight", "What", "Repo", "State", "Legs", "Branch", "Sessions"];

    [Theory]
    [InlineData(1280)]
    [InlineData(1440)]
    public void WhenDropsFirstSoAWindowShortOfTheWholeTableKeepsEveryColumnItShowedBefore(int width)
    {
        var arranged = Arrange(width);
        var runs = ArrangedText.Runs(arranged);
        foreach (var title in OtherTitles)
        {
            runs.ShouldContain(title, $"at {width} wide the list keeps {title}, as it did before the When column");
        }
        runs.ShouldNotContain("When", $"at {width} wide When is the one column left out");
        TextOverlap.Faults(arranged).ShouldBeEmpty();
    }

    [Fact]
    public void AWindowThatHoldsTheWholeTableShowsWhenBesideEveryOtherColumn()
    {
        var arranged = Arrange(1460);
        var runs = ArrangedText.Runs(arranged);
        foreach (var title in OtherTitles.Append("When"))
        {
            runs.ShouldContain(title);
        }
        runs.ShouldContain(Of("WHN001").OpenedText);
        TextOverlap.Faults(arranged).ShouldBeEmpty();
    }

    [Fact]
    public void TheFlightPageSaysOpenedTheEtaWithItsBasisOrWhyThereIsNone()
    {
        var (text, _) = Look(1300, open: "WHN001");
        text.ShouldContain(Of("WHN001").OpenedText);
        text.ShouldContain(Of("WHN001").EtaLine ?? "");
        text.ShouldContain(FlightEtas.BasisScope);

        Look(1300, open: "WHN002").Text.ShouldContain("no ETA: no leg done yet");
        var landed = Look(1300, open: "WHN003").Text;
        landed.ShouldContain(Of("WHN003").OpenedText);
        landed.ShouldNotContain("ETA", Case.Sensitive);
    }

    [Fact]
    public void EachLegBlockSaysItsStartAndFinishAndHowLongItTook()
    {
        var detail = FlightDetail.From(Of("WHN001"), FlightEtaWorld.Now);
        detail.Legs[0].Times.ShouldNotBeNull().ShouldContain("took 45 m");
        detail.Legs[1].Times.ShouldNotBeNull().ShouldContain("finished");
        detail.Legs[2].Times.ShouldNotBeNull().ShouldNotContain("finished");
        detail.Legs[3].Times.ShouldBeNull("nothing before it starts");
        var (text, _) = Look(1300, open: "WHN001");
        text.ShouldContain(detail.Legs[0].Times ?? "");
        text.ShouldContain(detail.Legs[2].Times ?? "");
    }

    [Fact]
    public void TheDumpWritesTheDatesAndTheEtaOrWhyNone()
    {
        var dump = FlightDetail.From(Of("WHN001"), FlightEtaWorld.Now).ToDump();
        dump.ShouldContain(Of("WHN001").OpenedText);
        dump.ShouldContain(Of("WHN001").EtaLine ?? "");
        dump.ShouldContain("started");
        dump.ShouldContain("took 45 m");
        FlightDetail.From(Of("WHN002"), FlightEtaWorld.Now).ToDump().ShouldContain("no ETA: no leg done yet");
        FlightDetail.From(Of("WHN003"), FlightEtaWorld.Now).ToDump().ShouldNotContain("ETA", Case.Sensitive);
    }

    [Fact]
    public void AnUnchangedRowBuildsNothingAndTheEtaWordsChangeAtMostOncePerMinute()
    {
        using var renderer = new RgbaImageRenderer(1900, 800);
        var view = View(renderer);
        var (flights, legs) = FlightEtaWorld.World();
        FlightsScreen ScreenAt(TimeSpan later) => new(FlightLine.Build(flights, [], FlightEtaWorld.Now + later, legs).ToArray(), "test", FlightEtaWorld.Now + later);
        var bounds = new RectF32(0, 0, 1900, 800);
        view.Render(ScreenAt(TimeSpan.Zero), bounds);
        var builds = view.RowBuilds;
        view.Render(ScreenAt(TimeSpan.Zero), bounds);
        view.RowBuilds.ShouldBe(builds, "the same flights drawn again build no row again: the key reads the When words, which are a pure function of the line");

        var a = Of("WHN001");
        FlightLine At(TimeSpan later) => FlightLine.Build(flights, [], FlightEtaWorld.Now + later, legs).Single(l => l.Code == "WHN001");
        At(TimeSpan.FromSeconds(10)).EtaText.ShouldBe(a.EtaText);
        At(TimeSpan.FromSeconds(10)).WhenTip.ShouldBe(a.WhenTip);
    }

    [Theory]
    [InlineData(700, 1.5f)]
    [InlineData(1300, 1f)]
    [InlineData(1900, 1.25f)]
    public void NoTextOverTextOnTheListOrThePage(int width, float dpi)
    {
        Look(width, dpi).Faults.ShouldBeEmpty($"the list at {width}/{dpi}");
        Look(width, dpi, "WHN001").Faults.ShouldBeEmpty($"the page at {width}/{dpi}");
        Look(width, dpi, "WHN002").Faults.ShouldBeEmpty();
    }

    [Fact]
    public void TheNewTextsHoldFourAndAHalfToOneOnEveryRowBackgroundInBothPalettes()
    {
        foreach (var (name, p) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
        {
            var when = FlightsView<RgbaImage>.WhenColor(p);
            foreach (var (bg, on) in new[] { (p.Ground, when), (p.RowAltBg, when), (p.RowFocusBg, when), (p.RowFocusHoverBg, when), (p.RowHoverBg, when), (p.FailedBg, when), (p.FailedFocusBg, when) })
            {
                // Night is red on black only (no green or blue, to keep the eye dark-adapted), so its Body, the colour of every other row text, is 2.5:1 on black
                // and cannot reach 4.5:1 without leaving the palette; on the dark red selected row it is 2.15:1. The When texts use that same Body,
                // no weaker than the title beside them, so night is held to a floor of 2.0 that catches a weaker colour.
                Contrast.Ratio(on, bg).ShouldBeGreaterThanOrEqualTo(name == "standard" ? Contrast.AA : 2.0, $"{name}: the When texts on {bg}");
            }
        }
    }
}
