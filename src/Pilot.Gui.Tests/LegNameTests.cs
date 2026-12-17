using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;
using Layout = DIR.Lib.Layout;

namespace Pilot.Gui.Tests;

/// <summary>
/// A leg's name says on hover what the leg is for, its state and its flight (#954): the words, the lookup (by leg, by session name, per node), and the
/// Sessions and Background tasks pages, whose leg names carry the tip while the rest of the row keeps its brief.
/// </summary>
public sealed class LegNameTests
{
    private static readonly DateTimeOffset At = Live.At;

    private const string Goal = "Build the shared leg name in Pilot.Ui, 5.48 words wide. Use it on two pages. Then stop.";
    private const string FirstSentence = "Build the shared leg name in Pilot.Ui, 5.48 words wide.";

    private static FlightRow Flight(string code, string title = "Say what a leg is") => new()
    {
        Code = code,
        Repo = "pilot",
        RepoPath = "/r/pilot",
        Issue = 954,
        Title = title,
        Branch = $"flight/{code}",
        Worktree = $"/r/pilot/.claude/worktrees/{code}",
        Base = "main",
        State = FlightState.Flying,
        CreatedAt = At.AddHours(-2),
    };

    private static LegRow Leg(string flight, string name = "leg-name", string goal = Goal, LegState state = LegState.Flying, int goArounds = 0, int ticked = 0, int steps = 0) => new()
    {
        Flight = flight,
        Name = name,
        Order = 1,
        Goal = goal,
        DoneWhen = "d",
        State = state,
        GoArounds = goArounds,
        Worker = $"se1-{flight.ToLowerInvariant()}-{name}",
        Validator = $"se1-{flight.ToLowerInvariant()}-{name}-validator",
        Checklist = [.. Enumerable.Range(0, steps).Select(k => new CheckItem { Text = $"s{k}", Done = k < ticked })],
    };

    private static FlightLine Line(FlightRow flight, params LegRow[] legs) => FlightLine.Build([flight], [], At, legs).Single();

    // ---- the words

    [Theory]
    [InlineData("Build it. Then test it.", "Build it.")]
    [InlineData("Is it done? Yes.", "Is it done?")]
    [InlineData("Stop now! Or not.", "Stop now!")]
    [InlineData("Read PILOT.md first. Then go.", "Read PILOT.md first.")]
    [InlineData("It takes 5.48 seconds. Fine.", "It takes 5.48 seconds.")]
    [InlineData("No end to this goal", "No end to this goal")]
    [InlineData("Ends at the end.", "Ends at the end.")]
    [InlineData("Two\nlines. Then more.", "Two lines.")]
    public void TheFirstSentenceEndsAtAStopFollowedByWhiteSpaceOrTheEnd(string goal, string first) =>
        LegTip.FirstSentence(goal).ShouldBe(first);

    [Fact]
    public void TheTipIsTheNameAndSentenceThenTheStateThenTheFlight()
    {
        var tip = LegTip.Of(Leg("PIL954", ticked: 3, steps: 6), Line(Flight("PIL954")));

        tip.Goal.ShouldBe($"leg-name: {FirstSentence}");
        tip.State.ShouldBe("flying, 3 of 6 steps");
        tip.Flight.ShouldBe("PIL954 Say what a leg is");
        tip.Text.Split('\n').ShouldBe([tip.Goal, tip.State, tip.Flight]);
    }

    [Theory]
    [InlineData(LegState.Flying, 0, 4, 1, "flying, 1 of 4 steps")]
    [InlineData(LegState.Flying, 0, 0, 0, "flying")]
    [InlineData(LegState.Done, 0, 4, 4, "done")]
    [InlineData(LegState.Done, 2, 4, 4, "done, redone twice")]
    [InlineData(LegState.Flying, 1, 4, 2, "flying, 2 of 4 steps, redone once")]
    [InlineData(LegState.Failed, 3, 0, 0, "failed, redone 3 times")]
    [InlineData(LegState.Planned, 0, 2, 0, "planned, 0 of 2 steps")]
    public void TheStateSaysTheStepsWhileNotDoneAndHowOftenItWasRedone(LegState state, int goArounds, int steps, int ticked, string expected)
    {
        var leg = Leg("PIL954", state: state, goArounds: goArounds, steps: steps, ticked: ticked);
        LegTip.Of(leg, Line(Flight("PIL954"), leg)).State.ShouldBe(expected);
    }

    [Fact]
    public void AFlightOfAnUnreachableNodeSaysWhoseLastAnswerItIs()
    {
        var line = Line(Flight("PIL954")) with { Stale = "DE1" };
        LegTip.Of(Leg("PIL954"), line).Flight.ShouldBe("PIL954 Say what a leg is, as DE1 last answered");
    }

    // ---- the lookup

    [Fact]
    public void ALegIsFoundByItsFlightAndNameAndBySessionNameWithItsSuffixesTakenOff()
    {
        var leg = Leg("PIL954");
        var book = LegBook.For([Line(Flight("PIL954"), leg)], null);

        book.Find(null, "PIL954", "leg-name").ShouldNotBeNull().Goal.ShouldBe($"leg-name: {FirstSentence}");
        foreach (var name in new[] { "se1-pil954-leg-name", "se1-pil954-leg-name-validator", "se1-pil954-leg-name-ticker", "SE1-PIL954-Leg-Name" })
        {
            book.Find(SessionLine.From(Session(name, null, null), At)).ShouldNotBeNull($"the session {name}");
        }
        book.Find(SessionLine.From(Session("se1-pil954-planner", null, null), At)).ShouldBeNull();
        // A session that names its flight and leg needs no name to match.
        book.Find(SessionLine.From(Session("anything", "PIL954", "leg-name"), At)).ShouldNotBeNull();
    }

    [Fact]
    public void ALegTheBookDoesNotHoldGivesNoTipAndNoInventedWords()
    {
        var book = LegBook.For([Line(Flight("PIL954"), Leg("PIL954"))], null);

        book.Find(null, "PIL954", "overlap-check").ShouldBeNull();
        book.Find(null, "PIL1", "leg-name").ShouldBeNull();
        LegBook.Empty.Find(null, "PIL954", "leg-name").ShouldBeNull();
        // And the leaf it was asked for stays as it is: no tooltip of its own.
        var leaf = Layout.Builder.Text("x", 12f, new RGBAColor32(1, 2, 3, 255));
        leaf.WithLegTip("x", null).ShouldBeSameAs(leaf);
    }

    [Fact]
    public void TheSameCodeOnTwoNodesStaysApart()
    {
        var here = new NodeMark("a:1", "a:1", "SE1", Here: true);
        var other = new NodeMark("b:2", "b:2", "DE1", Here: false);
        var one = Line(Flight("PIL954", "On the first node"), Leg("PIL954")) with { Node = here };
        var two = Line(Flight("PIL954", "On the second node"), Leg("PIL954", goal: "Something else entirely.")) with { Node = other };
        var book = LegBook.For([one, two], null);

        book.Find(here, "PIL954", "leg-name").ShouldNotBeNull().Flight.ShouldEndWith("On the first node");
        book.Find(null, "PIL954", "leg-name").ShouldNotBeNull().Flight.ShouldEndWith("On the first node");
        var second = book.Find(other, "PIL954", "leg-name").ShouldNotBeNull();
        second.Flight.ShouldEndWith("On the second node");
        second.Goal.ShouldBe("leg-name: Something else entirely.");
    }

    [Fact]
    public void TheBookIsTheSameInstanceWhileTheLegsAndTitlesAreUnchanged()
    {
        var lines = (IReadOnlyList<FlightLine>)[Line(Flight("PIL954"), Leg("PIL954"))];
        var book = LegBook.For(lines, null);

        LegBook.For(lines, book).ShouldBeSameAs(book);
        // A new list of the same flights, as a new snapshot makes.
        LegBook.For([Line(Flight("PIL954"), Leg("PIL954"))], book).ShouldBeSameAs(book);
        // A changed title or state is a new book.
        LegBook.For([Line(Flight("PIL954", "Another title"), Leg("PIL954"))], book).ShouldNotBeSameAs(book);
        LegBook.For([Line(Flight("PIL954"), Leg("PIL954", state: LegState.Done))], book).ShouldNotBeSameAs(book);
    }

    // ---- the pages

    private static SessionRow Session(string name, string? flight, string? leg) =>
        PageData.Row($"s-{name}", name, SessionState.Working) with { Flight = flight, Leg = leg, Role = SessionRole.Worker };

    private static (SessionsScreen Sessions, FlightsScreen Flights, JobsScreen Jobs) Screens()
    {
        var leg = Leg("PIL954", ticked: 3, steps: 6);
        var flights = new FlightsScreen([Line(Flight("PIL954"), leg)], "test", At);
        var session = Session("se1-pil954-leg-name", "PIL954", "leg-name");
        var other = Session("se1-pil954-planner", "PIL954", null) with { Role = SessionRole.Planner };
        var sessions = new SessionsScreen(SessionLine.Build([session, other], At), "test", At);
        var job = new JobRow
        {
            Id = "j1", Command = "dotnet build", Cwd = "/r", Owner = session.Id, OwnerName = session.Name, Flight = "PIL954", Leg = "leg-name",
            State = JobState.Running, LogPath = "/r/j.log", Timeout = TimeSpan.FromMinutes(30), StartedAt = At.AddMinutes(-5), QueuedAt = At.AddMinutes(-6),
        };
        return (sessions, flights, new JobsScreen(JobLine.Build([job], At), "test", At));
    }

    private static PilotChrome<RgbaImage> Page(RgbaImageRenderer renderer, PilotPage page, SessionsScreen sessions, FlightsScreen flights, JobsScreen jobs)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Show(page);
        Render(chrome, renderer, sessions, flights, jobs);
        return chrome;
    }

    private static void Render(PilotChrome<RgbaImage> chrome, RgbaImageRenderer renderer, SessionsScreen sessions, FlightsScreen flights, JobsScreen jobs) =>
        chrome.Render(sessions, flights, CardsScreen.Empty, jobs, null, null, new RectF32(0, 0, renderer.Width, renderer.Height));

    private static List<ClickableRegion> Regions(PilotChrome<RgbaImage> chrome)
    {
        var regions = new List<ClickableRegion>();
        chrome.PageWidget.CollectPaintedRegions(regions);
        return regions;
    }

    [Fact]
    public void OnTheSessionsPageTheLegNamesCarryTheGoalAndTheRestOfTheRowItsBrief()
    {
        var (sessions, flights, jobs) = Screens();
        using var renderer = new RgbaImageRenderer(1600, 900);
        var regions = Regions(Page(renderer, PilotPage.Sessions, sessions, flights, jobs));
        var worker = sessions.Lines.Single(l => l.Row.Leg is not null);
        var planner = sessions.Lines.Single(l => l.Row.Leg is null);

        // The role line and the name under it: the whole shown name first, then the leg's three lines.
        var tips = regions.Select(r => r.Tooltip).OfType<string>().Where(t => t.Contains(FirstSentence, StringComparison.Ordinal)).ToList();
        tips.ShouldNotBeEmpty();
        tips.ShouldAllBe(t => t.StartsWith(worker.ShownName, StringComparison.Ordinal) && t.Contains("flying, 3 of 6 steps") && t.Contains("PIL954 Say what a leg is"));
        // The row elsewhere has its brief, and the session with no leg has no leg tip.
        var rows = regions.Where(r => r is { Result: HitResult.ListItemHit }).Select(r => r.Tooltip).ToList();
        rows.ShouldContain(ChipBrief.SessionRow(worker));
        rows.ShouldContain(ChipBrief.SessionRow(planner));
        regions.Count(r => r.Tooltip is { } t && t.Contains(planner.ShownName, StringComparison.Ordinal) && t.Contains("3 of 6 steps")).ShouldBe(0);
    }

    [Fact]
    public void OnTheBackgroundTasksPageTheForCellCarriesTheGoalAndTheRestOfTheRowItsBrief()
    {
        var (sessions, flights, jobs) = Screens();
        using var renderer = new RgbaImageRenderer(1600, 900);
        var regions = Regions(Page(renderer, PilotPage.Jobs, sessions, flights, jobs));
        var job = jobs.Lines.Single();

        job.For.ShouldContain("PIL954/leg-name");
        var tips = regions.Select(r => r.Tooltip).OfType<string>().Where(t => t.Contains(FirstSentence, StringComparison.Ordinal)).ToList();
        tips.ShouldNotBeEmpty();
        tips.ShouldAllBe(t => t.StartsWith(job.For, StringComparison.Ordinal) && t.Contains("flying, 3 of 6 steps"));
        regions.Where(r => r is { Result: HitResult.ListItemHit }).Select(r => r.Tooltip).ShouldContain(ChipBrief.Text(ChipBrief.Job(job)));
    }

    [Fact]
    public void AnUnchangedFrameRebuildsNoRowOfEitherPageAndAChangedLegRebuildsOnlyItsRows()
    {
        var (sessions, flights, jobs) = Screens();
        using var renderer = new RgbaImageRenderer(1600, 900);
        var chrome = Page(renderer, PilotPage.Sessions, sessions, flights, jobs);
        var before = chrome.Sessions.RowBuilds;

        Render(chrome, renderer, sessions, flights, jobs);
        chrome.Sessions.RowBuilds.ShouldBe(before, "the same flights build the same book, and no row");

        // A fresh list of the same flights is the same book too.
        var again = new FlightsScreen([Line(Flight("PIL954"), Leg("PIL954", ticked: 3, steps: 6))], "test", At);
        Render(chrome, renderer, sessions, again, jobs);
        chrome.Sessions.RowBuilds.ShouldBe(before);

        // Another tick of the checklist changes the words of the worker's row alone.
        var ticked = new FlightsScreen([Line(Flight("PIL954"), Leg("PIL954", ticked: 4, steps: 6))], "test", At);
        Render(chrome, renderer, sessions, ticked, jobs);
        chrome.Sessions.RowBuilds.ShouldBe(before + 1);
    }
}
