using DIR.Lib;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The flight page's text can be selected with the mouse and copied with Ctrl+C or a right-click Copy, through the one
/// component the page and (later) the transcript share, and a press on a button or a link is still theirs (SharpAstro/pilot#383).
/// </summary>
public sealed class TextSelectionTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private static FlightRow Flight(string report) => new()
    {
        Code = "TIA1611",
        Repo = "tianwen",
        RepoPath = "/r/tianwen",
        Issue = 1611,
        Title = "Planets on the GPU",
        Branch = "flight/tia1611",
        Worktree = "/r/tianwen/.claude/worktrees/tia1611",
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = Live.At,
        PullRequest = 7,
        PullRequestUrl = "https://github.com/x/tianwen/pull/7",
        Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "r", Report = report, StartedAt = Live.At, GoAround = 0, ReviewedHead = "cafe0000aaaa" },
        GitHubHead = "cafe0000aaaa",
    };

    // The node lists the flight's PR among its open ones: its link opens the Pull requests page's row, with the ↗ beside it for the browser.
    private static PullRequestsScreen ListedPullRequest() => new(new PullRequestsRow
    {
        Orgs = ["x"], ReadAt = Now, Viewer = "sebgod",
        PullRequests =
        [
            new PullRequestRow
            {
                Repo = "x/tianwen", Number = 7, Title = "Planets on the GPU", Url = "https://github.com/x/tianwen/pull/7", Author = "sebgod",
                Kind = PullRequestKind.ChecksRunning, Label = "Checks running", Flight = "TIA1611", UpdatedAt = Now, CreatedAt = Live.At,
                Head = "flight/tia1611", Base = "main",
            },
        ],
    }, "test", Now);

    private static LegRow[] Legs() =>
    [
        new()
        {
            Flight = "TIA1611", Name = "render", Order = 1, Goal = "Draw the planets from the GPU buffer.", DoneWhen = "The capture shows all eight.",
            State = LegState.Flying, Checklist = [new CheckItem { Text = "buffer", Done = true }, new CheckItem { Text = "shader" }],
        },
    ];

    private const string Report = "1. CI is red: `LayoutDrivenTests` rejects `JobsView.cs:680`.\n2. The gate takes the smaller of the estimate and `job-memory`.";

    /// <summary>The window as the host drives it: the chrome ahead of the router, a clipboard that keeps what it is given.</summary>
    private sealed class Window : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        private readonly InputRouter _router;
        private readonly FlightsScreen _screen;

        public Window(string report = Report, int width = 1280, int height = 900, bool night = false)
        {
            _renderer = new RgbaImageRenderer((uint)width, (uint)height);
            Chrome = new PilotChrome<RgbaImage>(_renderer, new SessionsView<RgbaImage>(_renderer)) { FontPath = SessionsCapture.FontPath };
            Chrome.Flights.CopyText = Copied.Add;
            Chrome.Flights.OnOpen = Opened.Add;
            if (night)
            {
                Chrome.Night.On = true;
            }
            _router = new InputRouter(Chrome.Flights.Ui, new BackgroundTaskTracker(), () => { }) { Widgets = () => Chrome.Widgets };
            _screen = new FlightsScreen([FlightLine.Build([Flight(report)], [], Now, Legs()).Single()], "test", Now);
            Size = new RectF32(0, 0, width, height);
            Chrome.Show(PilotPage.Flights);
            Chrome.Flights.OpenDetail("TIA1611");
            Render();
        }

        public PilotChrome<RgbaImage> Chrome { get; }
        public List<string> Copied { get; } = [];
        public List<string> Opened { get; } = [];
        public RectF32 Size { get; }

        public void Render()
        {
            Chrome.Render(new SessionsScreen([], "test", Now), _screen, null, null, null, null, ListedPullRequest(), Size);
        }

        public RgbaImageRenderer Renderer => _renderer;

        /// <summary>The painted region of the button or link whose hit has <paramref name="action"/>.</summary>
        public ClickableRegion Clickable(string action)
        {
            var regions = new List<ClickableRegion>();
            Chrome.Flights.CollectPaintedRegions(regions);
            return regions.Single(r => r.Result is HitResult.ButtonHit b && b.Action == action);
        }

        /// <summary>The frame's selectable runs in paint order, as a drag meets them.</summary>
        public SelectableTextRegion[] Regions => Chrome.Flights.SelectableTextRegions.ToArray();

        /// <summary>What the window does with an event: the chrome first, then the router; redrawn after, as the host redraws.</summary>
        public bool Send(InputEvent evt)
        {
            var handled = Chrome.HandleInput(evt) || _router.Handle(evt);
            Render();
            return handled;
        }

        public void Drag((float X, float Y) from, (float X, float Y) to)
        {
            Send(new InputEvent.MouseDown(from.X, from.Y));
            Send(new InputEvent.MouseMove(to.X, to.Y, MouseButton.Left));
            Send(new InputEvent.MouseUp(to.X, to.Y));
        }

        public void Dispose() => _renderer.Dispose();
    }

    private static (float X, float Y) Start(SelectableTextRegion r) => (r.X + 0.5f, r.Y + r.Height / 2f);

    private static (float X, float Y) End(SelectableTextRegion r) => (r.X + r.Width - 0.5f, r.Y + r.Height / 2f);

    [Fact]
    public void ADragAcrossTheReviewBlockSelectsItsTextAndCtrlCCopiesItAsTheFindingsRead()
    {
        using var window = new Window();
        var regions = window.Regions;
        var first = regions.First(r => r.Text == "1.");
        var last = regions.Last(r => r.Text.StartsWith("job-memory", StringComparison.Ordinal));

        window.Drag(Start(first), End(last));

        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeTrue();
        window.Chrome.HandleInput(new InputEvent.KeyDown(InputKey.C, InputModifier.Ctrl)).ShouldBeTrue();
        // The findings as the page shows them: the backticks are the code's colour, not characters, and a break where a finding ends.
        window.Copied.Single().ShouldBe("1. CI is red: LayoutDrivenTests rejects JobsView.cs:680.\n2. The gate takes the smaller of the estimate and job-memory");
    }

    [Fact]
    public void ADragWithinOneLineSelectsFromACharacterToACharacter()
    {
        using var window = new Window();
        var words = window.Regions.Where(r => r.Text.StartsWith("rejects", StringComparison.Ordinal)).ToArray();
        var word = words.Single();

        // From inside "rejects" (after its first two letters, as the renderer sets them) to the end of it.
        var two = window.Renderer.MeasureText("re", word.FontPath, word.FontSize).Width;
        window.Drag((word.X + two, word.Y + word.Height / 2f), End(word));

        window.Chrome.Flights.PageSelection.Text.ShouldBe("jects");
    }

    [Fact]
    public void ARightClickOnTheSelectionOffersCopyAndChoosingItCopiesTheSelection()
    {
        using var window = new Window();
        var regions = window.Regions;
        window.Drag(Start(regions.First(r => r.Text == "1.")), End(regions.Last(r => r.Text.StartsWith("job-memory", StringComparison.Ordinal))));
        var inside = regions.First(r => r.Text.StartsWith("rejects", StringComparison.Ordinal));

        window.Send(new InputEvent.MouseDown(inside.X + 3f, inside.Y + inside.Height / 2f, MouseButton.Right)).ShouldBeTrue();

        window.Chrome.Flights.Links.MenuItems.Select(i => i.Label).ShouldBe([LinkMenu.CopySelectionLabel]);
        window.Chrome.Flights.Links.MenuItems[0].OnChoose.ShouldNotBeNull().Invoke();
        window.Copied.Single().ShouldStartWith("1. CI is red");
        window.Chrome.Flights.Links.NoticeShown.ShouldBeTrue();
    }

    [Fact]
    public void ARightClickOnALinkWhileTextIsSelectedOffersCopyUrlBesideCopy()
    {
        using var window = new Window();
        var regions = window.Regions;
        window.Drag(Start(regions.First(r => r.Text == "1.")), End(regions.First(r => r.Text.StartsWith("rejects", StringComparison.Ordinal))));
        var link = window.Clickable("pr:TIA1611");

        window.Send(new InputEvent.MouseDown(link.X + 3f, link.Y + link.Height / 2f, MouseButton.Right));

        window.Chrome.Flights.Links.MenuItems.Select(i => i.Label).ShouldBe([LinkMenu.CopyLabel, LinkMenu.CopySelectionLabel]);
    }

    [Fact]
    public void AClickElsewhereLetsTheSelectionGoAndLeavingThePageDoesToo()
    {
        using var window = new Window();
        var regions = window.Regions;
        var from = Start(regions.First(r => r.Text == "1."));
        var to = End(regions.First(r => r.Text.StartsWith("rejects", StringComparison.Ordinal)));
        window.Drag(from, to);
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeTrue();

        // Empty ground, low on the page.
        window.Send(new InputEvent.MouseDown(1000f, 880f));
        window.Send(new InputEvent.MouseUp(1000f, 880f));
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();

        window.Drag(from, to);
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeTrue();
        window.Chrome.Flights.CloseDetail();
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
    }

    [Fact]
    public void APressWithNoDragSelectsNothing()
    {
        using var window = new Window();
        var word = window.Regions.First(r => r.Text.StartsWith("rejects", StringComparison.Ordinal));

        window.Send(new InputEvent.MouseDown(word.X + 2f, word.Y + word.Height / 2f));
        window.Send(new InputEvent.MouseUp(word.X + 2f, word.Y + word.Height / 2f));

        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
        // And Ctrl+C then is not taken, so it reaches whatever else wants it.
        window.Chrome.HandleInput(new InputEvent.KeyDown(InputKey.C, InputModifier.Ctrl)).ShouldBeFalse();
        window.Copied.ShouldBeEmpty();
    }

    [Fact]
    public void AClickOnALinkOpensItAndSelectsNothing()
    {
        using var window = new Window();
        var link = window.Clickable("pr:TIA1611:browser");
        var (x, y) = (link.X + 3f, link.Y + link.Height / 2f);

        // A press and a release on it, as a click: the host's opener is asked for the PR on GitHub.
        window.Send(new InputEvent.MouseDown(x, y)).ShouldBeTrue();
        window.Send(new InputEvent.MouseUp(x, y));

        window.Opened.ShouldBe(["https://github.com/x/tianwen/pull/7"]);
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
        window.Chrome.Flights.PageSelection.Dragging.ShouldBeFalse();
        // Dragged from it over the text beside, the link still takes the press: nothing is selected from a button's or a link's press.
        var word = window.Regions.First(r => r.Text.StartsWith("rejects", StringComparison.Ordinal));
        window.Drag((x, y), End(word));
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
    }

    // The first run of the review's first finding: its marker "1.", which starts its line.
    private static SelectableTextRegion LineStart(Window window) => window.Regions.First(r => r.Text == "1.");

    [Theory]
    [InlineData(1f)]
    [InlineData(20f)]
    public void ADragBegunLeftOfALinesFirstGlyphSelectsFromItsFirstCharacter(float left)
    {
        using var window = new Window();
        var line = LineStart(window);
        var word = window.Regions.First(r => r.Text.StartsWith("CI", StringComparison.Ordinal));

        window.Drag((line.X - left, line.Y + line.Height / 2f), End(word));

        window.Chrome.Flights.PageSelection.Text.ShouldStartWith("1.");
    }

    [Fact]
    public void ADragBegunInTheLeadingAboveALineStartsAtThatLine()
    {
        using var window = new Window();
        var regions = window.Regions;
        // A line with 8 px or more of leading above it (the page's lines touch in places): 3 px above it is in the leading, where no text is.
        var line = regions.First(r => r.Text.Length > 0 && r.Y > 0
            && regions.Where(o => o.Y + o.Height <= r.Y).Select(o => o.Y + o.Height).DefaultIfEmpty(float.MinValue).Max() is var above
            && above != float.MinValue && r.Y - above >= 8f);
        var end = regions.Last(r => r.Text.Length > 0);
        var press = (line.X + 0.5f, line.Y - 3f);
        regions.Any(r => press.Item1 >= r.X && press.Item1 < r.X + r.Width && press.Item2 >= r.Y && press.Item2 < r.Y + r.Height).ShouldBeFalse();

        window.Drag(press, End(end));

        window.Chrome.Flights.PageSelection.Text.ShouldStartWith(line.Text.Trim());
    }

    [Fact]
    public void APressFarFromAnyTextSelectsNothing()
    {
        using var window = new Window();
        var line = LineStart(window);
        var word = window.Regions.First(r => r.Text.StartsWith("CI", StringComparison.Ordinal));

        // Beyond the slop to the left, and well above the line's leading.
        window.Drag((line.X - 40f, line.Y + line.Height / 2f), End(word));
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
        window.Drag((line.X + 0.5f, line.Y - 40f), End(word));
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
    }

    [Fact]
    public void ADoubleClickInTheMarginSelectsTheLinesFirstWord()
    {
        using var window = new Window();
        var line = LineStart(window);
        var (x, y) = (line.X - 10f, line.Y + line.Height / 2f);

        window.Send(new InputEvent.MouseDown(x, y, ClickCount: 2));
        window.Send(new InputEvent.MouseUp(x, y));

        window.Chrome.Flights.PageSelection.Text.ShouldBe("1.");
    }

    [Fact]
    public void APressOnALinksLeftEdgeStillActsAndSelectsNothing()
    {
        using var window = new Window();
        var link = window.Clickable("pr:TIA1611:browser");
        // On the link itself (its left edge): the link is the router's press and starts no selection.
        var (x, y) = (link.X + 1f, link.Y + link.Height / 2f);

        window.Send(new InputEvent.MouseDown(x, y)).ShouldBeTrue();
        window.Send(new InputEvent.MouseUp(x, y));

        window.Opened.ShouldBe(["https://github.com/x/tianwen/pull/7"]);
        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
    }

    [Fact]
    public void ARowArmedPressInTheMarginTakesTheSameMargin()
    {
        var text = new Pilot.Ui.TextSelection<RgbaImage>(new RgbaImageRenderer(400, 100));
        var region = new SelectableTextRegion(100f, 40f, 120f, 20f, "hello world", SessionsCapture.FontPath, 14f, default, TextAlign.Near, TextAlign.Center);
        text.Frame([region], default);

        // The press is the row's (row returns true): armed in the margin, then the drag takes over once the pointer has moved.
        text.HandleInput(new InputEvent.MouseDown(90f, 50f), (_, _) => true, (_, _) => true).ShouldBeFalse();
        text.Pending.ShouldBeTrue();
        text.HandleInput(new InputEvent.MouseMove(150f, 50f, MouseButton.Left), (_, _) => true, (_, _) => true).ShouldBeTrue();
        text.Dragging.ShouldBeTrue();
        text.HasSelection.ShouldBeTrue();
        text.Text.ShouldStartWith("h");
    }

    [Fact]
    public void AClickOnAButtonStillActsAndSelectsNothing()
    {
        // A report long enough to fold has a Show all pill, a button on the very page whose text is selectable.
        var report = string.Join("\n", Enumerable.Range(1, 3).Select(n => $"{n}. Finding {n}\n   detail A{n}\n   detail B{n}\n   detail C{n}\n   detail D{n}"));
        using var window = new Window(report);
        // A word is a run of its own: the page's words as one string.
        string Said() => string.Concat(window.Regions.Select(r => r.Text));
        Said().ShouldNotContain("D1");
        var show = window.Clickable("flight:TIA1611:review-fold");
        var (x, y) = (show.X + show.Width / 2f, show.Y + show.Height / 2f);

        window.Send(new InputEvent.MouseDown(x, y));
        window.Send(new InputEvent.MouseUp(x, y));

        window.Chrome.Flights.PageSelection.HasSelection.ShouldBeFalse();
        Said().ShouldContain("D1");
    }

    [Fact]
    public void TheHeaderTheGoalTheDoneWhenAndTheChecklistAreSelectableToo()
    {
        using var window = new Window();
        var said = window.Regions.Select(r => r.Text).ToArray();

        // The title, a leg's goal and Done-when, its checklist and the facts line are all runs the host can select.
        string.Concat(said).ShouldContain("Planets on the GPU");
        string.Concat(said).ShouldContain("Draw the planets from the GPU buffer.");
        string.Concat(said).ShouldContain("The capture shows all eight.");
        said.ShouldContain("[x]");
        string.Concat(said).ShouldContain("shader");
        string.Concat(said).ShouldContain("flight/tia1611");
        // The buttons and pills are not: "← Flights" is a pill's label.
        said.ShouldNotContain(t => t.Contains("← Flights", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheHighlightAndItsTextAreReadableInBothPalettes(bool night)
    {
        var palette = night ? Palette.Night : Palette.Standard;

        Contrast(palette.SelectionText, palette.SelectionBg).ShouldBeGreaterThanOrEqualTo(4.5);
        // And the bar is told from the panel it lies on, so the selection is seen at all.
        Contrast(palette.SelectionBg, palette.PanelBg).ShouldBeGreaterThanOrEqualTo(night ? 3.0 : 1.5);
    }

    [Fact]
    public void ASelectionPaintsItsBarAndTheSelectedGlyphsOnIt()
    {
        using var window = new Window();
        var word = window.Regions.First(r => r.Text.StartsWith("rejects", StringComparison.Ordinal));
        var before = window.Renderer.Surface.Pixels.ToArray();

        window.Drag(Start(word), End(word));

        var bar = Palette.Standard.SelectionBg;
        var surface = window.Renderer.Surface;
        var (x, y) = ((int)(word.X + 1f), (int)(word.Y + 1f));
        // The bar's colour is in the pixels under the word where there were none before, the glyphs drawn over it in the selection's ink.
        var at = (y * (int)window.Size.Width + x) * 4;
        window.Renderer.Surface.Pixels.ToArray().SequenceEqual(before).ShouldBeFalse();
        var pixels = surface.Pixels;
        var onBar = false;
        var ink = false;
        for (var py = (int)word.Y; py < (int)(word.Y + word.Height); py++)
        {
            for (var px = (int)word.X; px < (int)(word.X + word.Width); px++)
            {
                var i = (py * (int)window.Size.Width + px) * 4;
                onBar |= pixels[i] == bar.Red && pixels[i + 1] == bar.Green && pixels[i + 2] == bar.Blue;
                ink |= pixels[i] >= 0xd0 && pixels[i + 1] >= 0xd0 && pixels[i + 2] >= 0xd0;
            }
        }
        at.ShouldBeGreaterThanOrEqualTo(0);
        onBar.ShouldBeTrue();
        ink.ShouldBeTrue();
    }

    private static bool IsBar(Window window, float x, float y)
    {
        var bar = Palette.Standard.SelectionBg;
        var pixels = window.Renderer.Surface.Pixels;
        var i = ((int)y * (int)window.Size.Width + (int)x) * 4;
        return pixels[i] == bar.Red && pixels[i + 1] == bar.Green && pixels[i + 2] == bar.Blue;
    }

    [Fact]
    public void ASelectionOverSeveralLinesIsOneBandPerLineWithNoGapBetweenWordsOrLines()
    {
        using var window = new Window();
        var regions = window.Regions;
        var first = regions.First(r => r.Text.StartsWith("CI", StringComparison.Ordinal));
        var last = regions.Last(r => r.Text.Contains("job-memory", StringComparison.Ordinal));
        window.Drag(Start(first), End(last));
        var selection = window.Chrome.Flights.PageSelection;
        selection.HasSelection.ShouldBeTrue();

        var covered = regions.SkipWhile(r => r != first).TakeWhile(r => r != last).Append(last).ToArray();
        var lines = covered.GroupBy(r => MathF.Round((r.Y + r.Height / 2f) / 4f)).Select(g => g.ToArray()).ToArray();
        lines.Length.ShouldBeGreaterThanOrEqualTo(2);

        // A right-click and a painted pixel in a former gap between two words of a line are on the band.
        var gaps = 0;
        foreach (var line in lines)
        {
            for (var k = 1; k < line.Length; k++)
            {
                var (a, b) = (line[k - 1], line[k]);
                var gap = b.X - (a.X + a.Width);
                // Words are regions that abut, each ending in its space: the former gap is that trailing space (or a visible gap).
                var trailing = a.Text.EndsWith(' ');
                if (gap > 1f || trailing)
                {
                    var gx = gap > 1f ? a.X + a.Width + gap / 2f : a.X + a.Width - 1.5f;
                    var gy = a.Y + a.Height / 2f;
                    selection.Contains(gx, gy).ShouldBeTrue($"gap after '{a.Text}'");
                    IsBar(window, gx, gy).ShouldBeTrue($"painted gap after '{a.Text}'");
                    gaps++;
                }
            }
        }
        gaps.ShouldBeGreaterThan(0);

        // Consecutive lines meet: the leading between them is on the band, drawn as well as hit-tested. The seam rows are the proof
        // of one band per line (TextSelectionBandTests counts the rects themselves).
        var (upper, lower) = (lines[0][0], lines[1][0]);
        var x = MathF.Max(upper.X, lower.X) + 1f;
        for (var y = upper.Y + upper.Height / 2f; y < lower.Y + lower.Height / 2f; y += 1f)
        {
            selection.Contains(x, y).ShouldBeTrue($"y={y}");
        }
        for (var y = (int)MathF.Ceiling(upper.Y + upper.Height); y < (int)lower.Y; y++)
        {
            IsBar(window, x, y).ShouldBeTrue($"seam row y={y}");
        }

        // The last line stops at its last glyph, not the margin.
        var lastLine = lines[^1];
        var tail = lastLine[^1];
        var edge = tail.X + tail.Width;
        var mid = tail.Y + tail.Height / 2f;
        selection.Contains(edge - 1f, mid).ShouldBeTrue();
        selection.Contains(edge + 8f, mid).ShouldBeFalse();
        IsBar(window, edge + 8f, mid).ShouldBeFalse();
    }

    [Fact]
    public void ASelectionFollowsItsTextWhenThePageIsScrolled()
    {
        // Long enough that the page scrolls under its head.
        var report = string.Join("\n", Enumerable.Range(1, 40).Select(n => $"{n}. Finding number {n} says something."));
        using var window = new Window(report);
        var word = window.Regions.First(r => r.Text.StartsWith("Finding", StringComparison.Ordinal));
        window.Drag(Start(word), End(word));
        var text = window.Chrome.Flights.PageSelection.Text;
        text.ShouldBe("Finding");

        window.Send(new InputEvent.KeyDown(InputKey.Down, InputModifier.None));

        // The same words, further up the window: the selection holds the text, not the place.
        window.Chrome.Flights.PageSelection.Text.ShouldBe("Finding");
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        static double Lin(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        static double Lum(RGBAColor32 c) => 0.2126 * Lin(c.Red) + 0.7152 * Lin(c.Green) + 0.0722 * Lin(c.Blue);
        var (hi, lo) = (Math.Max(Lum(a), Lum(b)), Math.Min(Lum(a), Lum(b)));
        return (hi + 0.05) / (lo + 0.05);
    }
}
