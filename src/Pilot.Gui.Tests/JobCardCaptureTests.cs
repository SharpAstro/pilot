using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The cards about a job (pilot#2229), worded as the node words them: a job that holds the machine, a stray process that names a job
/// and a busy one whose summary does, and the details of a job whose review read one short script file. Drawn narrow and wide, in
/// Standard and Night, with nothing over text; the captures (for the PR) are written beside PILOT_TEST_CAPTURE when it is set.
/// </summary>
public sealed class JobCardCaptureTests
{
    private static DateTimeOffset Now() => Live.At.AddMinutes(1);

    private static readonly CardRow[] Cards =
    [
        new()
        {
            Id = "c4101", Bin = CardBin.Ring, Kind = "job-long", Subject = "job/j41", State = CardState.Open, At = Live.At,
            Title = "job j41 of de1-pil2229-job-title-link has run 31m; 2 jobs wait, longest 22m",
            Summary = "`dotnet test Pilot.Node.Tests -c Release --no-build` is run by de1-pil2229-job-title-link; 2 waiting past the window are held by it: j42 (de1-pil1810-parser, waited 22m), j43 (the node, waited 12m).",
            Choices = [new CardChoice { Label = "Cancel job j41", Verb = Verbs.CancelJob, Target = "job/j41" }],
        },
        new()
        {
            Id = "c4102", Bin = CardBin.ForYou, Kind = "stray-process", Subject = "process/18244/638712000000000000", State = CardState.Open, At = Live.At,
            Title = "Stray dotnet 18244 of job j37 is still running",
            Summary = "Press the button if this process should not be running: its owner, job j37, has ended.",
            Detail = "Its owner, job j37, has ended and the process runs on. Command line: dotnet exec vstest.console.dll.",
            Choices = [new CardChoice { Label = "End process 18244", Verb = Verbs.EndStray, Target = "process/18244/638712000000000000" }],
        },
        new()
        {
            Id = "c4103", Bin = CardBin.Ring, Kind = "busy-process", Subject = "process/9120/638712000000000001", State = CardState.Open, At = Live.At,
            Title = "dotnet 9120 has computed without a break for 45m",
            Summary = "Process 9120 (dotnet), of job j39: its job's own work has not used the machine for 45 minutes and it computes on.",
            Choices = [new CardChoice { Label = "End process 9120", Verb = Verbs.EndStray, Target = "process/9120/638712000000000001" }],
        },
    ];

    private static readonly ScriptReviewRow Reviewed = new()
    {
        Verdict = "run", Source = "parser", Reason = "no destructive command",
        Files = [new ScriptReviewFile { Path = "C:\\Users\\sample\\repos\\orbit\\tools\\check.ps1", Sha256 = "AB12" }],
    };

    private static JobsScreen Jobs() => new(JobLine.Build(
    [
        new JobRow
        {
            Id = "j41", Command = "pwsh tools/check.ps1", Cwd = "/r/orbit", Owner = "c3d4e5f6", OwnerName = "de1-pil2229-job-title-link",
            Flight = "PIL2229", Leg = "job-title-link", State = JobState.Running, LogPath = "/data/jobs/j41.log", Timeout = TimeSpan.FromHours(1),
            StartedAt = Live.At.AddMinutes(-31), Review = Reviewed,
        },
    ], Now()), "live from the node", Now());

    private static SessionsScreen Empty() => new([], "live from the node", Now());

    public static TheoryData<int, bool> Sizes() => new() { { 420, false }, { 900, false }, { 420, true }, { 900, true } };

    [Theory]
    [MemberData(nameof(Sizes))]
    public void TheJobCardsAndAReviewedJobsDetailsDrawNothingOverText(int width, bool night)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var cards = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Clock = Now, OnJob = (_, _) => { } };
        // The panel paints with whatever palette the window's Night switch picked for the frame, as the chrome picks it.
        Palette.Use(new NightSwitch { On = night }, renderer);
        var measure = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);
        var panel = Layout.Engine.Arrange(cards.Tree(CardsScreen.From([.. Cards])), new Rect<float>(0, 0, width, 3000), measure);
        TextOverlap.Faults(panel).Select(f => f.Line).ShouldBeEmpty();

        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Night.On = night;
        chrome.Play.ShowEverything();
        var screen = Jobs();
        chrome.Jobs.Select(screen, screen.Lines[0]);
        var page = Layout.Engine.Arrange(chrome.Jobs.Tree(screen, width), new Rect<float>(0, 0, width, 900), measure);
        TextOverlap.Faults(page).Select(f => f.Line).ShouldBeEmpty();

        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var folder = Path.GetDirectoryName(capture) ?? ".";
        var mode = night ? "night" : "standard";
        const int height = 900;
        using var cardShot = new RgbaImageRenderer((uint)width, height);
        Palette.Use(new NightSwitch { On = night }, cardShot);
        new CardsView<RgbaImage>(cardShot) { FontPath = SessionsCapture.FontPath, Clock = Now, OnJob = (_, _) => { } }
            .Render(CardsScreen.From([.. Cards]), new RectF32(0, 0, width, height));
        File.WriteAllBytes(Path.Combine(folder, $"job-cards-{mode}-{width}.png"), PngWriter.Encode(cardShot.Surface.Pixels, width, height));

        using var jobShot = new RgbaImageRenderer((uint)width, height);
        var shown = new PilotChrome<RgbaImage>(jobShot, new SessionsView<RgbaImage>(jobShot)) { FontPath = SessionsCapture.FontPath };
        shown.Night.On = night;
        shown.Play.ShowEverything();
        shown.Jobs.Select(screen, screen.Lines[0]);
        shown.Jobs.Render(screen, new RectF32(0, 0, width, height));
        File.WriteAllBytes(Path.Combine(folder, $"job-details-{mode}-{width}.png"), PngWriter.Encode(jobShot.Surface.Pixels, width, height));

        // The Notifications page's closed row of the first card: the card open for one frame, closed the next.
        using var closedShot = new RgbaImageRenderer((uint)width, height);
        var page2 = new PilotChrome<RgbaImage>(closedShot, new SessionsView<RgbaImage>(closedShot)) { FontPath = SessionsCapture.FontPath, Clock = Now };
        page2.Night.On = night;
        page2.LinkCardTranscripts(() => Empty(), () => new FlightsScreen([], "live", Now()), jobs: () => screen);
        page2.Show(PilotPage.Notifications);
        var area = new RectF32(0, 0, width, height);
        page2.Render(Empty(), null, CardsScreen.From([Cards[0]]), screen, area);
        page2.Render(Empty(), null, CardsScreen.From([Cards[0] with { State = CardState.Closed }]), screen, area);
        page2.Render(Empty(), null, CardsScreen.From([Cards[0] with { State = CardState.Closed }]), screen, area);
        File.WriteAllBytes(Path.Combine(folder, $"job-closed-row-{mode}-{width}.png"), PngWriter.Encode(closedShot.Surface.Pixels, width, height));
    }
}
