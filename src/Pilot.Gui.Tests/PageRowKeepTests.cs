using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The Flights table, Jobs, Repos, Fleet and Home pages keep each row's node across frames (DIR.Lib KeptRows, as SessionRowKeepTests proves for Sessions), so
/// a frame costs what its changed rows cost (#193). Proved by each page's RowBuilds, never the clock, and by what the next frame shows. CPU-rendered from
/// sample pages, in memory.
/// </summary>
public sealed class PageRowKeepTests
{
    private sealed record Sample(string Name, PilotPage Page, Func<Sample, Screens> Original, Func<Sample, Screens> Changed, string OldText, string NewText, Func<PilotChrome<RgbaImage>, int> Builds, int ReadsAfresh = 0)
    {
        public override string ToString() => Name;
    }

    private sealed record Screens(FlightsScreen? Flights, JobsScreen? Jobs, FleetScreen? Fleet, ReposScreen? Repos, IReadOnlyList<MachineLine>? Machines);

    private static readonly DateTimeOffset At = Live.At;

    private static FlightLine Flight(int i, string title) => FlightLine.From(new FlightRow
    {
        Code = $"PIL{i}", Repo = "pilot", RepoPath = "/r/pilot", Issue = 100 + i, Title = title, Branch = $"flight/pil{i}", Worktree = "/w", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = At,
    }, [], At);

    private static Screens Flights(string? changedTitle) => new(
        new FlightsScreen(FlightLine.Order(Enumerable.Range(0, 12).Select(i => Flight(i, i == 5 && changedTitle is not null ? changedTitle : $"Sample flight number {i} with a title of some length")).ToList()), "live", At),
        null, null, null, null);

    private static Screens Jobs(string? changedCommand) => new(null,
        new JobsScreen(JobLine.Build(Enumerable.Range(0, 12).Select(i => new JobRow
        {
            Id = $"j{i}", Command = i == 5 && changedCommand is not null ? changedCommand : $"dotnet test Pilot.Gui.Tests --filter Class{i}", Cwd = "/r/pilot",
            State = i % 3 == 0 ? JobState.Running : JobState.Succeeded, LogPath = $"/l/{i}.log", Timeout = TimeSpan.FromHours(1), StartedAt = At.AddMinutes(i),
        }), At), "live", At), null, null, null);

    private static NodeSummary Summary(string machine) => new()
    {
        Connected = true, Status = "live", Stream = machine, LiveSessions = 3,
        Node = new NodeInfo { WireVersion = 1, Version = "2.0.9", MachineName = machine, MachinePrefix = machine[..3].ToUpperInvariant(), ProcessId = 1, StartedAt = At, DataFolder = "/d", SocketPath = "/s", Stream = machine },
    };

    private static Screens Fleet(string? changedMachine) => new(null, null,
        new FleetScreen([.. Enumerable.Range(0, 6).Select(i => FleetLine.From($"10.0.0.{i}:47731", here: i == 0, canCommand: true, null, Summary(i == 3 && changedMachine is not null ? changedMachine : $"MACHINE-{i}")))], At), null, null);

    // Read once: a status's arrays compare by reference, so a fresh read of the same file is a changed line (as a new snapshot's are).
    private static readonly Lazy<RepoStatus[]> ReposRead = new(() => SessionsCapture.LoadRepos(SessionsCapture.ReposSamplePath));

    private static Screens Repos(string? changedBranch)
    {
        var statuses = ReposRead.Value;
        RepoStatus[] changed = [.. statuses.Select((s, i) => i == 0 && changedBranch is not null ? s with { Branch = changedBranch } : s)];
        return new(null, null, null, new ReposScreen(RepoLine.Build(changed, [], [], [], [], At), "live", At), null);
    }

    private static Screens Home(string? changedProcess) => new(Flights(null).Flights, Jobs(null).Jobs, null, null,
        [new MachineLine(null, new MachineRow
        {
            SampledAt = At, CpuPercent = 34, Cores = 16, MemoryUsed = 21L << 30, MemoryTotal = 32L << 30,
            Processes = [.. Enumerable.Range(0, 5).Select(i => new MachineProcess { Pid = 4000 + i, Name = i == 2 && changedProcess is not null ? changedProcess : $"claude{i}", CpuPercent = 10 - i, MemoryBytes = 1_000_000_000 })],
        })]);

    private static readonly Sample[] Samples =
    [
        new("flights table", PilotPage.Flights, _ => Flights(null), _ => Flights("A retitled flight that reads differently"), "Sample flight number 5", "A retitled flight that reads differently", c => c.Flights.RowBuilds),
        new("jobs", PilotPage.Jobs, _ => Jobs(null), _ => Jobs("dotnet build Pilot.slnx -c Release"), "Class5", "dotnet build Pilot.slnx -c Release", c => c.Jobs.RowBuilds),
        new("fleet", PilotPage.Fleet, _ => Fleet(null), _ => Fleet("RENAMED-NODE"), "MACHINE-3", "RENAMED-NODE", c => c.Fleet.RowBuilds),
        new("repos", PilotPage.Repos, _ => Repos(null), _ => Repos("a-branch-that-reads-differently"), "", "a-branch-that-reads-differently", c => c.Repos.RowBuilds, ReadsAfresh: 2),
        new("home", PilotPage.Home, _ => Home(null), _ => Home("a-renamed-process"), "claude2", "a-renamed-process", c => c.Home.RowBuilds),
    ];

    // ReadsAfresh: a line that holds a list or array member (a flight's legs, a repo's PRs and worktrees) compares it by reference, so a line made afresh from
    // the same data is rebuilt, as SessionsView's known cost says (a new snapshot decodes fresh arrays). The rows that hold none compare equal and are kept.
    public static TheoryData<int> Which => new(Enumerable.Range(0, Samples.Length));

    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer = new(1400, 900);
        private readonly Sample _sample;

        public Window(Sample sample)
        {
            _sample = sample;
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = 1f };
            Chrome.Play.ShowEverything();
            Chrome.Flights.Mode = FlightsViewMode.List;
            Chrome.Show(sample.Page);
        }

        public PilotChrome<RgbaImage> Chrome { get; }

        /// <summary>Renders a frame of <paramref name="screens"/> at <paramref name="width"/> and says how many rows it built.</summary>
        public int Frame(Screens screens, float width = 1400f)
        {
            var before = _sample.Builds(Chrome);
            var sessions = new SessionsScreen([], "live", At);
            Chrome.Render(sessions, screens.Flights, null, screens.Jobs, screens.Fleet, screens.Repos, null, new RectF32(0, 0, width, 900f), screens.Machines);
            return _sample.Builds(Chrome) - before;
        }

        /// <summary>Every text the page's tree holds for <paramref name="screens"/>.</summary>
        public List<string> Texts(Screens screens)
        {
            var sessions = new SessionsScreen([], "live", At);
            Layout.Node tree = _sample.Page switch
            {
                PilotPage.Flights => Chrome.Flights.Build(screens.Flights.ShouldNotBeNull()),
                PilotPage.Jobs => Chrome.Jobs.Tree(screens.Jobs.ShouldNotBeNull()),
                PilotPage.Fleet => Chrome.Fleet.Tree(screens.Fleet.ShouldNotBeNull()),
                PilotPage.Repos => Chrome.Repos.Tree(screens.Repos.ShouldNotBeNull()),
                _ => Chrome.Home.Tree(new HomeScreen(screens.Flights.ShouldNotBeNull(), sessions, screens.Jobs.ShouldNotBeNull(), CardsScreen.Empty, screens.Machines)),
            };
            var ctx = new PixelMeasureContext<RgbaImage>(_renderer, SessionsCapture.FontPath, 1f);
            var arranged = Layout.Engine.Arrange(tree, new Rect<float>(0, 0, 1400, 900), ctx);
            return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
        }

        public void Dispose() => _renderer.Dispose();
    }

    [Theory]
    [MemberData(nameof(Which))]
    public void ASecondFrameOfTheSamePagesAndWindowBuildsNoRow(int which)
    {
        var sample = Samples[which];
        using var window = new Window(sample);
        window.Frame(sample.Original(sample)).ShouldBeGreaterThan(0, "the first frame builds the rows");
        window.Frame(sample.Original(sample)).ShouldBeLessThanOrEqualTo(sample.ReadsAfresh, "the same rows read afresh are the same rows, but for the lines holding a list");
        var same = sample.Original(sample);
        window.Frame(same);
        window.Frame(same).ShouldBe(0, "the very same pages again: a repeat frame builds none");
    }

    [Theory]
    [MemberData(nameof(Which))]
    public void AChangedLineRebuildsItsRowAloneAndShowsItsNewText(int which)
    {
        var sample = Samples[which];
        using var window = new Window(sample);
        var original = sample.Original(sample);
        window.Frame(original);
        window.Frame(original).ShouldBe(0, "a repeat frame builds none");
        var changed = sample.Changed(sample);
        var built = window.Frame(changed);
        built.ShouldBeGreaterThan(0, "the changed line's row is built");
        built.ShouldBeLessThanOrEqualTo(1 + sample.ReadsAfresh, "and it alone (bar the lines that hold a list, read afresh)");
        var texts = window.Texts(changed);
        texts.ShouldContain(t => t.Contains(sample.NewText, StringComparison.Ordinal), "the row shows its new text");
        if (sample.OldText.Length > 0)
        {
            texts.ShouldNotContain(t => t.Contains(sample.OldText, StringComparison.Ordinal), "no stale row stays");
        }
    }

    [Theory]
    [MemberData(nameof(Which))]
    public void ANewWindowSizeOrPaletteRebuildsTheRows(int which)
    {
        var sample = Samples[which];
        using var window = new Window(sample);
        var screens = sample.Original(sample);
        var first = window.Frame(screens);
        window.Frame(screens).ShouldBe(0);
        if (sample.Page is not (PilotPage.Home or PilotPage.Repos))
        {
            // Home's process columns and Repos' are the same at both widths, so only the palette moves them.
            window.Frame(screens, 640f).ShouldBeGreaterThan(0, "a narrower window fits other columns, so the rows are built for them");
        }
        window.Frame(screens, 640f).ShouldBe(0);
        window.Chrome.Night.On = true;
        window.Frame(screens, 640f).ShouldBe(first, "another palette builds every row again");
        window.Chrome.Night.On = false;
    }

    // What a row reads from the view besides its line is part of its key: a handler the host gives between two frames changes the row, so the kept row
    // is not reused with the old one (the Repos link menu needs CopyText, a PR's route OnPullRequest, OnFlightCode and OnOpen, a worktree's link OnOpenPath).
    public static TheoryData<int> Handled => new(3, 2, 4);

    [Theory]
    [MemberData(nameof(Handled))]
    public void AHandlerGivenBetweenTwoFramesRebuildsTheRowsThatReadIt(int which)
    {
        var sample = Samples[which];
        using var window = new Window(sample);
        var screens = sample.Original(sample);
        window.Frame(screens);
        window.Frame(screens).ShouldBe(0, "a repeat frame builds none");
        switch (sample.Page)
        {
            case PilotPage.Repos:
                window.Chrome.Repos.CopyText = _ => { };
                break;
            case PilotPage.Fleet:
                window.Chrome.Fleet.OnForget = _ => Task.FromResult<string?>(null);
                break;
            default:
                window.Chrome.Home.OnJob = _ => { };
                break;
        }
        window.Frame(screens).ShouldBeGreaterThan(0, "the rows built before the handler was there are built again");
        window.Frame(screens).ShouldBe(0, "and kept once built");
        if (sample.Page == PilotPage.Repos)
        {
            window.Chrome.Repos.OnPullRequest = (_, _) => { };
            window.Chrome.Repos.OnFlightCode = _ => { };
            window.Chrome.Repos.OnOpen = _ => { };
            window.Frame(screens).ShouldBeGreaterThan(0, "a route handler moves the PR rows' links");
            window.Frame(screens).ShouldBe(0);
            window.Chrome.Repos.OnOpenPath = _ => { };
            window.Frame(screens).ShouldBeGreaterThan(0, "a worktree's folder is a link once it can be opened");
            window.Frame(screens).ShouldBe(0);
        }
    }

    [Fact]
    public async Task TheDesignsScreenIsTheSameReferenceWhileWhatItIsMadeFromStands()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = new DesignReads(null, "gui", () => read.TrySetResult())
        {
            Send = (command, _) => Task.FromResult(ResponseEnvelope<CommandResult>.Ok(new CommandResult
            {
                Seq = 1, Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true,
                Designs = new DesignList { Rows = [new DesignRow { Id = "DSN-1", Title = "One", Current = 1, Versions = 1 }] },
            })),
        };
        reads.Screen("live", At, null).ShouldBeNull("nothing was read yet");
        reads.AskList(force: true);
        await read.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        var first = reads.Screen("live", At, null);
        first.ShouldNotBeNull();
        reads.Screen("live", At, null).ShouldBeSameAs(first, "the chrome's event watch compares it by reference, so an unchanged frame walks nothing");
        reads.Screen("live", At.AddSeconds(1), null).ShouldNotBeSameAs(first, "a new time is a new screen");
    }

    [Fact]
    public void TheVisibleCardsAreKeptByTheScreenAndTheDismissalsWhileTheyStand()
    {
        var cards = CardsScreen.From(Enumerable.Range(0, 3).Select(i => new CardRow
        {
            Id = $"y{i}", Bin = CardBin.ForYou, Kind = "pr-ready", Subject = "flight/ORB201", Title = "t", Detail = "d", At = DateTimeOffset.UnixEpoch, State = CardState.Open,
        }));
        using var window = new Window(Samples[0]);
        var chrome = window.Chrome;
        var screens = Flights(null);
        void Frame() => chrome.Render(new SessionsScreen([], "live", At), screens.Flights, cards, null, null, null, null, new RectF32(0, 0, 1400f, 900f), null);
        chrome.Cards.NoteDismissed(cards.Open.First(c => c.Id == "y0"));
        Frame();
        var first = chrome.Flights.Cards;
        first.ShouldNotBeNull();
        first.Open.Count.ShouldBe(2, "the dismissed card is off the flight page's cards");
        Frame();
        chrome.Flights.Cards.ShouldBeSameAs(first, "an unchanged frame makes no new screen");
        chrome.Cards.NoteDismissed(cards.Open.First(c => c.Id == "y1"));
        Frame();
        chrome.Flights.Cards.ShouldNotBeNull().Open.Count.ShouldBe(1, "a new dismissal is seen at once");
    }
}
