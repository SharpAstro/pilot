using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// A leg name on the Flights page (table, grid, canvas and map, the flight's own page) and on Spend and Home says what the leg is for, its state and its
/// flight on hover (#954), through the one LegName component: the painted leaf that names the leg has the goal's first sentence, the state and the flight in
/// its tooltip, and a cut leaf's tooltip starts with its whole text.
/// </summary>
public sealed class LegNameFlightsTests
{
    private static readonly DateTimeOffset At = Live.At;
    private const string Sentence = "Parse the ephemeris into the planet table.";
    private const string Goal = Sentence + " Then check it against the almanac.";

    private static FlightRow Flight() => new()
    {
        Code = "PIL954",
        Repo = "pilot",
        RepoPath = "/r/pilot",
        Issue = 954,
        Title = "Say what a leg is",
        Branch = "flight/PIL954",
        Worktree = "/r/pilot/.claude/worktrees/PIL954",
        Base = "main",
        State = FlightState.Flying,
        CreatedAt = At.AddHours(-2),
    };

    private static LegRow Leg(string name, int order, LegState state) => new()
    {
        Flight = "PIL954",
        Name = name,
        Order = order,
        Goal = Goal,
        DoneWhen = "It parses.",
        State = state,
        Worker = $"se1-pil954-{name}",
        Checklist = [new CheckItem { Text = "read", Done = true }, new CheckItem { Text = "check" }],
    };

    private static FlightLine WithLegs() => FlightLine.Build([Flight()], [], At, [Leg("parser", 1, LegState.Flying), Leg("render", 2, LegState.Planned)]).Single();

    private static FlightLine NoLegs() => FlightLine.Build([Flight()], [], At, []).Single();

    private static List<string> Tips(PilotChrome<RgbaImage> chrome)
    {
        var regions = new List<ClickableRegion>();
        chrome.PageWidget.CollectPaintedRegions(regions);
        return [.. regions.Select(r => r.Tooltip).OfType<string>()];
    }

    private static List<string> Draw(PilotPage page, FlightLine line, Action<PilotChrome<RgbaImage>>? setup = null, int width = 1600, SessionsScreen? sessions = null, SpendScreen? spend = null)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Show(page);
        setup?.Invoke(chrome);
        var flights = new FlightsScreen([line], "test", At);
        chrome.Render(sessions ?? new SessionsScreen([], "test", At), flights, null, null, null, null, null, new RectF32(0, 0, width, 900), null, null, spend);
        return Tips(chrome);
    }

    private static void ShouldNameTheLeg(IEnumerable<string> tips, string leg)
    {
        var tip = tips.Where(t => t.Contains(Sentence, StringComparison.Ordinal) && t.Contains($"{leg}: {Sentence}", StringComparison.Ordinal)).ToList();
        tip.ShouldNotBeEmpty($"a tooltip with {leg}'s tip");
        tip.ShouldContain(t => t.Contains("PIL954 Say what a leg is", StringComparison.Ordinal));
    }

    [Fact]
    public void TheTableLegsTextLeadsItsTipWithTheWholeTextAndNamesTheLegItPicked()
    {
        var line = WithLegs();
        var tips = Draw(PilotPage.Flights, line, c => c.Flights.Mode = FlightsViewMode.List);

        line.LegsTip.ShouldNotBeNull().Goal.ShouldStartWith("parser: ");
        var legs = tips.Where(t => t.StartsWith(line.Legs, StringComparison.Ordinal) && t.Contains(Sentence, StringComparison.Ordinal)).ToList();
        legs.ShouldNotBeEmpty();
        legs.ShouldAllBe(t => t.Contains("flying, 1 of 2 steps", StringComparison.Ordinal) && t.Contains("PIL954 Say what a leg is", StringComparison.Ordinal));
    }

    [Fact]
    public void TheGridCardLegsTextCarriesTheSameTip()
    {
        var line = WithLegs();
        var tips = Draw(PilotPage.Flights, line, c => c.Flights.Mode = FlightsViewMode.Grid);

        tips.ShouldContain(t => t.StartsWith(line.Legs, StringComparison.Ordinal) && t.Contains($"parser: {Sentence}", StringComparison.Ordinal));
    }

    [Fact]
    public void TheMapAirportSaysTheLegTipInPlaceOfItsOwnWordsAndKeepsTheBriefUnderIt()
    {
        var line = WithLegs();
        var tips = Draw(PilotPage.Flights, line, c => c.Flights.Mode = FlightsViewMode.Canvas);
        var airport = tips.Where(t => t.StartsWith($"parser: {Sentence}", StringComparison.Ordinal)).ToList();

        airport.ShouldNotBeEmpty();
        airport.ShouldAllBe(t => t.Contains("flying, 1 of 2 steps", StringComparison.Ordinal) && t.EndsWith(ChipBrief.Text(ChipBrief.Flight(line)), StringComparison.Ordinal));
        tips.ShouldNotContain(t => t.StartsWith("PIL954/parser:", StringComparison.Ordinal));
    }

    [Fact]
    public void OnTheMapThePointerOnALegsNameOrItsStopGetsTheLegTipThePlaneIncluded()
    {
        var line = WithLegs();
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.Canvas };
        view.Render(new FlightsScreen([line], "test", At), new RectF32(0, 0, 1600, 900));
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        // The region on top: painted last of those that hold the point.
        ClickableRegion On(float x, float y) => regions.Last(r => x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height);

        foreach (var leg in new[] { "parser", "render" })
        {
            var name = view.MapWords.Single(w => w.Text == leg).Box;
            On(name.X + name.Width / 2f, name.Y + name.Height / 2f).Tooltip.ShouldNotBeNull().ShouldStartWith($"{leg}: {Sentence}");
            var stop = regions.Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a == $"map:PIL954:leg:{leg}");
            On(stop.X + stop.Width / 2f, stop.Y + stop.Height / 2f).Tooltip.ShouldNotBeNull().ShouldStartWith($"{leg}: {Sentence}");
        }
        // The flying leg's stop is under the plane, which kept the flight's brief after the tip.
        var plane = regions.Single(r => r.Result is HitResult.ButtonHit { Action: "map:PIL954:plane" });
        plane.Tooltip.ShouldNotBeNull().ShouldEndWith(ChipBrief.Text(ChipBrief.Flight(line)));
    }

    [Fact]
    public void TheFlightPagesOwnSentencesNameTheirLegsWithTheTip()
    {
        var flight = Flight() with
        {
            PullRequest = 1, PullRequestUrl = "https://github.com/SharpAstro/pilot/pull/1",
            Doing = new FlightDoing { Text = "Reading leg parser again", At = At, Model = "claude-haiku-5-5", Tokens = 1, Fingerprint = "f" },
            Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "r", Report = "The leg render has no test.", StartedAt = At },
        };
        var line = FlightLine.Build([flight], [], At, [
            Leg("parser", 1, LegState.Done) with { Report = "Done, leg render is next." },
            Leg("render", 2, LegState.Flying) with { DoneWhen = "As leg parser did.", ReviewGoArounds = LegRow.MaxReviewGoArounds }]).Single();
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Legs = LegBook.For([line], null) };
        view.OpenDetail(line.Code);
        var arranged = Layout.Engine.Arrange(view.Tree(new FlightsScreen([line], "test", At)), new Rect<float>(0, 0, 1600, 2400), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        // Each sentence's words in order, with the tooltip of the wrap they stand in where a word has none of its own.
        string? TipIn(string sentence, string word)
        {
            var found = arranged.Where(a => a.Node is Layout.Node.Wrap wrap && string.Concat(wrap.Children.Select(c => c is Layout.Node.Leaf { Content: Layout.Content.Text t } ? t.Value : "")).Trim().StartsWith(sentence, StringComparison.Ordinal)).Select(a => a.Node).OfType<Layout.Node.Wrap>().ToList();
            found.ShouldNotBeEmpty($"the page says '{sentence}'");
            var leaf = found[0].Children.First(c => c is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim().TrimEnd('.', ',') == word);
            return leaf.Tooltip ?? found[0].Tooltip;
        }

        TipIn(line.Legs, "render").ShouldNotBeNull().ShouldContain($"render: {Sentence}");
        TipIn("Reading leg parser again", "parser").ShouldNotBeNull().ShouldContain($"parser: {Sentence}");
        TipIn("The leg render has no test.", "render").ShouldNotBeNull().ShouldContain($"render: {Sentence}");
        TipIn("render has been sent back", "render").ShouldNotBeNull().ShouldContain($"render: {Sentence}");
        TipIn("Done, leg render is next.", "render").ShouldNotBeNull().ShouldContain($"render: {Sentence}");
        TipIn("As leg parser did.", "parser").ShouldNotBeNull().ShouldContain($"parser: {Sentence}");
    }

    [Fact]
    public void TheFlightPageNamesTheLegOnItsChecklistLineAndLegBlock()
    {
        var line = WithLegs();
        var tips = Draw(PilotPage.Flights, line, c => c.Flights.OpenDetail(line.Code));

        ShouldNameTheLeg(tips, "parser");
        tips.ShouldContain(t => t.StartsWith("parser\n", StringComparison.Ordinal) || t.StartsWith("1. parser\n", StringComparison.Ordinal));
    }

    [Fact]
    public void AFlightWithNoLegsHasNoLegTip()
    {
        var line = NoLegs();
        line.LegsTip.ShouldBeNull();
        line.NextLegTip.ShouldBeNull();
        foreach (var mode in new[] { FlightsViewMode.List, FlightsViewMode.Grid, FlightsViewMode.Canvas })
        {
            Draw(PilotPage.Flights, line, c => c.Flights.Mode = mode).ShouldNotContain(t => t.Contains(Sentence, StringComparison.Ordinal));
        }
        Draw(PilotPage.Flights, line, c => c.Flights.OpenDetail(line.Code)).ShouldNotContain(t => t.Contains(Sentence, StringComparison.Ordinal));
    }

    [Fact]
    public void ALegTheFlightDoesNotHoldGetsNoTip()
    {
        WithLegs().TipOf("overlap-check").ShouldBeNull();
    }

    [Fact]
    public void TheNextLegOfAGateStateIsFoundByTheFieldAndNotTheWords()
    {
        var held = FlightLine.Build([Flight() with { State = FlightState.Held }], [], At, [Leg("parser", 1, LegState.Done), Leg("render", 2, LegState.Planned)]).Single();

        held.PlaceLine.ShouldNotBeNull().Next.ShouldBe("render");
        held.NextLegTip.ShouldNotBeNull().Goal.ShouldStartWith("render: ");
    }

    [Fact]
    public void TheSpendPageNamesTheLegOfAWasteRow()
    {
        var line = WithLegs();
        var row = new SpendWasteRow { Kind = "redo", Reason = "went round again", Role = "worker", Messages = 4, Tokens = 1200, Weighted = 1200, Flight = "PIL954", Leg = "parser", Share = 12.5 };
        var waste = new SpendWasteReport { Window = "today", From = At.AddHours(-9), To = At, WindowWeighted = 9000, WasteTokens = 1200, WasteWeighted = 1200, WasteShare = 12.5, Rows = [row] };
        var screen = new SpendScreen("today", new SpendReport { Window = "today", From = At.AddHours(-9), To = At, Messages = 1, Tokens = 9000, Weighted = 9000, Flights = [], Roles = [] }, waste, "test", At);
        var tips = Draw(PilotPage.Spend, line, spend: screen);

        tips.ShouldContain(t => t.StartsWith("PIL954/parser worker\n", StringComparison.Ordinal) && t.Contains($"parser: {Sentence}", StringComparison.Ordinal));
    }

    [Fact]
    public void AHomeSessionChipNamedAfterALegSaysWhatTheLegIsFor()
    {
        var line = WithLegs();
        var session = PageData.Row("s-1", "se1-pil954-parser", SessionState.Working) with { Flight = "PIL954", Leg = "parser", Role = SessionRole.Worker };
        var sessions = new SessionsScreen(SessionLine.Build([session], At), "test", At);
        var tips = Draw(PilotPage.Home, line, sessions: sessions);

        tips.ShouldContain(t => t.Contains($"parser: {Sentence}", StringComparison.Ordinal) && t.Contains("flying, 1 of 2 steps", StringComparison.Ordinal));
    }
}
