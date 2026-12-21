using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using SharpAstro.Png;
using Shouldly;
using Xunit;
using static Pilot.Gui.Tests.PageButtonFeedbackTests;

namespace Pilot.Gui.Tests;

/// <summary>
/// A reboot being made ready (#916) in the window and the terminal: one band on Home and Flights in place of the maintenance line, saying where
/// the request stands, who is saved and what stays, with the button of its phase; Prepare to reboot on the Fleet row, after a confirm step.
/// All on the CPU render and the cell arrange, from the node's row alone.
/// </summary>
public sealed class RebootBandTests
{
    private static readonly DateTimeOffset At = Live.At;

    private const string LongWhy = "Windows Update needs the machine back before the owner's 09:00 meeting, so every flight on it must save its state and wait; the long reason goes on past one line to prove that it wraps and is never cut";

    private static RebootSessionRow Session(int i, bool saved, bool longName = false) => new()
    {
        Name = longName ? $"se1-pil{900 + i}-a-session-with-a-very-long-name-that-has-to-wrap-in-a-narrow-band" : $"se1-pil{900 + i}-leg{i}",
        Flight = $"PIL{900 + i}", File = $"flight-PIL{900 + i}-reboot-20261218-0900.md",
        Outcome = saved ? "saved" : null, Work = saved && i % 3 == 0 ? "2 commits not pushed" : null,
    };

    private static RebootRow Row(string phase, int sessions = 4, int saved = 2, bool longText = false, int stays = 1)
    {
        var all = Enumerable.Range(1, sessions).Select(i => Session(i, i <= saved || phase != RebootRow.Preparing, longText)).ToArray();
        return new RebootRow
        {
            Phase = phase, At = At, By = "seb", Why = longText ? LongWhy : "Windows Update",
            Told = sessions, Saved = all.Count(s => s.Outcome is not null), JobsRunning = phase == RebootRow.Preparing ? 1 : 0, JobsStopped = 0, FlightsPending = 0,
            Moved = [new RebootMovedRow { To = "DE1", Count = 2 }],
            Stays = [.. Enumerable.Range(1, stays).Select(i => new RebootStayRow { Flight = $"TIA{i}", Why = longText ? "no willing node answers the move, and the flight is held until one does" : "no node takes it" })],
            Sessions = all,
        };
    }

    private static RebootRow Phased(string phase) => Row(phase, saved: phase == RebootRow.Preparing ? 2 : 4);

    private static ImmutableArray<Layout.ArrangedNode<float>> Arrange(Layout.Node tree, RgbaImageRenderer renderer, float width) =>
        Layout.Engine.Arrange(tree, new Rect<float>(0, 0, width, 6000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static Layout.Node Page(RebootRow row, Palette p, float width, Presses? presses = null, Func<string, Task<string?>>? send = null) =>
        Layout.Builder.VStack(RebootBand.Build<RgbaImage>(row, p, send ?? Taken.By<string>(_ => { }), "home:", presses)).Pad(16f, 4f).WStar().HAuto();

    private static List<(string Text, RGBAColor32 Color, Rect<float> Bounds)> Texts(ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
            .Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Color, a.Bounds))];

    // The words of a cell arrangement, from its text leaves (Describe is a tree dump that does not carry every leaf).
    private static string CellWords(ImmutableArray<Layout.ArrangedNode<int>> arranged) =>
        Regex.Replace(string.Join(" ", arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).Select(a => ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value)), @"\s+", " ");

    private static string Said(IEnumerable<(string Text, RGBAColor32 Color, Rect<float> Bounds)> runs) => Regex.Replace(string.Concat(runs.Select(r => r.Text)), @"\s+", " ").Trim();

    [Theory]
    [InlineData(RebootRow.Preparing, 760)]
    [InlineData(RebootRow.Preparing, 1600)]
    [InlineData(RebootRow.Ready, 760)]
    [InlineData(RebootRow.Ready, 1600)]
    [InlineData(RebootRow.Rebooted, 760)]
    [InlineData(RebootRow.Rebooted, 1600)]
    public void EachStateSaysItsCountsSessionsStaysAndHasTheRightButton(string phase, int width)
    {
        var row = Phased(phase);
        using var renderer = new RgbaImageRenderer((uint)width, 800);

        var arranged = Arrange(Page(row, Palette.Standard, width), renderer, width);
        var said = Said(Texts(arranged));

        said.ShouldContain(RebootBand.PhaseWord(row));
        said.ShouldContain(row.Counts);
        // The phase once, and no CLI command beside the button that does the same.
        Regex.Count(said, Regex.Escape(RebootBand.PhaseWord(row))).ShouldBe(1);
        said.ShouldNotContain("pilot node reboot");
        if (phase == RebootRow.Preparing)
        {
            said.ShouldContain("2 of 4 saved");
            said.ShouldContain("told, waiting for its file");
        }
        said.ShouldContain("se1-pil901-leg1: saved");
        said.ShouldContain("TIA1 stays here: no node takes it");
        said.ShouldContain($"Asked by seb at {row.AskedAt}: Windows Update");
        var buttons = arranged.Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(b => b.Action).ToList();
        buttons.ShouldBe([phase == RebootRow.Rebooted ? "home:reboot:done" : "home:reboot:cancel"]);
        Texts(arranged).Select(t => t.Text).ShouldContain(phase == RebootRow.Rebooted ? "Resume sessions" : "Cancel reboot");
    }

    [Fact]
    public void TheBandNamesItsPhaseInWordsNotOnlyInColour()
    {
        RebootBand.PhaseWord(Phased(RebootRow.Preparing)).ShouldBe("Preparing to reboot");
        RebootBand.PhaseWord(Phased(RebootRow.Ready)).ShouldBe("Ready to reboot");
        RebootBand.PhaseWord(Phased(RebootRow.Rebooted)).ShouldBe("Rebooted, waiting for Resume");
        Phased(RebootRow.Preparing).Headline.ShouldStartWith("Preparing to reboot (asked ");
        Phased(RebootRow.Ready).Headline.ShouldStartWith("Ready to reboot: 2 moved to DE1, 4 saved here, 1 stays");
        Phased(RebootRow.Rebooted).Headline.ShouldEndWith("4 of 4 sessions were saved. pilot node reboot done resumes them");
    }

    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public void LongNamesManySessionsAndALongReasonWrapWithNothingCutOrOverDrawn(int width, bool night)
    {
        var p = night ? Palette.Night : Palette.Standard;
        var row = Row(RebootRow.Preparing, sessions: 12, saved: 5, longText: true, stays: 5);
        using var renderer = new RgbaImageRenderer((uint)width, 800);

        var arranged = Arrange(Page(row, p, width), renderer, width);
        var texts = Texts(arranged);

        TextOverlap.Faults(arranged).ShouldBeEmpty();
        texts.ShouldAllBe(t => t.Bounds.X >= -0.5f && t.Bounds.X + t.Bounds.Width <= width + 0.5f, "no text runs past the page");
        var said = Said(texts);
        said.ShouldContain(Regex.Replace(LongWhy, @"\s+", " "));
        said.ShouldContain("and 7 more sessions: see the Sessions page");
        said.ShouldContain("and 2 more flights stay here");
        // The whole of a long session name is there, wrapped and not cut.
        said.ShouldContain("a-session-with-a-very-long-name-that-has-to-wrap-in-a-narrow-band");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TextMeetsFourPointFiveToOneOnTheBandsGroundAndTheStripeIsNotTheOnlySignal(bool night)
    {
        var p = night ? Palette.Night : Palette.Standard;
        using var renderer = new RgbaImageRenderer(760, 800);
        foreach (var phase in new[] { RebootRow.Preparing, RebootRow.Ready, RebootRow.Rebooted })
        {
            var arranged = Arrange(Page(Row(phase, sessions: 8, longText: true), p, 760), renderer, 760);
            var buttons = arranged.Where(a => a.Node.Hit is HitResult.ButtonHit).Select(a => a.Bounds).ToList();
            foreach (var (text, color, bounds) in Texts(arranged))
            {
                if (buttons.Any(b => bounds.X >= b.X - 0.5f && bounds.Y >= b.Y - 0.5f && bounds.X + bounds.Width <= b.X + b.Width + 0.5f && bounds.Y + bounds.Height <= b.Y + b.Height + 0.5f))
                {
                    continue;
                }
                Contrast.Ratio(color, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5, $"{text} on the band ({phase}, night {night})");
            }
        }
    }

    private static HomeScreen EmptyHome() => new(new FlightsScreen([], "sample", At), new SessionsScreen([], "sample", At), new JobsScreen([], "sample", At), CardsScreen.Empty);

    [Fact]
    public void TheBandReplacesTheMaintenanceLineOnHomeAndFlightsAndIsGoneOnceResumed()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var home = new HomeView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Maintenance = true };
        var flights = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Maintenance = true };
        var empty = new FlightsScreen([], "sample", At);
        string HomeWords() => Said(Texts(Arrange(home.Tree(EmptyHome()), renderer, 1600)));
        string FlightsWords() => Said(Texts(Arrange(flights.Tree(empty), renderer, 1600)));

        HomeWords().ShouldContain("This node is in maintenance");
        FlightsWords().ShouldContain("This node is in maintenance");

        home.Reboot = flights.Reboot = Phased(RebootRow.Preparing);
        foreach (var words in new[] { HomeWords(), FlightsWords() })
        {
            words.ShouldContain("Preparing to reboot");
            words.ShouldNotContain("This node is in maintenance", Case.Sensitive, "the band replaces the maintenance line");
        }

        // Resumed: the node's row has no request, and the line is the maintenance line again (or nothing, once maintenance is off).
        home.Reboot = flights.Reboot = null;
        HomeWords().ShouldNotContain("Preparing to reboot");
        FlightsWords().ShouldNotContain("Preparing to reboot");
        home.Maintenance = flights.Maintenance = false;
        HomeWords().ShouldNotContain("maintenance");
    }

    [Theory]
    [InlineData(RebootRow.Preparing, "cancel", "Cancel reboot")]
    [InlineData(RebootRow.Ready, "cancel", "Cancel reboot")]
    [InlineData(RebootRow.Rebooted, "done", "Resume sessions")]
    public void TheTerminalShowsTheSameStatesInCellsAndTheButtonSendsItsVerb(string phase, string verb, string label)
    {
        using var renderer = new RgbaImageRenderer(100, 100);
        var sent = new List<string>();
        var home = new HomeView<RgbaImage>(renderer) { Reboot = Phased(phase), OnReboot = Taken.By<string>(sent.Add) };
        var arranged = Layout.Engine.Arrange(home.Tree(EmptyHome()), new Rect<int>(0, 0, 200, 200), CellMeasureContext.PixelAuthored);
        var described = CellWords(arranged);

        described.ShouldContain(RebootBand.PhaseWord(home.Reboot.ShouldNotBeNull()));
        described.ShouldContain(label);
        described.ShouldContain("se1-pil901-leg1: saved");
        var button = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == $"home:reboot:{verb}");
        CellLayout.HitTest(arranged, button.Bounds.X + 1, button.Bounds.Y);
        sent.ShouldBe([verb]);

        // No node to ask: no button.
        home.OnReboot = null;
        Layout.Engine.Arrange(home.Tree(EmptyHome()), new Rect<int>(0, 0, 200, 200), CellMeasureContext.PixelAuthored)
            .Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().ShouldNotContain(b => b.Action.StartsWith("home:reboot", StringComparison.Ordinal));
    }

    private static NodeSummary Summary(RebootRow? reboot = null) => new()
    {
        Connected = true, Status = "live", Stream = "s", Account = "ada@example.org", LiveSessions = 3, Places = new FlightPlaceCounts(0, 0, 0, 0, 0, 0),
        Node = new NodeInfo { WireVersion = 1, Version = "2.0.9", MachineName = "DESKTOP-7", MachinePrefix = "SE1", ProcessId = 1, StartedAt = At, DataFolder = "/d", SocketPath = "/s", Stream = "s", RebootRequest = reboot },
    };

    [Fact]
    public void PrepareToRebootAsksBeforeItSendsAndSaysWhatItDoes()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var fleet = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Fleet;
        var sent = new List<(string Where, string Verb)>();
        fleet.OnReboot = (line, verb) => { sent.Add((line.Where, verb)); return Task.FromResult<string?>(null); };
        var screen = new FleetScreen(
        [
            FleetLine.From("node.sock", here: true, canCommand: true, null, Summary()),
            FleetLine.From("10.0.0.9:47731", here: false, canCommand: false, null, Summary()),
        ], At);
        ImmutableArray<Layout.ArrangedNode<int>> Arranged() => Layout.Engine.Arrange(fleet.Tree(screen), new Rect<int>(0, 0, 220, 200), CellMeasureContext.PixelAuthored);
        void Click(string action)
        {
            var arranged = Arranged();
            var pill = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action);
            CellLayout.HitTest(arranged, pill.Bounds.X + 1, pill.Bounds.Y);
        }

        // Offered on the node this user may command, not on the one it only watches.
        Arranged().Select(a => a.Node.Hit).OfType<HitResult.ButtonHit>().Select(b => b.Action).Where(a => a.Contains("reboot", StringComparison.Ordinal))
            .ShouldBe(["fleet:node.sock:reboot-ask"]);
        CellWords(Arranged()).ShouldNotContain("saved and ended");

        Click("fleet:node.sock:reboot-ask");
        sent.ShouldBeEmpty("the first press only asks");
        var asked = CellWords(Arranged());
        var near = asked.IndexOf("Prepare to reboot", StringComparison.Ordinal);
        near.ShouldBeGreaterThanOrEqualTo(0, "the confirm step is shown: " + asked[^Math.Min(asked.Length, 600)..]);
        asked[near..].ShouldContain("3 sessions are saved and ended");
        asked.ShouldContain("nothing new starts");
        asked.ShouldContain("does not reboot the machine");

        Click("fleet:node.sock:reboot-no");
        sent.ShouldBeEmpty();
        CellWords(Arranged()).ShouldNotContain("saved and ended");

        Click("fleet:node.sock:reboot-ask");
        Click("fleet:node.sock:reboot-request");
        sent.ShouldBe([("node.sock", "request")]);
    }

    [Fact]
    public async Task TheRowsRebootButtonsKeepTheirWorkingWordsUntilTheRowShowsTheNewState()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var fleet = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Fleet;
        var node = new LateNode();
        fleet.OnReboot = (line, verb) => node.Ask($"{verb} {line.Where}");
        var screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary(Phased(RebootRow.Preparing)))], At);
        ImmutableArray<Layout.ArrangedNode<int>> Arranged() => Layout.Engine.Arrange(fleet.Tree(screen), new Rect<int>(0, 0, 300, 200), CellMeasureContext.PixelAuthored);
        bool Has(string action) => Arranged().Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action);
        void Click(string action)
        {
            var arranged = Arranged();
            var pill = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == action);
            CellLayout.HitTest(arranged, pill.Bounds.X + 1, pill.Bounds.Y);
        }
        async Task Taken(string where)
        {
            node.Answer(null);
            await Until(() => fleet.Presses.PendingOf(where) is null);
        }

        // Cancel reboot: Cancelling reboot… until the row has no request, never done.
        Click("fleet:node.sock:reboot-cancel");
        CellWords(Arranged()).ShouldContain("Cancelling reboot…");
        Has("fleet:node.sock:reboot-cancel").ShouldBeFalse();
        await Taken("node.sock");
        CellWords(Arranged()).ShouldContain("Cancelling reboot…");
        CellWords(Arranged()).ShouldNotContain("done");
        Has("fleet:node.sock:reboot-cancel").ShouldBeFalse();
        screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary())], At);
        CellWords(Arranged()).ShouldNotContain("Cancelling reboot…");
        CellWords(Arranged()).ShouldContain("Prepare to reboot");

        // Prepare is pressed in the confirm block, which closes: the row's button reads Preparing to reboot… until the row has the request.
        Click("fleet:node.sock:reboot-ask");
        Click("fleet:node.sock:reboot-request");
        CellWords(Arranged()).ShouldContain("Preparing to reboot…");
        await Taken("node.sock");
        CellWords(Arranged()).ShouldContain("Preparing to reboot…");
        CellWords(Arranged()).ShouldNotContain("done");
        screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary(Phased(RebootRow.Rebooted)))], At);
        CellWords(Arranged()).ShouldNotContain("Preparing to reboot…");

        // Resume sessions: Resuming sessions… until the request is gone.
        Click("fleet:node.sock:reboot-done");
        CellWords(Arranged()).ShouldContain("Resuming sessions…");
        await Taken("node.sock");
        CellWords(Arranged()).ShouldContain("Resuming sessions…");
        screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary())], At);
        CellWords(Arranged()).ShouldNotContain("Resuming sessions…");
    }

    [Fact]
    public async Task ARowsCancelWaitDoesNotCaptureTheNextRequest()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var fleet = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Fleet;
        var clock = new FakeClock();
        fleet.Presses.Time = clock;
        var node = new LateNode();
        fleet.OnReboot = (line, verb) => node.Ask($"{verb} {line.Where}");
        var screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary(Phased(RebootRow.Preparing)))], At);
        ImmutableArray<Layout.ArrangedNode<int>> Arranged() => Layout.Engine.Arrange(fleet.Tree(screen), new Rect<int>(0, 0, 300, 200), CellMeasureContext.PixelAuthored);
        bool Has() => Arranged().Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == "fleet:node.sock:reboot-cancel");

        var pill = Arranged().First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == "fleet:node.sock:reboot-cancel");
        CellLayout.HitTest(Arranged(), pill.Bounds.X + 1, pill.Bounds.Y);
        node.Answer(null);
        await Until(() => fleet.Presses.PendingOf("node.sock") is null);
        CellWords(Arranged()).ShouldContain("Cancelling reboot…");

        screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary())], At);
        CellWords(Arranged()).ShouldContain("Prepare to reboot");
        clock.Advance(TimeSpan.FromSeconds(5));
        screen = new FleetScreen([FleetLine.From("node.sock", here: true, canCommand: true, null, Summary(Phased(RebootRow.Preparing)))], At);
        Has().ShouldBeTrue();
        CellWords(Arranged()).ShouldNotContain("Cancelling reboot…");
    }

    /// <summary>A cancelled request's wait goes with its band: a new request in the same phase gets the idle Cancel reboot, not a dead one.</summary>
    [Fact]
    public async Task ACancelWaitDoesNotCaptureTheNextRequestOnTheBand()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var clock = new FakeClock();
        var presses = new Presses { Time = clock };
        const string hit = "home:reboot:cancel";
        bool HasHit(RebootRow row) => Arrange(Page(row, Palette.Standard, 900, presses), renderer, 900).Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == hit);

        HasHit(Phased(RebootRow.Preparing)).ShouldBeTrue();
        await presses.PressAsync(RebootBand.PressKey, hit, _ => Task.FromResult<string?>(null), TestContext.Current.CancellationToken, stateAtPress: "reboot:" + RebootRow.Preparing);
        // The row loses its request: the page draws no band.
        RebootBand.Gone(presses, "home:");
        clock.Advance(TimeSpan.FromSeconds(5));
        var words = Texts(Arrange(Page(Phased(RebootRow.Preparing), Palette.Standard, 900, presses), renderer, 900)).Select(t => t.Text).ToList();
        words.ShouldContain("Cancel reboot");
        words.ShouldNotContain("Cancelling reboot…");
        HasHit(Phased(RebootRow.Preparing)).ShouldBeTrue();
    }

    /// <summary>
    /// The pages, not the band: a draw of Home with no request drops the wait of its Cancel press, so the next request's band has the idle
    /// Cancel reboot with its hit (HomeView's no-request branch calls RebootBand.Gone).
    /// </summary>
    [Fact]
    public async Task HomeDrawnWithNoRequestDropsTheCancelWaitSoTheNextRequestHasItsButton()
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var clock = new FakeClock();
        var home = new HomeView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Reboot = Phased(RebootRow.Preparing), OnReboot = Taken.By<string>(_ => { }) };
        home.Presses.Time = clock;
        const string hit = "home:reboot:cancel";
        ImmutableArray<Layout.ArrangedNode<float>> Draw() => Arrange(home.Tree(EmptyHome()), renderer, 900);

        Draw().Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == hit).ShouldBeTrue();
        await home.Presses.PressAsync(RebootBand.PressKey, hit, _ => Task.FromResult<string?>(null), TestContext.Current.CancellationToken, stateAtPress: "reboot:" + RebootRow.Preparing);
        Said(Texts(Draw())).ShouldContain("Cancelling reboot…");

        // The cancel took: the node's row has no request, and Home draws no band.
        home.Reboot = null;
        Draw();
        // A new request in the same phase, well inside TakenFor.
        clock.Advance(TimeSpan.FromSeconds(5));
        home.Reboot = Phased(RebootRow.Preparing);
        var arranged = Draw();
        var words = Texts(arranged).Select(t => t.Text).ToList();
        words.ShouldContain("Cancel reboot");
        words.ShouldNotContain("Cancelling reboot…");
        arranged.Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == hit).ShouldBeTrue();
    }

    /// <summary>
    /// As on Home, for Flights: a draw with no request, and a draw with a flight's page open (which takes the band's place), each drop the wait of
    /// the band's Cancel press, so the next request's band on the list has the idle Cancel reboot with its hit.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FlightsDrawnWithoutItsBandDropsTheCancelWaitSoTheNextRequestHasItsButton(bool openFlight)
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var clock = new FakeClock();
        var flights = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Reboot = Phased(RebootRow.Preparing), OnReboot = Taken.By<string>(_ => { }) };
        flights.Presses.Time = clock;
        var flight = new FlightRow
        {
            Code = "PIL777", Repo = "pilot", RepoPath = "/r/pilot", Issue = 777, Title = "A flight", Branch = "flight/pil777",
            Worktree = "/r/pilot/.claude/worktrees/pil777", Base = "origin/main", State = FlightState.Flying, CreatedAt = At,
        };
        var screen = new FlightsScreen([.. FlightLine.Build([flight], [], At)], "sample", At);
        const string hit = "flights:reboot:cancel";
        ImmutableArray<Layout.ArrangedNode<float>> Draw() => Arrange(flights.Tree(screen), renderer, 900);

        Draw().Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == hit).ShouldBeTrue();
        await flights.Presses.PressAsync(RebootBand.PressKey, hit, _ => Task.FromResult<string?>(null), TestContext.Current.CancellationToken, stateAtPress: "reboot:" + RebootRow.Preparing);
        Said(Texts(Draw())).ShouldContain("Cancelling reboot…");

        if (openFlight)
        {
            // The flight's page takes the list's place, and with it the band's: the request is still there, its button is not drawn.
            flights.OpenDetail("PIL777");
            Draw();
            flights.CloseDetail();
        }
        else
        {
            flights.Reboot = null;
            Draw();
            flights.Reboot = Phased(RebootRow.Preparing);
        }
        clock.Advance(TimeSpan.FromSeconds(5));
        var arranged = Draw();
        var words = Texts(arranged).Select(t => t.Text).ToList();
        words.ShouldContain("Cancel reboot");
        words.ShouldNotContain("Cancelling reboot…");
        arranged.Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == hit).ShouldBeTrue();
    }

    [Theory]
    [InlineData(RebootRow.Preparing, "home:reboot:cancel", "Cancel reboot", "Cancelling reboot…")]
    [InlineData(RebootRow.Rebooted, "home:reboot:done", "Resume sessions", "Resuming sessions…")]
    public async Task TheBandsButtonKeepsItsWorkingWordsUntilThePhaseChangesAndNeverReadsDone(string phase, string hit, string label, string working)
    {
        using var renderer = new RgbaImageRenderer(900, 800);
        var clock = new FakeClock();
        var presses = new Presses { Time = clock };
        var row = Phased(phase);
        List<string> Words() => [.. Texts(Arrange(Page(row, Palette.Standard, 900, presses), renderer, 900)).Select(t => t.Text)];
        bool HasHit() => Arrange(Page(row, Palette.Standard, 900, presses), renderer, 900).Any(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == hit);

        Words().ShouldContain(label);
        await presses.PressAsync(RebootBand.PressKey, hit, _ => Task.FromResult<string?>(null), TestContext.Current.CancellationToken, stateAtPress: "reboot:" + row.Phase);
        foreach (var seconds in new[] { 0, 4, 100 })
        {
            clock.Advance(TimeSpan.FromSeconds(seconds));
            Words().ShouldContain(working);
            Words().ShouldNotContain("done");
            Words().ShouldNotContain(label);
            HasHit().ShouldBeFalse();
        }

        // The row moves on (no request here is the band gone, so the next phase stands for it): the button is the new phase's, never done.
        row = Phased(RebootRow.Ready);
        Words().ShouldNotContain("done");
        Words().ShouldNotContain(working);

        // A lost read: the row never changes, and past TakenFor the idle button is back.
        row = Phased(phase);
        await presses.PressAsync(RebootBand.PressKey, hit, _ => Task.FromResult<string?>(null), TestContext.Current.CancellationToken, stateAtPress: "reboot:" + row.Phase);
        Words().ShouldContain(working);
        clock.Advance(TimeSpan.FromMinutes(3));
        Words().ShouldContain(label);
        HasHit().ShouldBeTrue();
    }

    [Fact]
    public void AnotherNodesRequestIsOnItsFleetRowWithItsPhaseButton()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var fleet = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Fleet;
        var sent = new List<string>();
        fleet.OnReboot = (_, verb) => { sent.Add(verb); return Task.FromResult<string?>(null); };
        var screen = new FleetScreen([FleetLine.From("10.0.0.7:47731", here: false, canCommand: true, null, Summary(Phased(RebootRow.Rebooted)))], At);
        var arranged = Layout.Engine.Arrange(fleet.Tree(screen), new Rect<int>(0, 0, 220, 200), CellMeasureContext.PixelAuthored);

        CellWords(arranged).ShouldContain("Rebooted, waiting for Resume: 4 of 4 saved");
        var pill = arranged.First(a => a.Node.Hit is HitResult.ButtonHit b && b.Action == "fleet:10.0.0.7:47731:reboot-done");
        CellLayout.HitTest(arranged, pill.Bounds.X + 1, pill.Bounds.Y);
        sent.ShouldBe(["done"]);
    }

    [Fact]
    public void AChangeOfTheRequestDrawsANewFrameOnAnIdlePage()
    {
        var nodes = new NodeFilter();
        var none = Pilot.Gui.FrameWatch.Header(true, false, null, nodes, null, null);
        var preparing = Pilot.Gui.FrameWatch.Header(true, false, null, nodes, null, Phased(RebootRow.Preparing));
        preparing.ShouldNotBe(none);
        Pilot.Gui.FrameWatch.Header(true, false, null, nodes, null, Phased(RebootRow.Preparing)).ShouldBe(preparing, "the same request is the same frame");
        var more = Phased(RebootRow.Preparing) with { Sessions = [.. Phased(RebootRow.Preparing).Sessions.ShouldNotBeNull().Select((s, i) => i == 2 ? s with { Outcome = "saved" } : s)], Saved = 3 };
        Pilot.Gui.FrameWatch.Header(true, false, null, nodes, null, more).ShouldNotBe(preparing, "a session saved");
        Pilot.Gui.FrameWatch.Header(true, false, null, nodes, null, Phased(RebootRow.Ready)).ShouldNotBe(preparing, "ready");
        Pilot.Gui.FrameWatch.Header(true, false, null, nodes, null, Phased(RebootRow.Preparing) with { Why = "another reason" }).ShouldNotBe(preparing, "why changed");
    }

    [Fact]
    public void ARowTheNodeKeepsQuietPutsNothingOnTheStreamAndAChangeDoes()
    {
        var a = new NodeRow { Reboot = Phased(RebootRow.Preparing) };
        var b = new NodeRow { Reboot = Phased(RebootRow.Preparing) };
        NodeRow.Differs(a, b).ShouldBeFalse();
        NodeRow.Differs(a, new NodeRow { Reboot = Phased(RebootRow.Ready) }).ShouldBeTrue();
        NodeRow.Differs(a, new NodeRow()).ShouldBeTrue("a request cancelled");
    }

    [Fact]
    public void AnOlderNodesRowReadsAsNoRequest()
    {
        System.Text.Json.JsonSerializer.Deserialize("{\"maintenance\":true}", PilotJsonContext.Default.NodeRow).ShouldNotBeNull().Reboot.ShouldBeNull();
    }

    [Theory]
    [InlineData(500)]
    [InlineData(1600)]
    public void FortySessionsInTheBandKeepThePagesFrameTimeBound(int width)
    {
        var row = Row(RebootRow.Preparing, sessions: 40, saved: 12, longText: true, stays: 6);
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var home = new HomeView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Reboot = row, OnReboot = _ => Task.FromResult<string?>(null) };
        var ctx = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);
        var cpu = new double[3];
        for (var i = 0; i < cpu.Length; i++)
        {
            (_, cpu[i]) = ThreadCpu.Time(() => Layout.Engine.Arrange(home.Tree(EmptyHome()), new Rect<float>(0, 0, width, 900), ctx));
        }

        // The same generous bound as the other pages' (PageFrameTimeTests): it catches a band that turned quadratic, not a slow GPU.
        cpu.Skip(1).Max().ShouldBeLessThan(1000d);
        // The band lists a few sessions and says how many more, so 40 sessions do not make the page 40 rows taller.
        Said(Texts(Arrange(home.Tree(EmptyHome()), renderer, width))).ShouldContain($"and {40 - RebootBand.MaxSessions} more sessions");
    }

    /// <summary>Every state at both widths in the standard and the night palette, as the page paints it; kept where the job's artifacts go (or PILOT_TEST_CAPTURE).</summary>
    [Theory]
    [InlineData(760, false)]
    [InlineData(760, true)]
    [InlineData(1600, false)]
    [InlineData(1600, true)]
    public void EveryStateIsCaptured(int width, bool night)
    {
        var dir = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } given && Directory.Exists(given) ? given
            : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } art ? art : null;
        if (dir is null)
        {
            return;
        }
        var states = new (string Name, RebootRow? Row)[]
        {
            ("before", null), ("preparing", Phased(RebootRow.Preparing)), ("ready", Phased(RebootRow.Ready)), ("rebooted", Phased(RebootRow.Rebooted)),
            ("many-long", Row(RebootRow.Preparing, sessions: 40, saved: 12, longText: true, stays: 5)),
        };
        foreach (var (name, row) in states)
        {
            using var renderer = new RgbaImageRenderer((uint)width, 760);
            var home = new HomeView<RgbaImage>(renderer)
            {
                FontPath = SessionsCapture.FontPath, Maintenance = true, Reboot = row, OnReboot = _ => Task.FromResult<string?>(null),
                Night = night ? new NightSwitch { On = true } : null,
            };
            home.Render(EmptyHome(), new RectF32(0, 0, width, 760));
            File.WriteAllBytes(Path.Combine(dir, $"reboot-{name}-{width}-{(night ? "night" : "standard")}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 760));
        }
    }
}
