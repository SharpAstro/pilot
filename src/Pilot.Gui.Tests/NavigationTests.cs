using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The window's navigation history: every move between places (a rail page, a transcript, a flight's page, a link from
/// another page) is recorded with how to get back, and Back and Forward restore the page, the node filter, the selection and
/// what was open. Restoring records nothing; a new move after Back drops what was forward.
/// </summary>
public sealed class NavigationTests
{
    private static readonly NodeMark Here = new("node.sock", "node.sock", "SE1", Here: true);
    private static readonly NodeMark Remote = new("10.0.0.9:47731", "10.0.0.9:47731", "SE2", Here: false);

    private static FlightRow Flight(string code) => new()
    {
        Code = code,
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1,
        Title = code,
        Branch = "flight/" + code.ToLowerInvariant(),
        Worktree = "/r/tianwen/.claude/worktrees/" + code.ToLowerInvariant(),
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = Live.At,
    };

    private static NodeSummary Summary(string stream, int waiting = 0) => new()
    {
        Connected = true, Status = "live", Stream = stream, LiveSessions = 3, WaitingOnYou = waiting,
        Node = new NodeInfo { WireVersion = 1, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE2", ProcessId = 1, StartedAt = Live.At, DataFolder = "/d", SocketPath = "/s", Stream = stream },
    };

    /// <summary>A chrome with two nodes' sessions, a fleet of both, and two flights, drawn as the host does each frame.</summary>
    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1280, 800);
        private readonly List<SessionLine> _lines;
        public PilotChrome<RgbaImage> Chrome { get; }
        public FleetScreen Fleet { get; }
        public FlightsScreen Flights { get; } = new(FlightLine.Build([Flight("TIA1"), Flight("TIA2")], [], Live.At), "test", Live.At);

        public Window()
        {
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Nodes.Choices = [Here, Remote];
            _lines =
            [
                SessionLine.From(Live.Row("aaaa0000", "h-work", SessionState.Working), Live.At) with { Node = Here },
                SessionLine.From(Live.Row("bbbb0000", "r-wait-00", SessionState.Waiting), Live.At) with { Node = Remote },
                SessionLine.From(Live.Row("bbbb0001", "r-wait-01", SessionState.Waiting), Live.At) with { Node = Remote },
            ];
            Fleet = new FleetScreen(
            [
                FleetLine.From(Here.Where, here: true, canCommand: true, null, Summary("laptop")),
                FleetLine.From(Remote.Where, here: false, canCommand: true, null, Summary("desktop", waiting: 2)),
            ], Live.At);
            Chrome.Sessions.Transcript.Load = (_, _, _, _) => Task.FromResult(new TranscriptPage { Total = 0, Entries = [] });
            Chrome.LinkFleet();
            Chrome.LinkRepos();
            Chrome.LinkCardTranscripts(Sessions, () => Flights);
        }

        public SessionsScreen Sessions() => new(SessionLine.Order(_lines.Where(l => Chrome.Nodes.Shows(l.Node))), "test", Live.At);

        public void Draw() => Chrome.Render(Sessions(), Flights, null, null, Fleet, new RectF32(0, 0, 1280, 800));

        public void ClickWaiting(NodeMark node)
        {
            Draw();
            var regions = new List<ClickableRegion>();
            Chrome.Fleet.CollectPaintedRegions(regions);
            regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == $"fleet:{node.Where}:waiting").OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
            Draw();
        }

        public void Dispose() => _renderer.Dispose();
    }

    [Fact]
    public void BackFromASessionsTranscriptReturnsToFleetWithItsNodeFilterAndSelection()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Fleet);
        window.Draw();
        // The remote node's row selected, and both nodes picked (not the all-nodes default) as the window has them.
        chrome.Fleet.ListCursor.MoveTo(1);
        chrome.Nodes.Toggle(Remote.Key);
        chrome.Nodes.Toggle(Here.Key);

        window.ClickWaiting(Remote);
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Nodes.Picked.ShouldBe([Remote.Key]);
        chrome.Sessions.Selected.ShouldBe(0);

        // Enter on the selected row opens its transcript: a move of its own.
        chrome.Sessions.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();
        chrome.CanGoBack.ShouldBeTrue();

        // Back: the list the transcript was opened from, still the remote node's, its row selected.
        chrome.Back().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Sessions.Transcript.IsOpen.ShouldBeFalse();
        chrome.Nodes.Picked.ShouldBe([Remote.Key]);

        // Back again: Fleet, with the filter it had before "waiting on you" narrowed it, and its selection.
        chrome.Back().ShouldBeTrue();
        window.Draw();
        chrome.Page.ShouldBe(PilotPage.Fleet);
        chrome.Nodes.Picked.ShouldBe([Remote.Key, Here.Key], ignoreOrder: true);
        chrome.Fleet.Selected.ShouldBe(1);
        // Only the move onto Fleet is left behind it, from Home.
        chrome.CanGoForward.ShouldBeTrue();
        chrome.Back().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Home);
        chrome.CanGoBack.ShouldBeFalse();
    }

    [Fact]
    public void BackFromAFlightsPageReturnsToTheCanvas()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Flights.Mode = FlightsViewMode.Canvas;
        chrome.Show(PilotPage.Flights);
        window.Draw();
        chrome.Flights.IsDetailOpen.ShouldBeFalse();

        // A row opened from inside the page (Enter, a click) records as the rail does.
        chrome.Flights.OpenDetail("TIA2");
        window.Draw();
        chrome.Flights.OpenCode.ShouldBe("TIA2");

        chrome.Back().ShouldBeTrue();
        window.Draw();
        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.IsDetailOpen.ShouldBeFalse();
        chrome.Flights.CanvasShown.ShouldBeTrue();
    }

    [Fact]
    public void BackThenForwardReturnsToWhereItWas()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Flights);
        chrome.Flights.OpenDetail("TIA1");
        chrome.Show(PilotPage.Sessions);
        chrome.Sessions.Transcript.Open(window.Sessions().Lines[0]);

        chrome.Back().ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Back().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.OpenCode.ShouldBe("TIA1");
        chrome.CanGoForward.ShouldBeTrue();

        chrome.Forward().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Forward().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();
        chrome.Sessions.Transcript.RowId.ShouldBe(window.Sessions().Lines[0].Row.Id);
        chrome.CanGoForward.ShouldBeFalse();
        chrome.Forward().ShouldBeFalse();
    }

    [Fact]
    public void ANewMoveAfterBackDropsTheEntriesForward()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Sessions);
        chrome.Show(PilotPage.Flights);
        chrome.Back().ShouldBeTrue();
        chrome.CanGoForward.ShouldBeTrue();

        chrome.Show(PilotPage.Jobs);

        chrome.CanGoForward.ShouldBeFalse();
        chrome.Forward().ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Jobs);
        chrome.Back().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);
    }

    [Fact]
    public void BackWithNothingToGoBackToDoesNothing()
    {
        using var window = new Window();
        var chrome = window.Chrome;

        chrome.CanGoBack.ShouldBeFalse();
        chrome.Back().ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Home);

        // Showing the page it is already on is no move.
        chrome.Show(PilotPage.Home);
        chrome.CanGoBack.ShouldBeFalse();
    }

    [Fact]
    public void RestoringRecordsNothingAndTheHostKeepsItsOwnPage()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        var host = PilotPage.Home;
        chrome.LinkRepos(page => host = page);
        chrome.Show(PilotPage.Sessions);
        chrome.Show(PilotPage.Fleet);

        chrome.Back().ShouldBeTrue();
        host.ShouldBe(PilotPage.Sessions);
        chrome.Back().ShouldBeTrue();
        host.ShouldBe(PilotPage.Home);
        chrome.Back().ShouldBeFalse();
        chrome.Forward().ShouldBeTrue();
        chrome.Forward().ShouldBeTrue();
        host.ShouldBe(PilotPage.Fleet);
    }

    private static readonly InputEvent AltLeft = new InputEvent.KeyDown(InputKey.Left, InputModifier.Alt);
    private static readonly InputEvent AltRight = new InputEvent.KeyDown(InputKey.Right, InputModifier.Alt);

    // Two moves made and one undone: the window is on Sessions, with Flights to go forward to and Home to go back to.
    private static PilotChrome<RgbaImage> OnSessionsBetweenHomeAndFlights(Window window)
    {
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Sessions);
        chrome.Show(PilotPage.Flights);
        chrome.Back().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        return chrome;
    }

    [Fact]
    public void AltLeftAndAltRightGoBackAndForward()
    {
        using var window = new Window();
        var chrome = OnSessionsBetweenHomeAndFlights(window);

        chrome.HandleInput(AltRight).ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.HandleInput(AltLeft).ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.HandleInput(AltLeft).ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Home);

        // Nothing to go back to: the key is still the window's, and does nothing.
        chrome.HandleInput(AltLeft).ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Home);

        // Left alone, or with another modifier, it is not Back.
        chrome.HandleInput(new InputEvent.KeyDown(InputKey.Left)).ShouldBeFalse();
        chrome.HandleInput(new InputEvent.KeyDown(InputKey.Left, InputModifier.Ctrl)).ShouldBeFalse();
    }

    [Fact]
    public void TheMouseBackAndForwardButtonsGoBackAndForward()
    {
        using var window = new Window();
        var chrome = OnSessionsBetweenHomeAndFlights(window);

        chrome.HandleInput(new InputEvent.MouseDown(10, 10, MouseButton.Forward)).ShouldBeTrue();
        chrome.HandleInput(new InputEvent.MouseUp(10, 10, MouseButton.Forward)).ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Flights);

        // One press is one step: the release goes with it.
        chrome.HandleInput(new InputEvent.MouseDown(10, 10, MouseButton.Back)).ShouldBeTrue();
        chrome.HandleInput(new InputEvent.MouseUp(10, 10, MouseButton.Back)).ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Sessions);

        chrome.HandleInput(new InputEvent.MouseDown(10, 10, MouseButton.Left)).ShouldBeFalse();
        chrome.HandleInput(new InputEvent.MouseUp(10, 10, MouseButton.Left)).ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Sessions);
    }

    [Fact]
    public void EscapeOnAnOpenTranscriptGoesUp()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Fleet);
        chrome.Show(PilotPage.Sessions);
        window.Draw();
        chrome.Sessions.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();

        chrome.Sessions.HandleInput(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();

        // Up, recorded as a move: the rail's back returns to the transcript.
        chrome.Sessions.Transcript.IsOpen.ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Back().ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public void EscapeOnAnOpenFlightPageGoesUpToFlights()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Play.ShowEverything();
        chrome.Show(PilotPage.Flights);
        window.Draw();
        chrome.Flights.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        chrome.Flights.IsDetailOpen.ShouldBeTrue();

        chrome.Flights.HandleInput(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();

        chrome.Flights.IsDetailOpen.ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Flights);
        // A move of its own: the rail's back returns to the flight's page.
        chrome.Back().ShouldBeTrue();
        chrome.Flights.IsDetailOpen.ShouldBeTrue();
    }

    [Fact]
    public void TheFlightsAndTheTranscriptsPillsGoUp()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Fleet);
        chrome.Show(PilotPage.Flights);
        chrome.Flights.OpenDetail("TIA1");
        window.Draw();

        Press(window, chrome.Flights, "flight:back");

        // Up, recorded as a move: the Flights page, the flight's page one step back.
        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.IsDetailOpen.ShouldBeFalse();
        chrome.CanGoBack.ShouldBeTrue();

        chrome.Show(PilotPage.Sessions);
        chrome.Sessions.Transcript.Open(window.Sessions().Lines[0]);
        window.Draw();
        Press(window, chrome.Sessions, "transcript:back");
        chrome.Sessions.Transcript.IsOpen.ShouldBeFalse();
        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Back().ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();
    }

    private static PullRequestRow PrOf(string flight) => new()
    {
        Repo = "SharpAstro/pilot",
        Number = 1,
        Title = "t",
        Url = "https://github.com/SharpAstro/pilot/pull/1",
        Flight = flight, Kind = PullRequestKind.Ready, Label = "Ready",
    };

    private static void OpenFromPullRequestPage(Window window, string flight)
    {
        var chrome = window.Chrome;
        chrome.LinkPullRequests();
        chrome.Show(PilotPage.PullRequests);
        window.Draw();
        chrome.PullRequests.OnFlight.ShouldNotBeNull()(PrOf(flight));
        window.Draw();
        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.OpenCode.ShouldBe(flight);
    }

    [Fact]
    public void TheFlightsPillGoesUpToTheFlightsPageInItsModeWithTheFlightSelected()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Flights.Mode = FlightsViewMode.Grid;
        OpenFromPullRequestPage(window, "TIA2");

        Press(window, chrome.Flights, "flight:back");

        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.IsDetailOpen.ShouldBeFalse();
        chrome.Flights.Mode.ShouldBe(FlightsViewMode.Grid);
        chrome.Flights.FocusCode.ShouldBe("TIA2");

        // The rail's back is history: the flight's page again, not the Pull requests page.
        chrome.Back().ShouldBeTrue();
        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.OpenCode.ShouldBe("TIA2");
    }

    [Fact]
    public void EscapeOnAFlightPageDoesWhatTheFlightsPillDoes()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Flights.Mode = FlightsViewMode.List;
        OpenFromPullRequestPage(window, "TIA2");

        chrome.Flights.HandleInput(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        window.Draw();

        chrome.Page.ShouldBe(PilotPage.Flights);
        chrome.Flights.IsDetailOpen.ShouldBeFalse();
        chrome.Flights.Mode.ShouldBe(FlightsViewMode.List);
        chrome.Flights.FocusCode.ShouldBe("TIA2");
        chrome.Back().ShouldBeTrue();
        chrome.Flights.OpenCode.ShouldBe("TIA2");
    }

    [Fact]
    public void TheFlightPagesUpPillNamesFlights()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Flights);
        chrome.Flights.OpenDetail("TIA1");
        window.Draw();

        var regions = new List<ClickableRegion>();
        chrome.Flights.CollectPaintedRegions(regions);
        var pill = regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == "flight:back");
        pill.Tooltip.ShouldNotBeNull().ShouldContain("Flights");
    }

    private static CardRow ACard() => new()
    {
        Id = "c1", Bin = CardBin.Ring, Kind = "waiting", Subject = "h-work", Title = "t", State = CardState.Open, At = Live.At,
    };

    [Fact]
    public void TheSessionsPillGoesUpToTheSessionsPageWithItsSessionSelected()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        var line = window.Sessions().Lines[1];
        chrome.Show(PilotPage.Home);
        chrome.Cards.OnTranscript.ShouldNotBeNull().Invoke(ACard(), line);
        window.Draw();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();

        Press(window, chrome.Sessions, "transcript:back");

        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Sessions.Transcript.IsOpen.ShouldBeFalse();
        chrome.Sessions.SelectedId.ShouldBe(line.Key);
        // A move of its own: the rail's back returns to the transcript.
        chrome.Back().ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();
        chrome.Sessions.Transcript.Key.ShouldBe(line.Key);
    }

    [Fact]
    public void EscapeOnATranscriptOpenedFromACardDoesWhatTheSessionsPillDoes()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        var line = window.Sessions().Lines[1];
        chrome.Show(PilotPage.Home);
        chrome.Cards.OnTranscript.ShouldNotBeNull().Invoke(ACard(), line);
        window.Draw();

        chrome.Sessions.HandleInput(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        window.Draw();

        chrome.Page.ShouldBe(PilotPage.Sessions);
        chrome.Sessions.Transcript.IsOpen.ShouldBeFalse();
        chrome.Sessions.SelectedId.ShouldBe(line.Key);
        chrome.Back().ShouldBeTrue();
        chrome.Sessions.Transcript.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public void TheTranscriptsUpPillNamesSessions()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        chrome.Show(PilotPage.Sessions);
        chrome.Sessions.Transcript.Open(window.Sessions().Lines[0]);
        window.Draw();

        var regions = new List<ClickableRegion>();
        chrome.Sessions.CollectPaintedRegions(regions);
        var pill = regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == "transcript:back");
        pill.Tooltip.ShouldNotBeNull().ShouldContain("Sessions");
    }

    [Fact]
    public void ABackPillWithNoHistoryStillClosesWhatItLeaves()
    {
        using var vessel = new RgbaImageRenderer(1280, 800);
        var sessions = new SessionsView<RgbaImage>(vessel);
        sessions.Transcript.Load = (_, _, _, _) => Task.FromResult(new TranscriptPage { Total = 0, Entries = [] });
        sessions.Transcript.Open(SessionLine.From(Live.Row("aaaa0000", "h-work", SessionState.Working), Live.At));

        sessions.Transcript.GoUp();

        sessions.Transcript.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public void TheBackControlIsDisabledWithNoHistoryAndGoesBackWhenClicked()
    {
        using var window = new Window();
        var chrome = window.Chrome;
        window.Draw();
        chrome.CanGoBack.ShouldBeFalse();
        var back = NavRegion(window, "nav:back");
        back.Tooltip.ShouldBe("Back (Alt+Left)");
        // Disabled: it is there and says so, and a press does nothing.
        back.IsDisabled.ShouldBeTrue();
        back.OnClick?.Invoke(InputModifier.None);
        chrome.Page.ShouldBe(PilotPage.Home);

        chrome.Show(PilotPage.Sessions);
        window.Draw();
        chrome.CanGoBack.ShouldBeTrue();
        NavRegion(window, "nav:forward").IsDisabled.ShouldBeTrue();
        var enabled = NavRegion(window, "nav:back");
        enabled.IsDisabled.ShouldBeFalse();
        enabled.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        chrome.Page.ShouldBe(PilotPage.Home);

        window.Draw();
        var forward = NavRegion(window, "nav:forward");
        forward.Tooltip.ShouldBe("Forward (Alt+Right)");
        forward.IsDisabled.ShouldBeFalse();
        forward.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        chrome.Page.ShouldBe(PilotPage.Sessions);
    }

    // Presses the button a view painted with this action.
    private static void Press(Window window, IPixelWidget view, string action)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        window.Draw();
    }

    private static ClickableRegion NavRegion(Window window, string action)
    {
        var regions = new List<ClickableRegion>();
        window.Chrome.Nav.CollectPaintedRegions(regions);
        return regions.First(r => r.Result is HitResult.ButtonHit b && b.Action == action);
    }

    [Fact]
    public void TheHistoryIsBounded()
    {
        var history = new NavigationHistory<int>(3);
        for (var i = 0; i < 5; i++)
        {
            history.Push(i);
        }

        history.BackCount.ShouldBe(3);
        history.Back(99, out var place).ShouldBeTrue();
        place.ShouldBe(4);
        history.Back(4, out place).ShouldBeTrue();
        history.Back(3, out place).ShouldBeTrue();
        place.ShouldBe(2);
        history.Back(2, out _).ShouldBeFalse();
    }
}
