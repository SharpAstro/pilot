using System.Diagnostics;
using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The script review where jobs and cards are (#224), drawn on the CPU from sample rows with the clock fixed at <see cref="Live.At"/>: the job line's mark for
/// run, refused, overruled and none, in light and dark; a long reason at 420 and 1280 wide with nothing over text and the whole of it on hover; the job's
/// detail; and the script card's code with the refused line marked in the gutter and tinted, its ink measured against that tint. Captures for the PR are written
/// beside PILOT_TEST_CAPTURE when it is set.
/// </summary>
public sealed class ScriptReviewViewTests
{
    private const string LongReason = "it deletes everything under the home folder with a wildcard, and nothing in the script or in a comment shows the folder was checked or made by this script first, so it cannot be told safe";

    private static readonly ScriptReviewRow Refused = new() { Verdict = "refuse", Line = 3, LineText = "rm -rf $HOME/*", Reason = LongReason, EvidenceLines = ["cd $WORK", "# evidence: none"], Tokens = 640, Source = "model" };
    /// <summary>An overruled row as <c>ScriptReviewCache.Overrule</c> writes it: verdict run, the refused line and its text kept, no tokens of its own.</summary>
    private static readonly ScriptReviewRow Overruled = Refused with { Verdict = "run", Tokens = 0, Source = "runanyway", OverruledBy = "sebastian", OverruledAt = Live.At.AddMinutes(-2) };
    private static readonly ScriptReviewRow Ran = new() { Verdict = "run", Source = "parser", Reason = "no destructive command" };

    private static JobRow Job(string id, ScriptReviewRow? review) => new()
    {
        Id = id,
        Command = $"bash cleanup-{id}.sh",
        Cwd = "/r/orbit",
        Owner = "c3d4e5f6",
        OwnerName = "xy1-orb204-parser",
        Flight = "ORB204",
        Leg = "parser",
        State = JobState.Succeeded,
        ExitCode = 0,
        LogPath = $"/data/jobs/{id}.log",
        Timeout = TimeSpan.FromHours(1),
        StartedAt = Live.At.AddMinutes(-9),
        EndedAt = Live.At.AddMinutes(-8),
        Told = true,
        Review = review,
    };

    private static JobsScreen Screen(params JobRow[] rows) => new(JobLine.Build(rows, Live.At), "live", Live.At);

    private static JobRow[] FourStates() => [Job("j1", Ran), Job("j2", Refused), Job("j3", Overruled), Job("j4", null)];

    private static (PilotChrome<RgbaImage> Chrome, JobsView<RgbaImage> Jobs) Chrome(RgbaImageRenderer renderer)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Play.ShowEverything();
        return (chrome, chrome.Jobs);
    }

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange(JobsView<RgbaImage> jobs, RgbaImageRenderer renderer, JobsScreen screen, float width) =>
        Layout.Engine.Arrange(jobs.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

    private static string[] Texts(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged) =>
        [.. arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value.Trim() : null).OfType<string>()];

    private static IDisposable Theme(bool dark) => Palette.StandardForCapture(null, dark);

    [Fact]
    public void TheMarkIsAGlyphAndAWordForRunRefusedOverruledAndNothingForAnOldRow()
    {
        ScriptReviewWords.MarkOf(Ran).ShouldBe(new ReviewMark(ReviewKind.Run, "✓", "reviewed", "reviewed: it may run (no destructive command)"));
        ScriptReviewWords.MarkOf(Refused)?.Kind.ShouldBe(ReviewKind.Refused);
        ScriptReviewWords.MarkOf(Refused)?.Glyph.ShouldBe("✕");
        ScriptReviewWords.MarkOf(Overruled)?.Kind.ShouldBe(ReviewKind.Overruled);
        ScriptReviewWords.MarkOf(Overruled)?.Brief.ShouldStartWith("overruled by sebastian");
        ScriptReviewWords.MarkOf(new ScriptReviewRow { Verdict = "unreviewed", Reason = "claude timed out" })?.Kind.ShouldBe(ReviewKind.Unreviewed);
        // An old row, a job the person handed over, and a row whose review is empty: no mark.
        ScriptReviewWords.MarkOf(null).ShouldBeNull();
        ScriptReviewWords.MarkOf(new ScriptReviewRow()).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheJobLinesMarkSaysRunRefusedOverruledOrNothingInLightAndDark(bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);

        var texts = Texts(Arrange(jobs, renderer, Screen(FourStates()), 1280f));

        texts.Count(t => t == "✓ reviewed").ShouldBe(1);
        texts.Count(t => t.StartsWith("✕ refused", StringComparison.Ordinal)).ShouldBe(1);
        texts.Count(t => t.StartsWith("! overruled", StringComparison.Ordinal)).ShouldBe(1);
        // The old row has no mark: three of the four rows say anything of a review. (The first job's open detail has its own "review" fact, worded apart.)
        texts.Count(t => t == "✓ reviewed" || t.Contains("refused ·", StringComparison.Ordinal) || t.Contains("overruled ·", StringComparison.Ordinal)).ShouldBe(3, string.Join(" | ", texts));
        TextOverlap.Faults(Arrange(jobs, renderer, Screen(FourStates()), 1280f)).Select(f => f.Line).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void ALongReasonEndsInAnEllipsisWithTheWholeOfItOnHoverAndNothingIsOverText(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var arranged = Arrange(jobs, renderer, Screen(FourStates()), width);

        // The table's fixed State column is wider than a 420 page and is the jobs page's own, not the review's: the review's texts are what is held to the page.
        static bool IsReview(string s) => s.Contains("reviewed", StringComparison.Ordinal) || s.Contains("refused", StringComparison.Ordinal) || s.Contains("overruled", StringComparison.Ordinal) || s.Contains("line 3", StringComparison.Ordinal);
        TextOverlap.Faults(arranged).Select(f => f.Line).Where(IsReview).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && IsReview(t.Value)).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
        // The whole reason is the hover of the refused row's mark, whatever the width cuts of the line itself.
        arranged.Select(a => a.Node.Tooltip).OfType<string>().ShouldContain(t => t.StartsWith("✕ refused: line 3: ", StringComparison.Ordinal) && t.Contains(LongReason, StringComparison.Ordinal));
    }

    [Fact]
    public void ARefusedJobsDetailShowsTheVerdictTheLineTheReasonTheEvidenceAndTheTokens()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j2", Refused));
        jobs.Select(screen, screen.Lines[0]);

        var text = string.Join(' ', Texts(Arrange(jobs, renderer, screen, 1280f)));

        text.ShouldContain("✕ refused (refuse, by model)");
        text.ShouldContain("3: rm -rf $HOME/*");
        text.ShouldContain("it deletes everything");
        text.ShouldContain("# evidence: none");
        text.ShouldContain("640");

        var overruled = Screen(Job("j3", Overruled));
        jobs.Select(overruled, overruled.Lines[0]);
        var overruledText = string.Join(' ', Texts(Arrange(jobs, renderer, overruled, 1280f)));
        overruledText.ShouldContain("! overruled (refused at line 3, by runanyway)");
        overruledText.ShouldContain("by sebastian");
        overruledText.ShouldContain("3: rm -rf $HOME/*");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheMarksInkReadsAtFourPointFiveOnEveryRowBackground(bool dark)
    {
        using var theme = Theme(dark);
        Palette.Current = Palette.Standard;
        var p = Palette.Current;
        foreach (var kind in Enum.GetValues<ReviewKind>())
        {
            var ink = JobsView<RgbaImage>.ReviewInk(kind);
            foreach (var ground in new[] { p.Ground, p.RowAltBg, p.RowHoverBg, p.RowFocusBg, p.RowFocusHoverBg })
            {
                Contrast.Ratio(ink, ground).ShouldBeGreaterThanOrEqualTo(Contrast.AA, $"{kind} on {ground}, dark={dark}");
            }
        }
    }

    private static CardRow ScriptCard(string kind = CardKinds.ScriptRefused, string script = "set -e\ncd $WORK\nrm -rf $HOME/*\necho done") => new()
    {
        Id = "c801", Bin = CardBin.ForYou, Kind = kind, Subject = "session/xy1-orb204-parser/ab12cd34", State = CardState.Open, At = Live.At,
        Title = kind == CardKinds.ScriptRefused ? "xy1-orb204-parser's script in orbit was refused at line 3" : "xy1-orb204-parser's script in orbit could not be reviewed, so it did not run",
        Summary = "The script review refused a script and nothing ran.",
        Detail = (kind == CardKinds.ScriptRefused ? $"Refused line 3: rm -rf $HOME/*\nReason: {LongReason}" : "Not reviewed: claude timed out")
            + $"\n\nHanded over by: xy1-orb204-parser\nShell: bash\nFolder: /r/orbit\n\nScript:\n{script}",
        Choices = [new CardChoice { Label = "Overrule and run", Verb = Verbs.RunAnyway, Target = "card/c801" }],
    };

    /// <summary>A seeded run of 25,984 base64 characters: the shape of the script that hid card c39823's one-line command (#2127), never its bytes.</summary>
    private static string Blob()
    {
        var bytes = new byte[19_488];
        new Random(2127).NextBytes(bytes);
        return Convert.ToBase64String(bytes);
    }

    private static string OneLineScript() => $"pwsh -NoProfile -Command \"[IO.File]::WriteAllBytes('job.zip',[Convert]::FromBase64String('{Blob()}'))\"; ./job.ps1";

    /// <summary>The one-line script card (#2127): line 1 refused, its whole text the script.</summary>
    private static CardRow BlobCard()
    {
        var script = OneLineScript();
        return ScriptCard(script: script) with
        {
            Id = "c802",
            Title = "xy1-orb204-parser's script in orbit was refused at line 1",
            Detail = $"Refused line 1: {script}\nReason: {LongReason}\n\nHanded over by: xy1-orb204-parser\nShell: bash\nFolder: /r/orbit\n\nScript:\n{script}",
        };
    }

    private const string FilePath = "C:\\Users\\sample\\source\\repos\\orbit\\.claude\\worktrees\\orb204\\tools\\nightly\\maintenance\\cleanup-old-build-output-and-caches.sh";
    private const string FileCommand = "bash tools/nightly/maintenance/cleanup-old-build-output-and-caches.sh --older-than 14d --include-package-caches --dry-run false";

    /// <summary>A card about a script file (#2128), as <c>ScriptGate.DetailOf</c> writes it: the header names the file and the command, the script is the file's text.</summary>
    private static CardRow FileCard(string path = FilePath, string command = FileCommand)
    {
        const string script = "set -e\ncd $WORK\nrm -rf $HOME/*\necho done";
        return ScriptCard(script: script) with
        {
            Id = "c803",
            Title = "xy1-orb204-parser's script cleanup-old-build-output-and-caches.sh in orbit was refused at line 3",
            Detail = $"Refused line 3: rm -rf $HOME/*\nReason: {LongReason}\n\nHanded over by: xy1-orb204-parser\nShell: bash\nFolder: /r/orbit\nScript file: {path}\nCommand: {command}\n\nScript:\n{script}",
        };
    }

    private const string SecondReason = "git checkout -- . loses the changes in the worktree, and no line shows they were kept";

    private static readonly ScriptReviewRow TwoRefused = Refused with
    {
        Line = 2,
        LineText = "git checkout -- .",
        Reason = SecondReason,
        Refused =
        [
            new ScriptRefusedLine { Line = 2, LineText = "git checkout -- .", Reason = SecondReason },
            new ScriptRefusedLine { Line = 3, LineText = "rm -rf $HOME/*", Reason = LongReason },
        ],
    };

    /// <summary>A card refusing two lines (#2107).</summary>
    private static CardRow TwoLineCard()
    {
        const string script = "set -e\ngit checkout -- .\nrm -rf $HOME/*\necho done";
        return ScriptCard(script: script) with
        {
            Id = "c804",
            Title = "xy1-orb204-parser's script in orbit was refused at lines 2 and 3",
            Detail = $"Refused line 2: git checkout -- .\nReason: {SecondReason}\nRefused line 3: rm -rf $HOME/*\nReason: {LongReason}\n\nHanded over by: xy1-orb204-parser\nShell: bash\nFolder: /r/orbit\n\nScript:\n{script}",
        };
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void ACardRefusingTwoLinesSaysBothReasonsAndMarksBothRows(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var arranged = ArrangeCard(TwoLineCard(), width, renderer);
        var texts = Texts(arranged);

        texts.Count(t => t == ScriptCodeView.Marker).ShouldBe(2);
        var said = NoSpaces(texts);
        said.ShouldContain(NoSpaces(["Refused line 2: git checkout -- ."]));
        said.ShouldContain(NoSpaces(["Refused line 3: rm -rf $HOME/*"]));
        said.ShouldContain(NoSpaces([SecondReason]));
        said.ShouldContain(NoSpaces([LongReason]));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
    }

    [Fact]
    public void ATwoLineRefusalsJobDetailShowsEachLineAndReason()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j2", TwoRefused));
        jobs.Select(screen, screen.Lines[0]);

        var text = NoSpaces(Texts(Arrange(jobs, renderer, screen, 1280f)));

        text.ShouldContain(NoSpaces(["2: git checkout -- ."]));
        text.ShouldContain(NoSpaces(["3: rm -rf $HOME/*"]));
        text.ShouldContain(NoSpaces([SecondReason]));
        text.ShouldContain(NoSpaces([LongReason]));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(160)]
    public void InCellsACardRefusingTwoLinesSaysBothReasonsAndMarksBothRows(int columns)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
        view.ToggleDetail("c804");

        var arranged = Layout.Engine.Arrange(view.Tree(CardsScreen.From([TwoLineCard()])), new Rect<int>(0, 0, columns, 200), CellMeasureContext.PixelAuthored);
        var texts = arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value.Trim() : null).OfType<string>().ToArray();

        texts.Count(t => t == ScriptCodeView.Marker).ShouldBe(2);
        var said = NoSpaces(texts);
        said.ShouldContain(NoSpaces(["Refused line 2: git checkout -- ."]));
        said.ShouldContain(NoSpaces(["Refused line 3: rm -rf $HOME/*"]));
        said.ShouldContain(NoSpaces([SecondReason]));
        said.ShouldContain(NoSpaces([LongReason]));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(100)]
    [InlineData(160)]
    public void InCellsATwoLineRefusalsJobDetailShowsEachLineAndReason(int columns)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j2", TwoRefused));
        jobs.Select(screen, screen.Lines[0]);

        var arranged = Layout.Engine.Arrange(jobs.Tree(screen), new Rect<int>(0, 0, columns, 200), CellMeasureContext.PixelAuthored);
        var text = NoSpaces(arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value.Trim() : null).OfType<string>());

        text.ShouldContain(NoSpaces(["2: git checkout -- ."]));
        text.ShouldContain(NoSpaces(["3: rm -rf $HOME/*"]));
        text.ShouldContain(NoSpaces([SecondReason]));
        text.ShouldContain(NoSpaces([LongReason]));
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(420f, false)]
    public void ANarrowTwoLineRefusalsJobDetailShowsEachLineAndReasonInsideThePage(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j2", TwoRefused));
        jobs.Select(screen, screen.Lines[0]);

        var arranged = Arrange(jobs, renderer, screen, width);
        var text = NoSpaces(Texts(arranged));

        text.ShouldContain(NoSpaces(["2: git checkout -- ."]));
        text.ShouldContain(NoSpaces(["3: rm -rf $HOME/*"]));
        text.ShouldContain(NoSpaces([SecondReason]));
        text.ShouldContain(NoSpaces([LongReason]));
        static bool IsRefusal(string s) => s.Contains("git checkout", StringComparison.Ordinal) || s.Contains("rm -rf", StringComparison.Ordinal) || s.Contains("shows", StringComparison.Ordinal);
        TextOverlap.Faults(arranged).Select(f => f.Line).Where(IsRefusal).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void TheJobRowsMarkNamesBothLinesBeforeTheReasonsItCuts(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var overruled = TwoRefused with { Verdict = "run", Source = "runanyway", OverruledBy = "sebastian", OverruledAt = Live.At.AddMinutes(-2) };
        var arranged = Arrange(jobs, renderer, Screen(Job("j2", TwoRefused), Job("j3", overruled)), width);
        var measure = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);

        foreach (var head in new[] { "✕ refused · lines 2 and 3", "! overruled · overruled by sebastian: lines 2 and 3" })
        {
            var mark = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith(head, StringComparison.Ordinal));
            var text = (Layout.Content.Text)((Layout.Node.Leaf)mark.Node).Content;
            // Both numbers stand before the first reason, in the text and on hover, and the text stays inside the page.
            (mark.Bounds.X + mark.Bounds.Width).ShouldBeLessThanOrEqualTo(width + 0.5f);
            var hover = mark.Node.Tooltip.ShouldNotBeNull();
            hover.IndexOf("lines 2 and 3", StringComparison.Ordinal).ShouldBeLessThan(hover.IndexOf(SecondReason, StringComparison.Ordinal));
            hover.ShouldContain(LongReason);
            // On a wide page the numbers are seen, whatever is cut after them. At 420 the table's Command column is 70 px, the command's own limit,
            // which cuts the mark's first word too, so there only the hover and the job's detail can say the lines.
            if (width > 420f)
            {
                Convert.ToSingle(measure.MeasureText(head + "…", text.FontSize).Width).ShouldBeLessThanOrEqualTo(Convert.ToSingle(mark.Bounds.Width), head);
            }
        }
    }

    [Fact]
    public void ASecondRefusedLineOutsideTheWindowIsStillNamedAboveTheCodeAndTheWindowStaysRoundTheFirst()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var script = string.Join('\n', Enumerable.Range(1, 500).Select(n => n == 100 ? "git checkout -- ." : n == 400 ? "rm -rf $HOME/*" : $"echo step {n}"));
        var card = ScriptCard(script: script) with
        {
            Detail = $"Refused line 100: git checkout -- .\nReason: {SecondReason}\nRefused line 400: rm -rf $HOME/*\nReason: {LongReason}\n\nHanded over by: x\nShell: bash\nFolder: /r/orbit\n\nScript:\n{script}",
        };

        var texts = Texts(ArrangeCard(card, 800f, renderer));

        var said = NoSpaces(texts);
        said.ShouldContain(NoSpaces(["Refused line 400: rm -rf $HOME/*"]));
        said.ShouldContain(NoSpaces([LongReason]));
        texts.Count(t => t == ScriptCodeView.Marker).ShouldBe(1);
        texts.ShouldContain("100");
        texts.ShouldNotContain("400");
        ScriptText.WindowOf(500, 100).Last.ShouldBeLessThan(400);
    }

    private static System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> ArrangeCard(CardRow card, float width, RgbaImageRenderer renderer)
    {
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
        view.ToggleDetail(card.Id);
        return Layout.Engine.Arrange(view.Tree(CardsScreen.From([card])), new Rect<float>(0, 0, width, 3000), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
    }

    private static string NoSpaces(IEnumerable<string> texts) => string.Concat(texts).Replace(" ", "", StringComparison.Ordinal);

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void ACardAboutAFileNamesTheFileAndItsCommandAboveTheCodeAndMarksTheFilesLine(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var arranged = ArrangeCard(FileCard(), width, renderer);
        var texts = Texts(arranged);

        var header = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith("cleanup-old-build-output-and-caches.sh · bash · /r/orbit", StringComparison.Ordinal));
        header.Node.Tooltip.ShouldNotBeNull().ShouldStartWith(FilePath);
        header.Node.ShouldBeOfType<Layout.Node.Leaf>().Content.ShouldBeOfType<Layout.Content.Text>().Selectable.ShouldBeTrue();
        texts.ShouldNotContain(t => t.StartsWith("script ·", StringComparison.Ordinal));
        NoSpaces(texts).ShouldContain(NoSpaces(["Command: ", FileCommand]));
        // One marker, on the row whose number is the file's line 3.
        var marker = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value == ScriptCodeView.Marker);
        arranged.ShouldContain(a => a.Node is Layout.Node.Leaf && ((Layout.Node.Leaf)a.Node).Content is Layout.Content.Text && ((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value == "3" && a.Bounds.Y == marker.Bounds.Y);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
    }

    [Theory]
    [InlineData(420f)]
    [InlineData(1280f)]
    public void ALongFileNameIsCutInsideTheCardWithTheWholePathOnHover(float width)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var name = "rebuild-" + string.Join("-", Enumerable.Repeat("every-package-cache", 20)) + ".sh";
        var path = "/home/sample/orbit/tools/" + name;
        var arranged = ArrangeCard(FileCard(path), width, renderer);

        var header = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.StartsWith(name, StringComparison.Ordinal));
        (header.Bounds.X + header.Bounds.Width).ShouldBeLessThanOrEqualTo(width + 0.5f);
        header.Node.Tooltip.ShouldNotBeNull().ShouldStartWith(path);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
    }

    [Fact]
    public void ALongCommandSaysThatItWasCut()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var command = "bash cleanup.sh " + string.Join(' ', Enumerable.Range(1, 200).Select(n => $"--keep build{n}"));
        var texts = Texts(ArrangeCard(FileCard(command: command), 800f, renderer));

        NoSpaces(texts).ShouldContain("cut");
        NoSpaces(texts).ShouldContain(NoSpaces([$"line of {command.Length:N0} characters"]));
        texts.ShouldNotContain(t => t.Contains(command, StringComparison.Ordinal));
    }

    [Fact]
    public void ACardWithNoFileNamesTheScriptAsBeforeAndNoCommand()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var texts = Texts(ArrangeCard(ScriptCard(), 800f, renderer));

        texts.ShouldContain("script · bash · /r/orbit");
        texts.ShouldNotContain(t => t.Contains("Command:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(160)]
    public void TheTerminalDrawsTheSameFileNameAndCommandFromTheSameDeclaration(int columns)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
        view.ToggleDetail("c803");
        var arranged = Layout.Engine.Arrange(view.Tree(CardsScreen.From([FileCard()])), new Rect<int>(0, 0, columns, 200), CellMeasureContext.PixelAuthored);
        var texts = arranged.Select(a => (a.Node as Layout.Node.Leaf)?.Content is Layout.Content.Text t ? t.Value : null).OfType<string>().ToArray();

        texts.ShouldContain(t => t.StartsWith("cleanup-old-build-output-and-caches.sh · bash", StringComparison.Ordinal));
        NoSpaces(texts).ShouldContain(NoSpaces(["Command: ", FileCommand]));
    }

    [Fact]
    public void AJobsDetailNamesTheFileTheReviewReadAndNoneForARowWithoutOne()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j5", Refused with { Files = [new ScriptReviewFile { Path = FilePath, Sha256 = "AB" }] }));
        jobs.Select(screen, screen.Lines[0]);
        var texts = Texts(Arrange(jobs, renderer, screen, 1280f));
        texts.ShouldContain("read");
        NoSpaces(texts).ShouldContain(NoSpaces([FilePath]));

        var without = Screen(Job("j2", Refused));
        jobs.Select(without, without.Lines[0]);
        Texts(Arrange(jobs, renderer, without, 1280f)).ShouldNotContain("read");
    }

    private static Rect<T> Leaf<T>(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<T>> arranged, Func<string, bool> text) where T : struct, System.Numerics.INumber<T> =>
        arranged.First(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && text(t.Value.Trim())).Bounds;

    [Theory]
    [InlineData(420f)]
    [InlineData(1280f)]
    public void TheReadFileStandsBesideItsLabelAsTheOtherFactsDo(float width)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j5", Refused with { Files = [new ScriptReviewFile { Path = "tools/check.ps1", Sha256 = "AB" }] }));
        jobs.Select(screen, screen.Lines[0]);

        var arranged = Arrange(jobs, renderer, screen, width);

        var (label, other) = (Leaf(arranged, t => t == "read"), Leaf(arranged, t => t == "timeout"));
        var (value, otherValue) = (Leaf(arranged, t => t == "tools/check.ps1"), Leaf(arranged, t => t == "1h" || t == "60m" || t == "1h 0m"));
        label.X.ShouldBe(other.X);
        label.Width.ShouldBe(other.Width);
        value.X.ShouldBe(otherValue.X);
        value.Y.ShouldBe(label.Y);
        label.Height.ShouldBe(other.Height);
        // One short file is one row: the next fact starts a Fact row's height below.
        (Leaf(arranged, t => t == "line").Y - label.Y).ShouldBe(20f, 0.5f);
        TextOverlap.Faults(arranged).Select(f => f.Line).Where(l => l.Contains("check.ps1", StringComparison.Ordinal)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(420f)]
    [InlineData(1280f)]
    public void ALongPathAndSeveralFilesWrapInsideTheirColumn(float width)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j5", Refused with { Files = [new ScriptReviewFile { Path = FilePath, Sha256 = "AB" }, new ScriptReviewFile { Path = "tools/check.ps1", Sha256 = "CD" }] }));
        jobs.Select(screen, screen.Lines[0]);

        var arranged = Arrange(jobs, renderer, screen, width);

        var label = Leaf(arranged, t => t == "read");
        var next = Leaf(arranged, t => t == "line");
        var words = arranged.Where(a => a.Bounds.Y >= label.Y && a.Bounds.Y < next.Y && a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Trim() != "read").ToList();
        words.ShouldNotBeEmpty();
        words.ShouldAllBe(a => a.Bounds.X >= label.X + label.Width - 0.5f && a.Bounds.X + a.Bounds.Width <= width + 0.5f);
        words.Min(a => a.Bounds.Y).ShouldBe(label.Y);
        // Not stretched down the wrapped value, where its words would be centred a line below the first.
        label.Height.ShouldBe(Leaf(arranged, t => t == "timeout").Height);
        TextOverlap.Faults(System.Collections.Immutable.ImmutableArray.ToImmutableArray(arranged.Where(a => a.Bounds.Y >= label.Y && a.Bounds.Y < next.Y))).Select(f => f.Line).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(100)]
    [InlineData(160)]
    public void InCellsTheReadFileStandsBesideItsLabelToo(int columns)
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var screen = Screen(Job("j5", Refused with { Files = [new ScriptReviewFile { Path = "tools/check.ps1", Sha256 = "AB" }] }));
        jobs.Select(screen, screen.Lines[0]);

        var arranged = Layout.Engine.Arrange(jobs.Tree(screen), new Rect<int>(0, 0, columns, 60), CellMeasureContext.PixelAuthored);

        var (label, other) = (Leaf(arranged, t => t == "read"), Leaf(arranged, t => t == "timeout"));
        var value = Leaf(arranged, t => t == "tools/check.ps1");
        label.X.ShouldBe(other.X);
        value.Y.ShouldBe(label.Y);
        value.X.ShouldBe(label.X + label.Width);
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void TheCardDrawsTheScriptWithTheRefusedLineMarkedInTheGutterAndNothingOverText(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        var arranged = ArrangeCard(ScriptCard(), width, renderer);
        var texts = Texts(arranged);

        // One marker, on the refused line, and the numbers of the four lines.
        texts.Count(t => t == ScriptCodeView.Marker).ShouldBe(1);
        new[] { "1", "2", "3", "4" }.ShouldAllBe(n => texts.Contains(n));
        string.Join(' ', texts).ShouldContain("rm -rf $HOME/*");
        string.Join(' ', texts).ShouldContain("Refused line 3");
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
    }

    [Fact]
    public void AnUnreviewedCardDrawsTheScriptWithNoMarkerBecauseNoLineIsNamed()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var texts = Texts(ArrangeCard(ScriptCard(CardKinds.ScriptUnreviewed), 800f, renderer));

        texts.Count(t => t == ScriptCodeView.Marker).ShouldBe(0);
        string.Join(' ', texts).ShouldContain("Not reviewed: claude timed out");
        texts.ShouldContain("4");
    }

    [Theory]
    [InlineData(420f, true)]
    [InlineData(1280f, true)]
    [InlineData(420f, false)]
    [InlineData(1280f, false)]
    public void ACardWithALongBlobNamesItsSizeAndSaysThatOverruleRunsAllOfIt(float width, bool dark)
    {
        using var theme = Theme(dark);
        using var renderer = new RgbaImageRenderer(1, 1);
        // A card stored before the node cut the line: the whole of it in its detail.
        var arranged = ArrangeCard(BlobCard(), width, renderer);
        var texts = Texts(arranged);
        var hovers = arranged.Select(a => a.Node.Tooltip).OfType<string>().ToArray();

        var said = string.Join(' ', texts);
        said.ShouldContain("‹base64, 25,984");
        said.ShouldContain("Overrule and run runs all of it.");
        said.ShouldContain("25,984 characters of this script are not shown");
        var longest = Blob()[..60];
        texts.Concat(hovers).ShouldAllBe(t => !t.Contains(longest, StringComparison.Ordinal) && t.Length < 500);
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty();
        arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text }).ShouldAllBe(a => a.Bounds.X + a.Bounds.Width <= width + 0.5f);
        // The code line takes the box's width, so it ends in an ellipsis inside the card instead of running off its edge.
        var code = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text t } && t.Value.Contains("./job.ps1", StringComparison.Ordinal) && t.Value.Contains("WriteAllBytes", StringComparison.Ordinal));
        code.Bounds.Width.ShouldBeGreaterThan(width / 2);
        Contrast.Ratio(Palette.Current.Body, Palette.Current.Ground).ShouldBeGreaterThanOrEqualTo(Contrast.AA);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheScriptsInkReadsAtFourPointFiveOnItsGroundAndOnTheRefusedTintAndTheTintIsSeen(bool dark)
    {
        var p = dark ? Palette.BuiltIn : Palette.BuiltInLight;
        var ground = ScriptCodeView.Ground(p);
        var tint = ScriptCodeView.Tint(p);

        foreach (var bg in new[] { ground, tint })
        {
            Contrast.Ratio(ScriptCodeView.Ink(p, bg), bg).ShouldBeGreaterThanOrEqualTo(Contrast.AA, $"ink, dark={dark}");
            Contrast.Ratio(ScriptCodeView.Quiet(p, bg), bg).ShouldBeGreaterThanOrEqualTo(Contrast.AA, $"numbers, dark={dark}");
        }
        // The tint is a second cue beside the marker: it must differ from the ground, though colour alone never carries the meaning.
        tint.ShouldNotBe(ground);
    }

    [Fact]
    public void ALongScriptShowsTheWindowRoundTheRefusedLineAndCountsTheRest()
    {
        ScriptText.WindowOf(10, 3).ShouldBe((1, 10));
        var (first, last) = ScriptText.WindowOf(500, 300);
        (last - first + 1).ShouldBe(ScriptText.Window);
        first.ShouldBeLessThanOrEqualTo(300);
        last.ShouldBeGreaterThanOrEqualTo(300);
        ScriptText.WindowOf(500, 499).Last.ShouldBe(500);
        ScriptText.WindowOf(500, null).First.ShouldBe(1);

        using var renderer = new RgbaImageRenderer(1, 1);
        var script = string.Join('\n', Enumerable.Range(1, 500).Select(n => n == 300 ? "rm -rf $HOME/*" : $"echo step {n}"));
        var card = ScriptCard(script: script) with { Detail = $"Refused line 300: rm -rf $HOME/*\nReason: {LongReason}\n\nHanded over by: x\nShell: bash\nFolder: /r/orbit\n\nScript:\n{script}" };
        var texts = Texts(ArrangeCard(card, 800f, renderer));
        texts.ShouldContain(t => t.StartsWith("… ", StringComparison.Ordinal) && t.EndsWith("earlier lines", StringComparison.Ordinal));
        texts.ShouldContain(t => t.StartsWith("… ", StringComparison.Ordinal) && t.EndsWith("more lines", StringComparison.Ordinal));
    }

    /// <summary>
    /// The jobs list with many rows with long reasons builds about what rows without a review build: at most the mark's one line more per row, counted in
    /// arranged nodes, which a loaded machine cannot change. The frame time is reported as a diagnostic only, never asserted.
    /// </summary>
    [Fact]
    public void ManyRowsWithLongReasonsCostAboutWhatRowsWithoutAReviewCost()
    {
        const int rows = 200;
        using var renderer = new RgbaImageRenderer(1, 1);
        var (_, jobs) = Chrome(renderer);
        var plain = Screen([.. Enumerable.Range(1, rows).Select(n => Job($"j{n}", null))]);
        var reviewed = Screen([.. Enumerable.Range(1, rows).Select(n => Job($"j{n}", n % 2 == 0 ? Refused : Overruled))]);

        (int Nodes, double Ms) Frame(JobsScreen screen)
        {
            var watch = Stopwatch.StartNew();
            var arranged = Arrange(jobs, renderer, screen, 420f);
            return (arranged.Length, watch.Elapsed.TotalMilliseconds);
        }

        Frame(plain);
        Frame(reviewed);
        var without = Frame(plain);
        var with = Frame(reviewed);
        TestContext.Current.SendDiagnosticMessage(
            $"jobs list, {rows} rows at 420 wide: {without.Nodes} nodes in {without.Ms:0.0} ms without a review, {with.Nodes} nodes in {with.Ms:0.0} ms with long reasons");
        // A reviewed row adds its mark's line (one text, in a row of its own): a long reason is one ellipsised text, never a node per word.
        var extraPerRow = (with.Nodes - without.Nodes) / (double)rows;
        extraPerRow.ShouldBeLessThanOrEqualTo(3, $"{with.Nodes} nodes with a review against {without.Nodes} without");
    }

    [Fact]
    public void CapturesOfTheJobsListAndTheScriptCardAreWrittenWhenAskedFor()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var folder = Path.GetDirectoryName(capture) ?? ".";
        foreach (var dark in new[] { true, false })
        {
            using var theme = Theme(dark);
            foreach (var width in new[] { 420u, 1280u })
            {
                const int height = 520;
                const int tall = 760;
                using var jobsShot = new RgbaImageRenderer(width, height);
                var (_, jobs) = Chrome(jobsShot);
                var screen = Screen(FourStates());
                jobs.Select(screen, screen.Lines.First(l => l.Id == "j2"));
                jobs.Render(screen, new RectF32(0, 0, width, height));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-jobs-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(jobsShot.Surface.Pixels, (int)width, height));

                using var cardShot = new RgbaImageRenderer(width, height);
                var view = new CardsView<RgbaImage>(cardShot) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
                view.ToggleDetail("c801");
                view.Render(CardsScreen.From([ScriptCard()]), new RectF32(0, 0, width, height));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-card-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(cardShot.Surface.Pixels, (int)width, height));

                using var blobShot = new RgbaImageRenderer(width, height);
                var blobView = new CardsView<RgbaImage>(blobShot) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
                blobView.ToggleDetail("c802");
                blobView.Render(CardsScreen.From([BlobCard()]), new RectF32(0, 0, width, height));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-blob-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(blobShot.Surface.Pixels, (int)width, height));

                using var fileShot = new RgbaImageRenderer(width, tall);
                var fileView = new CardsView<RgbaImage>(fileShot) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
                fileView.ToggleDetail("c803");
                fileView.Render(CardsScreen.From([FileCard()]), new RectF32(0, 0, width, tall));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-file-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(fileShot.Surface.Pixels, (int)width, tall));

                using var fileJobShot = new RgbaImageRenderer(width, tall);
                var (_, fileJobs) = Chrome(fileJobShot);
                var fileScreen = Screen(Job("j5", Refused with { Files = [new ScriptReviewFile { Path = FilePath, Sha256 = "AB" }] }));
                fileJobs.Select(fileScreen, fileScreen.Lines[0]);
                fileJobs.Render(fileScreen, new RectF32(0, 0, width, tall));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-filejob-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(fileJobShot.Surface.Pixels, (int)width, tall));

                using var twoShot = new RgbaImageRenderer(width, tall);
                var twoView = new CardsView<RgbaImage>(twoShot) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddMinutes(1) };
                twoView.ToggleDetail("c804");
                twoView.Render(CardsScreen.From([TwoLineCard()]), new RectF32(0, 0, width, tall));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-two-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(twoShot.Surface.Pixels, (int)width, tall));

                using var twoJobShot = new RgbaImageRenderer(width, tall);
                var (_, twoJobs) = Chrome(twoJobShot);
                var twoScreen = Screen(Job("j6", TwoRefused));
                twoJobs.Select(twoScreen, twoScreen.Lines[0]);
                twoJobs.Render(twoScreen, new RectF32(0, 0, width, tall));
                File.WriteAllBytes(Path.Combine(folder, $"script-review-twojob-{(dark ? "dark" : "light")}-{width}.png"), PngWriter.Encode(twoJobShot.Surface.Pixels, (int)width, tall));
            }
        }
    }
}
