using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// PIL987: the side a check ran on and why, where the person looks. The words come from the node, written once (<see cref="CheckSides"/>); the job queue's line and
/// panel, the flight's page and <c>pilot jobs</c> only find them. A running CI check, a red one and one run here say their side, the CI run is a link that leaves
/// the app, and under a fixed max-jobs (no words written) nothing is new. Captures at a narrow and a wide size, light and night, with
/// PILOT_CHECKSIDE_CAPTURES set; no text over text.
/// </summary>
public sealed class CheckSideViewTests
{
    private const string RunUrl = "https://github.com/SharpAstro/pilot/actions/runs/27413906551";

    private const string CiWords = "on CI: CI has 9 of 16 free (its slowest pass took 14 min, and it would wait here: the machine's free memory is under 6 GB while three other flights' builds run)";
    private const string FellBackWords = "here: the check was sent to CI and ran here instead: the CI run was cancelled: " + RunUrl;
    private const string LocalWords = "here: CI full (16 of 16 in use), run here (its slowest pass took 11 min)";

    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private static JobRow Check(string id, JobState state, string leg, string? side = null, bool onCi = false, string? error = null) => new()
    {
        Id = id,
        Command = "cd src && dotnet build Pilot.slnx -c Release && dotnet test Pilot.Node.Tests -c Release --no-build --filter FullyQualifiedName~CiShareTests",
        Cwd = "/w/pil987",
        Kind = JobKind.Check,
        Flight = "PIL987",
        Leg = leg,
        State = state,
        Step = onCi ? state == JobState.Running ? "on CI: in progress, 2 of 5 jobs done" : null : "Passed Pilot.Node.Tests.CiShareTests",
        Error = error,
        ExitCode = state == JobState.Failed ? 1 : null,
        LogPath = onCi ? "" : $"/data/jobs/{id}.log",
        Timeout = TimeSpan.FromMinutes(60),
        StartedAt = Now.AddMinutes(-12),
        EndedAt = state == JobState.Running ? null : Now.AddMinutes(-1),
        Told = true,
        Side = side,
        Ci = onCi ? new JobCi { Repo = "SharpAstro/pilot", Head = "d9cea294", RunId = 27413906551, Url = RunUrl, RunState = state == JobState.Running ? "in progress" : "completed", JobsDone = 2, JobsTotal = 5 } : null,
    };

    private static LegRow Leg(string name, int order, string? side = null, string? url = null, LegState state = LegState.Done) => new()
    {
        Flight = "PIL987", Name = name, Order = order, Goal = "Pushes keep to the CI share", DoneWhen = "CiShareTests and CheckSideViewTests pass",
        State = state, CheckSide = side, CheckUrl = url, Check = "cd src && dotnet build Pilot.slnx -c Release && dotnet test Pilot.Node.Tests -c Release --no-build",
    };

    private static readonly JobRow Running = Check("j101", JobState.Running, "share-and-words", CiWords, onCi: true);
    private static readonly JobRow Red = Check("j102", JobState.Failed, "ci-checks", "on CI: CI has 3 of 16 free (its slowest pass took 14 min)", onCi: true, error: "failed on CI: " + RunUrl);
    private static readonly JobRow Local = Check("j103", JobState.Running, "loop-guard");

    private static LegRow[] Legs(bool words) =>
    [
        Leg("loop-guard", 1, words ? LocalWords : null),
        Leg("ci-checks", 2, words ? "on CI: CI has 3 of 16 free (its slowest pass took 14 min)" : null, words ? RunUrl : null),
        Leg("share-and-words", 3, words ? CiWords : null, words ? RunUrl : null, LegState.Flying),
    ];

    private static (PilotChrome<RgbaImage> Chrome, JobsView<RgbaImage> Jobs) Chrome(RgbaImageRenderer renderer, bool night = false)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        chrome.Night.On = night;
        return (chrome, chrome.Jobs);
    }

    private static string[] TextsOf(JobsView<RgbaImage> jobs, JobsScreen screen, RgbaImageRenderer renderer, float width = 1280)
    {
        var arranged = Layout.Engine.Arrange(jobs.Tree(screen), new Rect<float>(0, 0, width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        return [.. arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value)];
    }

    [Fact]
    public void ARunningACiCheckAFinishedOneAndOneRunHereEachSayTheirSideInTheQueueAndItsDumpLine()
    {
        var legs = Legs(words: true);
        var lines = JobLine.Build([Running, Red, Local], Now, legs).ToDictionary(l => l.Id);

        lines["j101"].Side.ShouldBe(CiWords);
        lines["j102"].Side.ShouldBe("on CI: CI has 3 of 16 free (its slowest pass took 14 min)");
        // A check run here has no words on its row: its leg's, written by the same function, are read.
        lines["j103"].Side.ShouldBe(LocalWords);
        lines["j101"].ToDumpLine().ShouldContain($" | {CiWords}");
        lines["j103"].ToDumpLine().ShouldContain($" | {LocalWords}");
    }

    [Fact]
    public void UnderAFixedMaxJobsNothingIsNew()
    {
        // The node writes no words under a fixed max-jobs: no row and no leg carries any, so no view says a side.
        var plain = Check("j104", JobState.Running, "loop-guard");
        var line = JobLine.Build([plain], Now, Legs(words: false)).Single();
        line.Side.ShouldBeNull();
        line.ToDumpLine().ShouldNotContain("here:");
        line.ToDumpLine().ShouldNotContain("on CI");
        JobLine.Build([plain], Now).Single().ToDumpLine().ShouldBe(JobLine.From(plain, Now).ToDumpLine());

        var legs = Legs(words: false);
        FlightDetail.From(FlightLine.Build([Flight()], [], Now, legs).Single(), Now).ToDump().ShouldNotContain("check side");
        using var renderer = new RgbaImageRenderer(1280, 800);
        var (_, jobs) = Chrome(renderer);
        TextsOf(jobs, new JobsScreen([line], "live", Now), renderer).ShouldNotContain(t => t == "side");
    }

    [Fact]
    public void ThePanelSaysTheSideWholeAndTheCiRunIsALinkThatLeavesTheApp()
    {
        using var renderer = new RgbaImageRenderer(1280, 800);
        var (_, jobs) = Chrome(renderer);
        jobs.CanCommand = true;
        var opened = new List<string>();
        jobs.OnOpen = opened.Add;
        var screen = new JobsScreen(JobLine.Build([Running], Now, Legs(words: true)), "live", Now);

        var texts = TextsOf(jobs, screen, renderer);
        texts.ShouldContain("side");
        texts.ShouldContain(CiWords);
        texts.ShouldContain($"CI run{Followable.Away}");

        var arranged = Layout.Engine.Arrange(jobs.Tree(screen), new Rect<float>(0, 0, 1280, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        // The words are the whole text (a hover shows all of it) where a narrow page cuts them.
        arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Where(l => l.Content is Layout.Content.Text t && t.Value == CiWords).ShouldNotBeEmpty();
        CheckSides.RunUrl(Running).ShouldBe(RunUrl);
        CheckSides.RunUrl(Local).ShouldBeNull();
    }

    [Fact]
    public void TheFlightsPageSaysEachLegsCheckSideAndLinksTheRun()
    {
        var dump = FlightDetail.From(FlightLine.Build([Flight()], [], Now, Legs(words: true)).Single(), Now).ToDump();
        dump.ShouldContain($"check side: {LocalWords}");
        dump.ShouldContain($"check side: {CiWords} | {RunUrl}");
        // A check that fell back to here says why and where the CI run was.
        CheckSides.Words(Leg("x", 1, FellBackWords)).ShouldBe(FellBackWords);
    }

    [Fact]
    public void ARunningRecheckSaysItsSideBeforeTheLegIsDone()
    {
        var leg = Leg("share-and-words", 3, null, state: LegState.Flying) with { Recheck = new LegRecheck { Check = "c", Since = Now, Side = CiWords } };
        CheckSides.Words(leg).ShouldBe(CiWords);
        CheckSides.Words(leg with { Recheck = null, CheckSide = LocalWords }).ShouldBe(LocalWords);
        CheckSides.Words(leg with { Recheck = null }).ShouldBeNull();
    }

    private static FlightRow Flight() => new()
    {
        Code = "PIL987", Repo = "pilot", RepoPath = "/r/pilot", Issue = 987, Branch = "flight/pil987", Worktree = "/w/pil987", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = Live.At, Title = "Jobs, dynamic: offload checks to CI when it has room, under one fleet-wide CI job capacity",
    };

    /// <summary>With PILOT_CHECKSIDE_CAPTURES set: the jobs page and the flight's page at a narrow and a wide size, light and night, before (no words) and after.</summary>
    [Fact]
    public void ThePagesAreCapturedAtANarrowAndAWideSizeInLightAndNightWithLongWords()
    {
        if (Environment.GetEnvironmentVariable("PILOT_CHECKSIDE_CAPTURES") is not { Length: > 0 } folder)
        {
            return;
        }
        Directory.CreateDirectory(folder);
        foreach (var (size, width, height) in new[] { ("narrow", 760, 640), ("wide", 1600, 900) })
        {
            foreach (var night in new[] { false, true })
            {
                foreach (var after in new[] { false, true })
                {
                    var legs = Legs(after);
                    var palette = night ? "night" : "light";
                    var phase = after ? "after" : "before";
                    foreach (var (label, row) in new[] { ("ci-running", Running), ("ci-red", Red), ("run-here", Local) })
                    {
                        using var renderer = new RgbaImageRenderer((uint)width, (uint)height);
                        var (chrome, jobs) = Chrome(renderer, night);
                        jobs.CanCommand = true;
                        jobs.OnOpen = _ => { };
                        var shown = after ? row : row with { Side = null };
                        chrome.Show(PilotPage.Jobs);
                        chrome.Render(new SessionsScreen([], "test", Now), null, CardsScreen.Empty, new JobsScreen(JobLine.Build([shown], Now, legs), "test", Now), null, null, new RectF32(0, 0, width, height));
                        File.WriteAllBytes(Path.Combine(folder, $"checkside-jobs-{label}-{size}-{palette}-{phase}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, height));
                    }
                    using var page = new RgbaImageRenderer((uint)width, (uint)height);
                    var pageChrome = new PilotChrome<RgbaImage>(page, new SessionsView<RgbaImage>(page)) { FontPath = SessionsCapture.FontPath };
                    pageChrome.Play.ShowEverything();
                    pageChrome.Night.On = night;
                    pageChrome.Flights.CanCommand = true;
                    pageChrome.Flights.OnOpen = _ => { };
                    pageChrome.Show(PilotPage.Flights);
                    pageChrome.Flights.OpenDetail("PIL987");
                    var screen = new FlightsScreen(FlightLine.Build([Flight()], [], Now, legs), "test", Now);
                    pageChrome.Render(new SessionsScreen([], "test", Now), screen, CardsScreen.Empty, new JobsScreen([], "test", Now), null, null, new RectF32(0, 0, width, height));
                    File.WriteAllBytes(Path.Combine(folder, $"checkside-flight-page-{size}-{palette}-{phase}.png"), PngWriter.Encode(page.Surface.Pixels, width, height));
                }
            }
        }
    }
}
