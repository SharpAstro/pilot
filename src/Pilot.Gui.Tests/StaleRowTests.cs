using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using SharpAstro.Png;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// Stale work in the GUI (#736): a stale card says its age beside its title, a stale flight's row and page say its summary and the raise,
/// and the tower button asks the watchtower why it is not moving, showing the press like Clean up (#706).
/// </summary>
public sealed class StaleRowTests
{
    private const string Summary = "10:02 leg render rechecking since 10:02. open 19 h, waiting on job j3178";
    private const string Refusal = "this node keeps no watchtower (--no-watchtower), so nobody can say";
    private static readonly DateTimeOffset Now = Live.At.AddHours(19);

    private static FlightRow Flight(bool stale = true, FlightState state = FlightState.Flying) => new()
    {
        Code = "TIA1611", Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1611, Title = "Render the planets from the GPU buffer",
        Branch = "flight/tia1611", Worktree = "/r/tianwen/.claude/worktrees/tia1611", Base = "origin/main", State = state, CreatedAt = Live.At,
        StaleSummary = stale ? Summary : null,
        StaleCause = stale ? "flight:job j3178" : null,
        StaleSince = stale ? Live.At.AddHours(12) : null,
        // Ten hours before Now when stale (StaleSince is deliberately a different time); 25 minutes before it for a flight that is still moving.
        LastMovedAt = stale ? Now.AddHours(-10) : Now.AddMinutes(-25),
        LastMove = stale ? "review passed" : "leg render finished",
        StaleRaises = stale ? [new FlightStaleRaise { Bound = "flight", Level = IssuePriority.High, At = Live.At.AddHours(12), Note = "raised to high: open 19 h" }] : null,
    };

    private static FlightLine Line(bool stale = true, FlightState state = FlightState.Flying) => FlightLine.Build([Flight(stale, state)], [], Now, []).Single();

    private static FlightsScreen Screen(bool stale = true, FlightState state = FlightState.Flying) => new([Line(stale, state)], "test", Now);

    private static FlightsView<RgbaImage> NewView(RgbaImageRenderer renderer, out PageButtonFeedbackTests.LateNode node, List<(string Code, string Summary)>? told = null)
    {
        var late = node = new PageButtonFeedbackTests.LateNode();
        return new FlightsView<RgbaImage>(renderer)
        {
            FontPath = SessionsCapture.FontPath,
            Mode = FlightsViewMode.List,
            CanCommand = true,
            OnAskWatchtower = (code, summary) =>
            {
                told?.Add((code, summary));
                return late.Ask(WatchtowerAsks.WhyNotMoving(code, summary));
            },
        };
    }

    [Fact]
    public void ASummaryAttachedWithALegsTableOfCheckRunsShowsItsFirstLineOnly()
    {
        var row = Flight() with { StaleSummary = "19:34 leg main started. TIA1611/main is stale: flying 4 d (card c1). Its check runs:" + Environment.NewLine + "job | started | duration | result | failed" + Environment.NewLine + "j1 | 2026-11-06 07:24 | 30 m | failed | ATest" };

        var line = FlightLine.Build([row], [], Now, []).Single();

        line.StaleSummary.ShouldBe("19:34 leg main started. TIA1611/main is stale: flying 4 d (card c1).");

        // With PILOT_TEST_CAPTURE set, the flight's page at a narrow and a wide size beside that path (ui-changes.md: look at it).
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var screen = new FlightsScreen([line], "test", Now);
        foreach (var (width, height) in new[] { (700, 500), (1600, 500) })
        {
            using var shot = new RgbaImageRenderer((uint)width, (uint)height);
            var view = NewView(shot, out _);
            view.OpenDetail("TIA1611");
            view.Render(screen, new RectF32(0, 0, width, height));
            File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(capture) ?? ".", $"stale-line-{width}.png"), PngWriter.Encode(shot.Surface.Pixels, width, height));
        }
    }

    [Fact]
    public void TheQuestionNamesTheFlightItsSummaryAndAsksForACardOnIt()
    {
        var text = WatchtowerAsks.WhyNotMoving("TIA1611", Summary);

        text.ShouldContain("TIA1611");
        text.ShouldContain(Summary);
        text.ShouldContain("why is this not moving, and what moves it?", Case.Insensitive);
        text.ShouldContain("For-you card");
    }

    [Fact]
    public void AStaleCardSaysItsAgeBesideItsTitleAndAFreshOneDoesNot()
    {
        using var renderer = new RgbaImageRenderer(1, 1);
        var view = new CardsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Clock = () => Live.At.AddHours(5) };
        CardRow Card(string id, DateTimeOffset at) => new() { Id = id, Bin = CardBin.ForYou, Kind = "landed", Subject = "flight/X", Title = $"title of {id}", At = at, State = CardState.Open };

        var old = PageButtonFeedbackTests.Words(view.Tree(CardsScreen.From([Card("c1", Live.At)], [])));
        var fresh = PageButtonFeedbackTests.Words(view.Tree(CardsScreen.From([Card("c2", Live.At.AddHours(4))], [])));

        old.ShouldContain("stale 5 h 0 m");
        old.ShouldContain("title of c1");
        fresh.ShouldNotContain("stale");
    }

    [Fact]
    public void AStaleFlightsRowAndPageSayTheSummaryAndTheRaise()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = NewView(renderer, out _);
        var screen = Screen();
        var bounds = new RectF32(0, 0, 1600, 900);

        view.Render(screen, bounds);
        var row = PageButtonFeedbackTests.Words(view.Tree(screen));
        row.ShouldContain("stale · no progress for 10 h · raised to high");
        row.ShouldContain("rechecking since 10:02");

        view.OpenDetail("TIA1611");
        view.Render(screen, bounds);
        var page = PageButtonFeedbackTests.Words(view.Tree(screen));
        page.ShouldContain("stale:");
        page.ShouldContain("waiting on job j3178");
        page.ShouldContain("raised to high: open 19 h");
    }

    [Fact]
    public void AStaleMarkSaysHowLongTheFlightHasNotMovedAndStaleSinceDoesNotChangeIt()
    {
        var line = Line();
        line.StaleWorkMark.ShouldBe("stale · no progress for 10 h · raised to high");

        var later = FlightLine.Build([Flight() with { StaleSince = Live.At.AddHours(18) }], [], Now, []).Single();
        later.StaleWorkMark.ShouldBe(line.StaleWorkMark);

        // An older node gives no last move: the mark falls back to the plain word, without a number.
        FlightLine.Build([Flight() with { LastMovedAt = null, LastMove = null }], [], Now, []).Single().StaleWorkMark.ShouldBe("stale · raised to high");
    }

    [Fact]
    public void TheAgeTicksWithTheClockWhileTheRowDoesNotMove()
    {
        var row = Flight();
        var first = FlightLine.Build([row], [], Now, []).Single();
        var later = FlightLine.Build([row], [], Now.AddHours(2).AddMinutes(30), []).Single();

        first.Idle.ShouldBe(TimeSpan.FromHours(10));
        later.Idle.ShouldBe(TimeSpan.FromHours(12.5));
        later.Idle.ShouldNotBeNull().ShouldBeGreaterThan(first.Idle.ShouldNotBeNull());
        later.StaleWorkMark.ShouldBe("stale · no progress for 12 h · raised to high");
    }

    [Fact]
    public void TheMarksTooltipHasTheLastMoveWithItsLocalTimeAndTheStaleTimeline()
    {
        var line = Line();
        var time = Now.AddHours(-10).ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);

        line.LastMoveText.ShouldBe($"last: review passed {time}");
        line.StaleWorkTip.ShouldNotBeNull().ShouldContain("stale · no progress for 10 h");
        line.StaleWorkTip.ShouldContain($"last: review passed {time}");
        line.StaleWorkTip.ShouldContain(Summary);
    }

    [Fact]
    public void AFlightThatIsMovingSaysItsLastActivityOnItsPageAndNotInItsRow()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = NewView(renderer, out _);
        var screen = Screen(stale: false);
        var bounds = new RectF32(0, 0, 1600, 900);

        view.Render(screen, bounds);
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldNotContain("last activity");

        view.OpenDetail("TIA1611");
        view.Render(screen, bounds);
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldContain("last activity 25 m ago");

        // A landed flight says nothing.
        Line(stale: false, state: FlightState.Landed).ActivityText.ShouldBeNull();
    }

    [Fact]
    public void AStaleFlightsPageSaysHowLongItHasBeenStillAndItsLastMove()
    {
        var time = Now.AddHours(-10).ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Line().ActivityText.ShouldBe($"no progress for 10 h · last: review passed {time}");

        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = NewView(renderer, out _);
        var screen = Screen();
        view.OpenDetail("TIA1611");
        view.Render(screen, new RectF32(0, 0, 1600, 900));
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldContain($"no progress for 10 h · last: review passed {time}");

        // A landed flight keeps no stale words, whatever is left on its row.
        Line(state: FlightState.Landed).ActivityText.ShouldBeNull();
    }

    [Theory]
    [InlineData(25 * 60, "25 m")]
    [InlineData(10 * 3600 + 59 * 60, "10 h")]
    [InlineData(2 * 86400 + 23 * 3600 + 30 * 60, "2 d 23 h")]
    public void TheMarkSaysTheAgeInTheNodesWordsWhichIsNotSessionLinesAgo(int seconds, string expected)
    {
        var idle = TimeSpan.FromSeconds(seconds);
        var row = Flight() with { LastMovedAt = Now - idle };

        FlightLine.Build([row], [], Now, []).Single().StaleWorkMark.ShouldBe($"stale · no progress for {expected} · raised to high");
        // The same words as the node's digest line (Staleness.Say is Waited.Coarse), and not what SessionLine.Ago would print.
        Waited.Coarse(idle).ShouldBe(expected);
        SessionLine.Ago(idle).ShouldNotBe(expected);
    }

    [Fact]
    public void AFlightThatIsNotStaleHasNoMarkAndNoButton()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = NewView(renderer, out _);
        var screen = Screen(stale: false);

        PageButtonFeedbackTests.Has(view.Tree(screen), FlightsView<RgbaImage>.AskHit("TIA1611")).ShouldBeFalse();
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldNotContain("stale");
    }

    [Theory]
    // From about the narrowest window whose table has the What column (under that the button is on the flight's own page) to a wide one.
    [InlineData(1300, 1f)]
    [InlineData(1900, 1.5f)]
    [InlineData(1900, 1f)]
    [InlineData(2880, 1.5f)]
    public void TheAskButtonHoldsItsWholeLabelAndStaysInsideItsRow(int width, float dpi)
    {
        // SE1, 2026-12-17: the button was as wide as " Ask" alone (the emoji measured as nothing in the text face), so the word ran past its edge, and it
        // hung out of the row's foot.
        using var renderer = new RgbaImageRenderer((uint)width, 600);
        var chrome = AskChrome(renderer, dpi);
        DrawAsk(chrome, width);

        var nodes = new List<Layout.ArrangedNode<float>>();
        chrome.Flights.CollectPaintedNodes(nodes);
        var hit = FlightsView<RgbaImage>.AskHit("TIA1611");
        var button = nodes.First(n => n.Node.Hit is HitResult.ButtonHit b && b.Action == hit).Bounds;
        var label = nodes.Single(n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "🗼 Ask" } });
        var row = nodes.First(n => n.Node.Hit is HitResult.ListItemHit && n.Bounds.Y <= button.Y && n.Bounds.Y + n.Bounds.Height > button.Y).Bounds;

        // As wide as it is drawn: the emoji in the emoji face (where this machine has one) and the word in the text face.
        var size = ((Layout.Content.Text)((Layout.Node.Leaf)label.Node).Content).FontSize * dpi;
        var emoji = FontResolver.ResolveEmojiFont();
        var drawn = (emoji.Length > 0 ? renderer.MeasureText("🗼", emoji, size).Width : 0f) + renderer.MeasureText(" Ask", SessionsCapture.FontPath, size).Width;
        label.Bounds.Width.ShouldBeGreaterThanOrEqualTo(drawn - 0.5f);
        (label.Bounds.X + label.Bounds.Width).ShouldBeLessThan(button.X + button.Width);
        button.Y.ShouldBeGreaterThanOrEqualTo(row.Y);
        (button.Y + button.Height).ShouldBeLessThanOrEqualTo(row.Y + row.Height);
    }

    [Fact]
    public void AStaleRowsTitleBesideTheAskButtonIsWholeOnHoverHoweverShort()
    {
        // The title gives up the button's width, so at the narrow end one well under the 40 characters the other rows go by is cut.
        const string title = "Draw the moons of Jupiter too";
        using var renderer = new RgbaImageRenderer(1300, 600);
        var chrome = AskChrome(renderer, 1f);
        chrome.Render(new SessionsScreen([], "test", Now), new FlightsScreen(FlightLine.Build([Flight() with { Title = title }], [], Now, []), "test", Now), CardsScreen.Empty, new RectF32(0, 0, 1300, 600));

        var nodes = new List<Layout.ArrangedNode<float>>();
        chrome.Flights.CollectPaintedNodes(nodes);
        nodes.First(n => n.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: title } }).Node.Tooltip.ShouldBe(title);
    }

    private static PilotChrome<RgbaImage> AskChrome(RgbaImageRenderer renderer, float dpi)
    {
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath, DpiScale = dpi, Clock = () => Now };
        chrome.Show(PilotPage.Flights);
        // A flight with no legs is a planned one, which In play leaves out.
        chrome.Play.ShowEverything();
        chrome.Flights.Mode = FlightsViewMode.List;
        chrome.Flights.CanCommand = true;
        chrome.Flights.OnAskWatchtower = (_, _) => Task.FromResult<string?>(null);
        return chrome;
    }

    private static void DrawAsk(PilotChrome<RgbaImage> chrome, int width, int height = 600)
    {
        var moving = Flight(stale: false) with { Code = "TIA1612", Title = "Draw the moons" };
        var stale = Flight() with { Title = "Chain flights so one starts only when the one before it has landed" };
        chrome.Render(new SessionsScreen([], "test", Now), new FlightsScreen(FlightLine.Build([stale, moving], [], Now, []), "test", Now), CardsScreen.Empty, new RectF32(0, 0, width, height));
    }

    /// <summary>With PILOT_TEST_CAPTURE set to a file path, writes the window's Flights page with the Ask button on a stale row beside it, at a narrow and a wide size, Standard and Night.</summary>
    [Fact]
    public void CapturesOfTheAskButtonOnAStaleRowInTheWindow()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        foreach (var night in new[] { false, true })
        {
            foreach (var width in new[] { 1300, 1900, 2880 })
            {
                using var renderer = new RgbaImageRenderer((uint)width, 420);
                // At 150 % a 1300 wide window has no What column, and so no button in the row.
                var chrome = AskChrome(renderer, width == 1300 ? 1f : 1.5f);
                chrome.Night.On = night;
                DrawAsk(chrome, width, 420);
                File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(capture) ?? ".", $"ask-{(night ? "night" : "standard")}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 420));
            }
        }
    }

    [Fact]
    public void ALandedFlightKeepsNoStaleMarkAndNoButtonEvenWithASummaryLeftOnIt()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = NewView(renderer, out _);
        var screen = Screen(stale: true, state: FlightState.Landed);

        PageButtonFeedbackTests.Has(view.Tree(screen), FlightsView<RgbaImage>.AskHit("TIA1611")).ShouldBeFalse();
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldNotContain("stale");
        view.OpenDetail("TIA1611");
        view.Render(screen, new RectF32(0, 0, 1600, 900));
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldNotContain("stale");
    }

    [Fact]
    public async Task OnePressTellsTheWatchtowerOnceShowsItIsWithTheNodeThenAccepted()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var told = new List<(string, string)>();
        var view = NewView(renderer, out var node, told);
        var screen = Screen();
        var hit = FlightsView<RgbaImage>.AskHit("TIA1611");

        PageButtonFeedbackTests.Has(view.Tree(screen), hit).ShouldBeTrue();
        PageButtonFeedbackTests.Click(view.Tree(screen), hit);

        node.Asked.ShouldBe([WatchtowerAsks.WhyNotMoving("TIA1611", Summary)]);
        told.ShouldBe([("TIA1611", Summary)]);
        PageButtonFeedbackTests.Has(view.Tree(screen), hit).ShouldBeFalse();
        view.Presses.PendingOf(FlightsView<RgbaImage>.AskKey("TIA1611")).ShouldNotBeNull();

        node.Answer(null);
        await PageButtonFeedbackTests.Until(() => view.Presses.PendingOf(FlightsView<RgbaImage>.AskKey("TIA1611")) is null);
        view.Presses.RefusedOf(FlightsView<RgbaImage>.AskKey("TIA1611")).ShouldBeNull();
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldContain("done");
        node.Asked.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ARefusalIsShownInWordsOnTheFlightsPage()
    {
        using var renderer = new RgbaImageRenderer(1600, 900);
        var view = NewView(renderer, out var node);
        var screen = Screen();
        var hit = FlightsView<RgbaImage>.AskHit("TIA1611");

        PageButtonFeedbackTests.Click(view.Tree(screen), hit);
        node.Answer(Refusal);
        await PageButtonFeedbackTests.Until(() => view.Presses.PendingOf(FlightsView<RgbaImage>.AskKey("TIA1611")) is null);

        view.Presses.RefusedOf(FlightsView<RgbaImage>.AskKey("TIA1611")).ShouldNotBeNull().ShouldContain(Refusal);
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldContain("refused");
        view.OpenDetail("TIA1611");
        view.Render(screen, new RectF32(0, 0, 1600, 900));
        PageButtonFeedbackTests.Words(view.Tree(screen)).ShouldContain("nobody can say");
    }

    private static double Luminance(RGBAColor32 c)
    {
        static double Linear(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.Red) + 0.7152 * Linear(c.Green) + 0.0722 * Linear(c.Blue);
    }

    private static double Contrast(RGBAColor32 a, RGBAColor32 b)
    {
        var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
        return (hi + 0.05) / (lo + 0.05);
    }

    [Fact]
    public void TheMarkHoldsContrastOnTheRowsPlainAlternateHoveredAndSelectedGrounds()
    {
        var measured = new List<string>();
        foreach (var (name, p) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
        {
            foreach (var (ground, bg) in new[] { ("plain", p.Ground), ("alternate", p.RowAltBg), ("hovered", p.RowHoverBg), ("focused", p.RowFocusBg), ("selection bar", p.SelectionBg) })
            {
                // The mark is Held ink; on the selection bar a row's text is drawn again in SelectionText, so that is the pair measured there.
                var ink = ground == "selection bar" ? p.SelectionText : p.Held;
                var ratio = Contrast(ink, bg);
                measured.Add($"{name}/{ground}: {ratio:0.0}:1{(ratio < 4.5 ? " (below 4.5)" : "")}");
            }
        }

        // The standard palette holds AA on every ground. Night (dim reds on black, by design under the dark-adapted eye) is measured and
        // reported but not asserted: its Held ink is 4.2:1 plain and 3.5:1 on the focused row, and its Bright text is lower still, so it is the palette's own limit, not this mark's.
        measured.Where(m => m.StartsWith("standard", StringComparison.Ordinal) && m.Contains("below", StringComparison.Ordinal)).ShouldBeEmpty(string.Join("; ", measured));
    }

    /// <summary>
    /// With PILOT_TEST_CAPTURE set to a file path, writes the flights table with a stale row (and a long title) as PNGs beside it, at 700 and 1400 wide:
    /// <c>stale-before-*</c> is the row as an older node gives it (no last move: the old mark), <c>stale-after-*</c> the mark with its age.
    /// </summary>
    [Fact]
    public void CapturesOfTheFlightsTableWithAStaleRowAtNarrowAndWideWindows()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        const string LongTitle = "Render the planets from the GPU buffer through the shared swapchain with a very long title";
        var moving = Flight(stale: false) with { Code = "TIA1612", Title = "Draw the moons" };
        foreach (var (label, stale) in new[]
        {
            ("before", Flight() with { LastMovedAt = null, LastMove = null, Title = LongTitle }),
            ("after", Flight() with { Title = LongTitle }),
            // The longest mark there is: days, and a raise to urgent.
            ("after-days", Flight() with
            {
                Title = LongTitle, LastMovedAt = Now.AddHours(-71),
                StaleRaises = [new FlightStaleRaise { Bound = "flight", Level = IssuePriority.Urgent, At = Live.At.AddHours(12), Note = "raised to urgent: open 19 h" }],
            }),
        })
        {
            foreach (var width in new[] { 700, 1400 })
            {
                using var renderer = new RgbaImageRenderer((uint)width, 360);
                var view = NewView(renderer, out _);
                var screen = new FlightsScreen(FlightLine.Build([stale, moving], [], Now, []), "test", Now);
                view.Render(screen, new RectF32(0, 0, width, 360));
                File.WriteAllBytes(Path.Combine(dir, $"stale-{label}-{width}.png"), PngWriter.Encode(renderer.Surface.Pixels, width, 360));
            }
        }
    }

    [Theory]
    [InlineData(1600, "list", "idle")]
    [InlineData(1600, "list", "pending")]
    [InlineData(1600, "list", "refused")]
    [InlineData(700, "list", "idle")]
    [InlineData(1400, "list", "idle")]
    [InlineData(1000, "detail", "idle")]
    [InlineData(1000, "detail", "refused")]
    [InlineData(600, "detail", "pending")]
    public async Task TheStaleRowAndPageHaveNoTextOverText(int width, string page, string state)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 900);
        var view = NewView(renderer, out var node);
        var screen = Screen();
        var hit = FlightsView<RgbaImage>.AskHit("TIA1611");
        var bounds = new RectF32(0, 0, width, 900);
        if (page == "detail")
        {
            view.OpenDetail("TIA1611");
        }
        view.Render(screen, bounds);
        if (state != "idle")
        {
            PageButtonFeedbackTests.Click(view.Tree(screen), hit);
        }
        if (state == "refused")
        {
            node.Answer(Refusal);
            await PageButtonFeedbackTests.Until(() => view.Presses.PendingOf(FlightsView<RgbaImage>.AskKey("TIA1611")) is null);
        }

        var arranged = Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));

        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty($"at {width} wide, {page}, {state}");
    }
}
