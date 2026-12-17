using DIR.Lib;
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

        if (held.PlaceLine?.Next is { } next)
        {
            held.NextLegTip.ShouldNotBeNull().Goal.ShouldStartWith($"{next}: ");
        }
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
