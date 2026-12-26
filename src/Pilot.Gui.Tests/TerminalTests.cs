using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// pilot-tui's screen: the GUI's own trees arranged in terminal cells (Console.Lib's CellLayout, pixel-authored), so the
/// same rows and buttons land in cells, and a click on a cell runs what a click on the pixels would.
/// </summary>
public sealed class TerminalTests
{
    private static FlightsScreen Screen()
    {
        var flight = new FlightRow
        {
            Code = "TIA1611", Repo = "tianwen", RepoPath = "/r", Issue = 1611, Title = "Planets on the GPU", Branch = "flight/tia1611",
            Worktree = "/r/w", Base = "origin/main", State = FlightState.Flying, CreatedAt = Live.At,
        };
        LegRow[] legs =
        [
            new() { Flight = "TIA1611", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done },
            new() { Flight = "TIA1611", Name = "render", Order = 2, Goal = "g", DoneWhen = "d", State = LegState.Planned },
        ];
        return new FlightsScreen(FlightLine.Build([flight], [], Live.At, legs), "live", Live.At);
    }

    [Fact]
    public void TheFlightsPageLandsInCellsWithItsButtonsAndNoCommandBar()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        var flights = chrome.Flights;
        flights.CanvasAvailable = false; // as pilot-tui sets it: cells keep the list
        flights.CanCommand = true;
        var acted = new List<FlightAction>();
        flights.OnAction = Taken.By<FlightAction>(acted.Add);

        var arranged = Layout.Engine.Arrange(flights.Tree(Screen()), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored);
        var described = CellLayout.Describe(arranged);

        described.ShouldContain("TIA1611");
        described.ShouldContain("Planets on the GPU");
        described.ShouldContain("Start render");
        // No command bar: no field in the cells until a why is asked, and no hint of Ctrl+K.
        CellLayout.TextInputs(arranged).ShouldBeEmpty();
        described.ShouldNotContain("Ctrl+K");

        // A click on the button's cell runs it, as a click on its pixels does in the window.
        var button = arranged.First(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Start render" } } || a.Node.Hit is HitResult.ButtonHit { Action: "flight:TIA1611:start-leg" });
        CellLayout.HitTest(arranged, button.Bounds.X + 1, button.Bounds.Y);
        acted.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.StartLeg);
    }

    [Fact]
    public void AFlightsMenuOffersItsActionsItsFoldersAndCopiesAndTheQuestionMarkSaysWhereThingsAre()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        var flights = chrome.Flights;
        flights.CanvasAvailable = false;
        flights.CanCommand = true;
        var acted = new List<FlightAction>();
        var copied = new List<string>();
        flights.OnAction = Taken.By<FlightAction>(acted.Add);
        flights.OnOpenPath = _ => { };
        flights.CopyText = copied.Add;
        var screen = Screen();
        flights.Tree(screen);

        flights.OpenMenu(screen.Lines[0], 0, new PointerPress(10f, 10f, MouseButton.Right, InputModifier.None, 1));

        flights.MenuItems.Select(i => i.Label).ShouldBe(["Start render", "Remove render…", "Plan a leg…", "Hold…", "Wait for…", "Open flight", "Open its plane's folder", "Open its repo's folder", "Copy TIA1611", "Copy its branch"]);
        flights.MenuItems[0].OnChoose.ShouldNotBeNull()();
        acted.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.StartLeg);
        flights.MenuItems[^1].OnChoose.ShouldNotBeNull()();
        copied.ShouldBe(["flight/tia1611"]);

        chrome.About.Facts = () => AboutFacts.For("pilot-gui", null, "node.sock");
        chrome.About.Toggle();
        var described = CellLayout.Describe(Layout.Engine.Arrange(flights.Tree(screen), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored));
        described.ShouldContain("pilot-gui");
        described.ShouldContain(NodeFeed.ClientVersion);
        described.ShouldContain("not answering on node.sock");
        described.ShouldContain("Ctrl+S");
        chrome.About.Close();
        CellLayout.Describe(Layout.Engine.Arrange(flights.Tree(screen), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored)).ShouldNotContain("Ctrl+S");
    }

    [Fact]
    public async Task ARemoveFromTheMenuAsksItsWhyInACellFieldAndPlanALegGoesToTheChat()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        var flights = chrome.Flights;
        flights.CanvasAvailable = false;
        flights.CanCommand = true;
        var acted = new List<FlightAction>();
        flights.OnAction = Taken.By<FlightAction>(acted.Add);
        var screen = Screen();
        flights.Tree(screen);

        flights.OpenMenu(screen.Lines[0], 0, new PointerPress(10f, 10f, MouseButton.Right, InputModifier.None, 1));
        flights.MenuItems.Single(i => i.Label == "Remove render…").OnChoose.ShouldNotBeNull()();

        // The field lands in the cells under the buttons, asking; Enter sends the verb with the why.
        acted.ShouldBeEmpty();
        var arranged = Layout.Engine.Arrange(flights.Tree(screen), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored);
        CellLayout.TextInputs(arranged).ShouldHaveSingleItem().ShouldBe(flights.WhyInput);
        CellLayout.Describe(arranged).ShouldContain("Enter sends");
        await flights.WhyInput.OnCommit.ShouldNotBeNull()("covered by parser");
        var sent = acted.ShouldHaveSingleItem();
        (sent.Verb, sent.Target).ShouldBe((Verbs.RemoveLeg, "flight/TIA1611/render"));
        sent.Args.ShouldBe(["covered by parser"]);
        CellLayout.TextInputs(Layout.Engine.Arrange(flights.Tree(screen), new Rect<int>(0, 0, 160, 50), CellMeasureContext.PixelAuthored)).ShouldBeEmpty();

        // Plan a leg says its start in the chat's box, which the terminal then holds the keyboard for.
        flights.OpenMenu(screen.Lines[0], 0, new PointerPress(10f, 10f, MouseButton.Right, InputModifier.None, 1));
        flights.MenuItems.Single(i => i.Label == "Plan a leg…").OnChoose.ShouldNotBeNull()();
        chrome.Page.ShouldBe(PilotPage.Chat);
        chrome.Chat.Input.Text.ShouldBe("plan a leg on TIA1611: ");
        acted.Count.ShouldBe(1);
    }

    [Fact]
    public void ANarrowTerminalDropsTheBranchAndSessionsColumns()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var flights = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)).Flights;
        flights.CanvasAvailable = false;

        CellLayout.Describe(Layout.Engine.Arrange(flights.Tree(Screen()), new Rect<int>(0, 0, 100, 40), CellMeasureContext.PixelAuthored))
            .ShouldNotContain("flight/tia1611");
        CellLayout.Describe(Layout.Engine.Arrange(flights.Tree(Screen()), new Rect<int>(0, 0, 200, 40), CellMeasureContext.PixelAuthored))
            .ShouldContain("flight/tia1611");
    }

    [Fact]
    public async Task EnterOpensTheSelectedSessionsTranscriptWhichFollowsItAndEscapeGoesBack()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var sessions = new SessionsView<RgbaImage>(vessel);
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var asked = new List<(string Row, int After)>();
        sessions.Transcript.Load = (row, _, after, _) =>
        {
            lock (asked)
            {
                asked.Add((row, after));
            }
            return Task.FromResult(after < 0
                ? new TranscriptPage
                {
                    Total = 3,
                    Entries =
                    [
                        new() { Index = 0, Kind = TranscriptKind.User, Text = "Fix the flaky clock test" },
                        new() { Index = 1, Kind = TranscriptKind.ToolUse, Tool = "Bash", Text = "dotnet test --filter Clock" },
                        new() { Index = 2, Kind = TranscriptKind.Error, Text = "1 failed\nClockTests.Ticks" },
                    ],
                }
                : new TranscriptPage { Total = 4, Entries = [new() { Index = 3, Kind = TranscriptKind.Assistant, Text = "Fixed it." }] });
        };
        string Described() => CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 200, 40), CellMeasureContext.PixelAuthored));
        Described();

        sessions.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        for (var i = 0; i < 100 && sessions.Transcript.Entries.Count < 4; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        sessions.Transcript.IsOpen.ShouldBeTrue();
        var described = TestText.Flat(Described());
        described.ShouldContain("Fix the flaky clock test");
        described.ShouldContain("Bash");
        described.ShouldContain("dotnet test --filter Clock");
        described.ShouldContain("ClockTests.Ticks");
        // What the assistant wrote is Markdown, a leaf a word.
        described.ShouldContain("Fixed it.");
        described.ShouldNotContain("Last response");
        // The first read asked for the last entries; the next only for what came after them.
        lock (asked)
        {
            asked.Take(2).ShouldBe([(screen.Lines[0].Row.Id, -1), (screen.Lines[0].Row.Id, 2)]);
        }

        sessions.HandleInput(new InputEvent.KeyDown(InputKey.Escape)).ShouldBeTrue();
        sessions.Transcript.IsOpen.ShouldBeFalse();
        Described().ShouldContain("Last response");
    }

    [Fact]
    public async Task ACallShowsAsAFoldedLineWithWhatItGaveBackBehindItsClickAndARefusedOneSaysWhy()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var sessions = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var copied = new List<string>();
        sessions.CopyText = copied.Add;
        sessions.Transcript.Load = (_, _, after, _) => Task.FromResult(after < 0
            ? new TranscriptPage
            {
                Total = 6,
                Entries =
                [
                    new() { Index = 0, Kind = TranscriptKind.ToolUse, Tool = "Bash", Text = "dotnet test", ToolUseId = "t1" },
                    new() { Index = 1, Kind = TranscriptKind.Assistant, Text = "Meanwhile, reading." },
                    new() { Index = 2, Kind = TranscriptKind.ToolResult, Text = "one\ntwo\nthree\nfour\nfive", ToolUseId = "t1" },
                    new() { Index = 3, Kind = TranscriptKind.ToolUse, Tool = "Bash", Text = "rm -rf build", ToolUseId = "t2" },
                    new() { Index = 4, Kind = TranscriptKind.Error, Text = "Permission for this action was denied", ToolUseId = "t2", Denied = "auto mode: [Destructive]" },
                    new() { Index = 5, Kind = TranscriptKind.User, Text = "## Found it", From = "Explore", FromAgent = "a1" },
                ],
            }
            : new TranscriptPage { Total = 6, Entries = [] });
        sessions.Tree(screen);
        sessions.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        for (var i = 0; i < 100 && sessions.Transcript.Entries.Count < 6; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        string Described() => CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 160, 60), CellMeasureContext.PixelAuthored));
        List<ClickableRegion> Regions()
        {
            sessions.Render(screen, new RectF32(0, 0, 1280, 800));
            var regions = new List<ClickableRegion>();
            sessions.CollectPaintedRegions(regions);
            return regions;
        }

        var described = Described();
        // A call is one folded line: what it gave back waits behind its click, and a refused one says why at once.
        described.ShouldContain("dotnet test");
        described.ShouldNotContain("three");
        described.ShouldContain("Denied · auto mode: [Destructive]");
        described.ShouldContain("Explore");
        described.ShouldContain("reported");

        // Unfolded, the result sits under its call, not after the words that came between them.
        Regions().Single(r => r.Result is HitResult.ButtonHit { Action: "transcript:call:0" }).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        described = Described();
        described.IndexOf("└ one", StringComparison.Ordinal).ShouldBeLessThan(described.IndexOf("Meanwhile,", StringComparison.Ordinal));
        described.ShouldContain("five");

        Regions().Single(r => r.Result is HitResult.ButtonHit { Action: "transcript:copy:3" }).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        copied.ShouldBe(["rm -rf build"]);
        sessions.Transcript.Close();
    }

    [Fact]
    public async Task OpenedAtAMomentTheTranscriptStartsThereUntilJumpToEndAndSaysWhatIsQueued()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var sessions = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var line = screen.Lines.First(l => l.Row.State is not (SessionState.Ended or SessionState.Failed));
        var at = new DateTimeOffset(2026, 10, 21, 8, 0, 0, TimeSpan.Zero);
        sessions.Transcript.Load = (_, _, after, _) => Task.FromResult(new TranscriptPage
        {
            Total = 2,
            Entries = after < 0
                ? [
                    new() { Index = 0, At = at.AddMinutes(-5), Kind = TranscriptKind.Assistant, Text = "Earlier words." },
                    new() { Index = 1, At = at.AddSeconds(3), Kind = TranscriptKind.Assistant, Text = "Stuck on the build." },
                ]
                : [],
            Queued = ["then push it"],
        });
        sessions.Tree(screen);

        sessions.Transcript.Open(line, at);
        for (var i = 0; i < 100 && sessions.Transcript.Entries.Count < 2; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
        string Described() => CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 160, 60), CellMeasureContext.PixelAuthored));

        var described = Described();
        described.ShouldContain("● live");
        described.ShouldContain("Stuck");
        described.ShouldNotContain("Earlier");
        described.ShouldContain("not read yet");
        described.ShouldContain("then push it");

        sessions.Render(screen, new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        sessions.CollectPaintedRegions(regions);
        regions.Single(r => r.Result is HitResult.ButtonHit { Action: "transcript:end" }).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        described = Described();
        described.ShouldContain("Earlier");
        described.ShouldNotContain("Jump to end");
        sessions.Transcript.Close();
    }

    [Fact]
    public async Task WhatTheAssistantWroteReadsAsMarkdownAndOnlyAWebLinkOpens()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var sessions = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var opened = new List<string>();
        sessions.OnOpen = link => SystemOpen.Link(link, web => { opened.Add(web); return true; });
        sessions.Transcript.Load = (_, _, after, _) => Task.FromResult(new TranscriptPage
        {
            Total = 1,
            Entries = after < 0
                ? [new() { Index = 0, Kind = TranscriptKind.Assistant, Text = "## Found it\n\nThe **clock** was `UtcNow`: a long paragraph that wraps at the width of the pane rather than running off its edge, as a line of plain text did, cut wherever the window happened to end and losing the rest of what the assistant said.\n\n| file | change |\n|---|---|\n| Clock.cs | takes the injected time |\n\n```\nvar now = time.GetUtcNow();\n```\n\n- see [the PR](https://github.com/x/y/pull/1)\n- or [this](file:///C:/Windows/notepad.exe)" }]
                : [],
        });
        sessions.Tree(screen);
        sessions.HandleInput(new InputEvent.KeyDown(InputKey.Enter)).ShouldBeTrue();
        for (var i = 0; i < 100 && sessions.Transcript.Entries.Count < 1; i++)
        {
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        var described = CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 160, 60), CellMeasureContext.PixelAuthored));
        described.ShouldContain("Found");
        described.ShouldContain("clock");
        described.ShouldContain("UtcNow");
        described.ShouldContain("•");
        described.ShouldNotContain("**");
        described.ShouldNotContain("##");

        sessions.Render(screen, new RectF32(0, 0, 1280, 800));
        var regions = new List<ClickableRegion>();
        sessions.CollectPaintedRegions(regions);
        foreach (var link in regions.Where(r => r.Result is HitResult.LinkHit).ToList())
        {
            link.OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        }
        opened.Distinct().ShouldBe(["https://github.com/x/y/pull/1"]);
        sessions.Transcript.Close();
    }

    [Fact]
    public async Task ASessionsSubagentsListUnderItsRowAndEachOpensItsOwnTranscript()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var sessions = new SessionsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath };
        var sample = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var parent = sample.Lines[0];
        SubagentRow[] subagents =
        [
            new() { Id = "a1", Type = "Explore", Description = "Find the clock", ToolUseId = "toolu_1", Working = false },
            new() { Id = "b2", Type = "general-purpose", Description = "Review the fix", ToolUseId = "toolu_2", Working = true },
        ];
        var screen = sample with { Lines = [parent with { Row = parent.Row with { Subagents = subagents } }, .. sample.Lines.Skip(1)] };
        var asked = new List<string?>();
        sessions.Transcript.Load = (_, agent, after, _) =>
        {
            lock (asked)
            {
                asked.Add(agent);
            }
            return Task.FromResult(new TranscriptPage
            {
                Total = 1,
                Entries = after >= 0 ? [] : agent is null
                    ? [new() { Index = 0, Kind = TranscriptKind.ToolUse, Tool = "Agent", Text = "Find the clock", ToolUseId = "toolu_1" }]
                    : [new() { Index = 0, Kind = TranscriptKind.User, Text = $"asked {agent}" }],
            });
        };
        string Described() => CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 160, 60), CellMeasureContext.PixelAuthored));
        List<ClickableRegion> Regions()
        {
            sessions.Render(screen, new RectF32(0, 0, 1280, 800));
            var regions = new List<ClickableRegion>();
            sessions.CollectPaintedRegions(regions);
            return regions;
        }
        void Click(string action) => Regions().Single(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        async Task Loaded(string? agent)
        {
            for (var i = 0; i < 100 && (sessions.Transcript.Agent != agent || sessions.Transcript.Entries.Count < 1); i++)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        Described().ShouldContain("Icon(CaretRight)");
        Described().ShouldContain("2 subagents, 1 working");
        Described().ShouldNotContain("Find the clock");

        // The toggle lists them under the row; Left puts them away again, Right brings them back.
        Click($"session:{parent.Row.Id}:subagents");
        var described = Described();
        described.ShouldContain("Icon(CaretDown)");
        described.ShouldContain("2 subagents");
        described.ShouldContain("↳ Explore");
        described.ShouldContain("Find the clock");
        described.ShouldContain("Review the fix");
        sessions.HandleInput(new InputEvent.KeyDown(InputKey.Left)).ShouldBeTrue();
        Described().ShouldNotContain("Find the clock");
        sessions.HandleInput(new InputEvent.KeyDown(InputKey.Right)).ShouldBeTrue();

        // A subagent's row opens its transcript; the chips go between it and the session's own.
        Click($"session:{parent.Row.Id}:agent:a1");
        await Loaded("a1");
        // The prompt wraps, a leaf a word.
        Described().ShouldContain("\"asked ");
        Described().ShouldContain("\"a1");
        Described().ShouldContain("main");
        Click("transcript:agent:main");
        await Loaded(null);
        // The call that started a subagent leads to it.
        Described().ShouldContain("open Explore: Find the clock transcript");
        Click("transcript:spawn:0");
        await Loaded("a1");
        lock (asked)
        {
            asked.Distinct().ShouldBe(["a1", null]);
        }
        sessions.Transcript.Close();
    }

    [Fact]
    public void ACardAboutALegNamesItsWorkersSession()
    {
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");
        var worker = screen.Lines[0];
        var flights = Screen() with
        {
            Lines = [.. Screen().Lines.Select(f => f with { LegRows = [.. f.LegRows.Select(l => l.Name == "parser" ? l with { Worker = worker.Name } : l)] })],
        };
        CardRow Card(string subject) => new() { Id = "c1", Bin = CardBin.Ring, Kind = "worker-idle", Subject = subject, Title = "t", At = Live.At, State = CardState.Open };

        PilotChrome<RgbaImage>.WorkerOf(Card("flight/TIA1611/parser"), flights, screen).ShouldBe(worker);
        PilotChrome<RgbaImage>.WorkerOf(Card("flight/TIA1611"), flights, screen).ShouldBeNull();
        PilotChrome<RgbaImage>.WorkerOf(Card("flight/TIA1611/renderer"), flights, screen).ShouldBeNull();
    }

    [Fact]
    public void ANarrowSessionsPageDropsItsOptionalColumnsForTheSessionColumn()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var sessions = new SessionsView<RgbaImage>(vessel);
        var screen = SessionsCapture.ScreenFor(SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath), "sample");

        var narrow = CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 100, 40), CellMeasureContext.PixelAuthored));
        narrow.ShouldContain("Session");
        narrow.ShouldNotContain("Model");
        narrow.ShouldContain("Context");
        narrow.ShouldContain("State");
        narrow.ShouldNotContain("Last response");
        narrow.ShouldNotContain("Spend");
        // What the Session column is for: the role and the name, whole.
        narrow.ShouldContain("worker · ORB204 / parser");
        narrow.ShouldContain("xy1-orb204-parser");

        var wide = CellLayout.Describe(Layout.Engine.Arrange(sessions.Tree(screen), new Rect<int>(0, 0, 200, 40), CellMeasureContext.PixelAuthored));
        wide.ShouldContain("Model");
        wide.ShouldContain("Last response");
        wide.ShouldContain("Spend");
        wide.ShouldContain("Session");
    }

    [Fact]
    public void TheIdeasPageLandsInCellsWithANotedIdeaAndItsRowSelects()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        var idea = new IdeaRow
        {
            Id = IdeaIds.Id(381), Repo = "pilot", Title = "A page rail for the terminal", Body = "Tabs for every page.", State = IdeaState.Noted,
            UpdatedAt = Live.At, Age = "3h", Origin = "ada", Url = "https://github.com/SharpAstro/pilot/issues/381", Images = IdeaImages.In("Tabs for every page."),
        };
        var screen = new IdeasScreen([idea], [], ["pilot"], "test", Live.At);
        var chatted = new List<string>();
        chrome.Ideas.OnChatAbout = chatted.Add;

        var arranged = Layout.Engine.Arrange(chrome.Ideas.Tree(screen), new Rect<int>(0, 0, 120, 40), CellMeasureContext.PixelAuthored);
        // The title wraps word by word in cells, so each word is a leaf of its own.
        var described = CellLayout.Describe(arranged);
        described.ShouldContain("I381");
        described.ShouldContain("rail");
        described.ShouldContain("terminal");

        // The noted idea's own buttons are in the cells; one runs as a click on its pixels would.
        described.ShouldContain("Chat about this");
        var button = arranged.First(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Chat about this" } });
        CellLayout.HitTest(arranged, button.Bounds.X + 1, button.Bounds.Y);
        chatted.ShouldHaveSingleItem().ShouldContain("A page rail for the terminal");
    }

    [Fact]
    public void TheSpendPageLandsInCellsFromAReportAndItsWindowButtonAsksForTheWeek()
    {
        using var vessel = new RgbaImageRenderer(1, 1);
        var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel));
        var data = SessionsCapture.LoadSnapshot(SessionsCapture.SamplePath).Spend ?? throw new InvalidDataException("the sample snapshot holds no spend");
        var screen = SpendScreen.From(data, "today", "test", Live.At);
        var asked = new List<string>();
        chrome.Spend.OnWindow = asked.Add;

        var arranged = Layout.Engine.Arrange(chrome.Spend.Tree(screen), new Rect<int>(0, 0, 120, 40), CellMeasureContext.PixelAuthored);
        var described = CellLayout.Describe(arranged);
        described.ShouldContain("today");
        described.ShouldContain("week");

        var week = arranged.First(a => a.Node.Hit is HitResult.ButtonHit { Action: "spend:window:week" });
        CellLayout.HitTest(arranged, week.Bounds.X + 1, week.Bounds.Y);
        asked.ShouldBe(["week"]);
    }
}
