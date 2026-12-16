using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The flight page's priority is one pill (PIL1491), the shared <c>PriorityPicker</c>: it reads the flight's level from its row, opens the four
/// levels and a clear choice with the current one lit, and a pick sends flight-priority to the flight. The list's menu lists the levels with the
/// current one marked. Rendered CPU captures narrow and wide, light and dark, closed and open, with no text over text and the pill on the action row's one height.
/// </summary>
public sealed class FlightPriorityPickerTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);

    private static FlightRow Flight(IssuePriority? level, bool field = true) => new()
    {
        Code = "PIL1491", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1491,
        Title = "Flight page: the priority is one dropdown showing the current level, not four buttons",
        Branch = "flight/pil1491", Worktree = "/w/pil1491", Base = "origin/main", State = FlightState.Flying,
        CreatedAt = Live.At, HasPriorityField = field, IssuePriority = level,
    };

    private static FlightLine Line(FlightRow flight, string? stale = null)
    {
        var line = FlightLine.Build([flight], [], Now, [], null).Single();
        return stale is null ? line : line with { Stale = stale };
    }

    private sealed record Page(RgbaImageRenderer Renderer, FlightsView<RgbaImage> View, FlightsScreen Screen, List<FlightAction> Sent, float Width, float Height) : IDisposable
    {
        public void Dispose() => Renderer.Dispose();

        public List<ClickableRegion> Regions()
        {
            View.Render(Screen, new RectF32(0, 0, Width, Height));
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            return regions;
        }

        public void Click(string action) =>
            Regions().First(r => r.Result is HitResult.ButtonHit b && b.Action == action).OnClick.ShouldNotBeNull().Invoke(InputModifier.None);

        public bool Has(string action) => Regions().Any(r => r.Result is HitResult.ButtonHit b && b.Action == action);
    }

    private static Page Open(FlightLine line, float width = 1280, float height = 900, bool night = false, bool command = true)
    {
        var renderer = new RgbaImageRenderer((uint)width, (uint)height);
        var sent = new List<FlightAction>();
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, CanCommand = command, Night = new NightSwitch { On = night } };
        view.OnAction = a => { sent.Add(a); return Task.FromResult<string?>(null); };
        var screen = new FlightsScreen([line], "test", Now);
        view.Render(screen, new RectF32(0, 0, width, height));
        view.OpenDetail(line.Code);
        return new Page(renderer, view, screen, sent, width, height);
    }

    private static string Toggle => PriorityPicker<RgbaImage>.ToggleHit("flight", "PIL1491");

    private static string Pick(IssuePriority? level) => PriorityPicker<RgbaImage>.PickHit("flight", "PIL1491", level);

    private static List<(string Text, RectF32 Bounds)> Texts(Page page)
    {
        var arranged = Layout.Engine.Arrange(page.View.Tree(page.Screen), new Rect<float>(0, 0, page.Width, page.Height), new PixelMeasureContext<RgbaImage>(page.Renderer, SessionsCapture.FontPath, 1f));
        return [.. arranged
            .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
            .Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height)))];
    }

    [Fact]
    public void FlightActionYieldsNoPerLevelButtonsAndTheChoicesAreMarkedForTheMenu()
    {
        var line = Line(Flight(IssuePriority.High));
        FlightAction.For(line).ShouldNotContain(a => a.Verb == Verbs.FlightPriority);

        var choices = FlightAction.PriorityChoices(line);
        choices.Select(c => c.Action.Args[0]).ShouldBe(["urgent", "high", "medium", "low", "none"]);
        choices.ShouldAllBe(c => c.Action.Target == "flight/PIL1491" && c.Action.Verb == Verbs.FlightPriority);
        choices.Select(c => c.Action.Key).Distinct().Count().ShouldBe(5);
        FlightAction.PriorityChoices(Line(Flight(null, field: false))).ShouldBeEmpty();
    }

    [Fact]
    public void ThePillShowsOnlyWhereTheRepoHasTheFieldAndReadsTheRowsLevel()
    {
        using var withLevel = Open(Line(Flight(IssuePriority.High)));
        Texts(withLevel).Select(t => t.Text).ShouldContain("Priority: High ▾");
        withLevel.Has(Toggle).ShouldBeTrue();

        using var none = Open(Line(Flight(null)));
        Texts(none).Select(t => t.Text).ShouldContain("Priority…");

        using var without = Open(Line(Flight(null, field: false)));
        without.Has(Toggle).ShouldBeFalse();
        Texts(without).ShouldNotContain(t => t.Text.StartsWith("Priority", StringComparison.Ordinal));

        using var watching = Open(Line(Flight(IssuePriority.High)), command: false);
        watching.Has(Toggle).ShouldBeFalse();
    }

    [Fact]
    public void ClickingThePillOpensTheFiveChoicesAndAPickSendsFlightPriorityToTheFlight()
    {
        using var page = Open(Line(Flight(IssuePriority.High)));
        page.Click(Toggle);

        var open = Texts(page).Select(t => t.Text).ToList();
        open.ShouldContain("Priority: High ▴");
        // The current level is marked as well as lit.
        new[] { "Urgent", "✓ High", "Medium", "Low", PriorityPicker<RgbaImage>.NoPriorityLabel }.ShouldAllBe(label => open.Contains(label));

        page.Click(Pick(IssuePriority.Low));
        page.Sent.Single().ShouldSatisfyAllConditions(
            a => a.Verb.ShouldBe(Verbs.FlightPriority),
            a => a.Target.ShouldBe("flight/PIL1491"),
            a => a.Args.ShouldBe(["low"]));
        // The pick closes the list; the pill goes on reading the node's answer, not the click.
        Texts(page).Select(t => t.Text).ShouldContain("Priority: High ▾");

        page.Sent.Clear();
        page.Click(Toggle);
        page.Click(Pick(null));
        page.Sent.Single().Args.ShouldBe(["none"]);
    }

    [Fact]
    public async Task WhileThePickIsWithTheNodeThePillReadsBusyAndTakesNoSecondPress()
    {
        var line = Line(Flight(IssuePriority.High));
        using var page = Open(line);
        var release = new TaskCompletionSource<string?>();
        var calls = 0;
        page.View.OnAction = _ => { calls++; return release.Task; };
        var choice = FlightAction.PriorityChoices(line).First(c => c.Level == IssuePriority.Urgent).Action;

        var first = page.View.RunPriority(choice, "PIL1491", IssuePriority.Urgent);
        _ = page.View.RunPriority(choice, "PIL1491", IssuePriority.Urgent);
        calls.ShouldBe(1);
        Texts(page).Select(t => t.Text).ShouldContain(PriorityPicker<RgbaImage>.BusyLabel);
        page.Has(Toggle).ShouldBeFalse();

        release.SetResult(null);
        await first;
        Texts(page).Select(t => t.Text).ShouldContain("Priority: High ▾");
    }

    [Fact]
    public void AStaleFlightsPillIsDeadWithTheReason()
    {
        var line = Line(Flight(IssuePriority.High), stale: "DE1");
        using var page = Open(line);
        page.Has(Toggle).ShouldBeFalse();
        var arranged = Layout.Engine.Arrange(page.View.Tree(page.Screen), new Rect<float>(0, 0, page.Width, page.Height), new PixelMeasureContext<RgbaImage>(page.Renderer, SessionsCapture.FontPath, 1f));
        var why = FlightsView<RgbaImage>.StaleWhy(line);
        why.ShouldContain("DE1");
        // The pill's own node, not any dead button of the page (Hold and Plan it carry the same reason): it reads the level, has no hit and says why.
        // The pill is the library's disabled button: a row holding the word, its reason the tooltip. Since DIR.Lib 11.134 the word sits in a
        // one-line Wrap inside that row (it ends in an ellipsis when the room is short), so the row holds it directly or through the Wrap.
        static bool IsWord(Layout.Node c) => c is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Priority: High ▾" } };
        var pill = arranged.Single(a => a.Node is Layout.Node.Stack st && st.Children.Any(c => IsWord(c) || c is Layout.Node.Wrap w && w.Children.Any(IsWord)));
        pill.Node.IsDisabled.ShouldBeTrue();
        pill.Node.Tooltip.ShouldBe(why);
    }

    [Fact]
    public async Task ARefusedPickShowsTheNodesWordsUnderThePill()
    {
        var line = Line(Flight(IssuePriority.High));
        using var page = Open(line);
        page.View.OnAction = _ => Task.FromResult<string?>("the repo dropped its zqxprioritygone field");
        await page.View.RunPriority(FlightAction.PriorityChoices(line).First(c => c.Level == IssuePriority.Low).Action, "PIL1491", IssuePriority.Low);

        // The refusal is wrapped prose, a text leaf per word: its one unusual word is found alone.
        var texts = Texts(page);
        var refusal = texts.First(t => t.Text.Contains("zqxprioritygone", StringComparison.Ordinal)).Bounds;
        var pill = texts.First(t => t.Text == "Priority: High ▾").Bounds;
        refusal.Y.ShouldBeGreaterThan(pill.Y + pill.Height - 0.5f);
    }

    [Fact]
    public void PickingTheCurrentLevelSendsNothingAndClosesTheList()
    {
        using var page = Open(Line(Flight(IssuePriority.High)));
        page.Click(Toggle);
        page.Click(Pick(IssuePriority.High));
        page.Sent.ShouldBeEmpty();
        page.Has(Pick(IssuePriority.Low)).ShouldBeFalse();
    }

    [Fact]
    public void ALandedOrOwnerHeldFlightHasNoPriorityChoicesOnThePageOrInTheMenu()
    {
        var landed = Line(Flight(IssuePriority.High) with { State = FlightState.Landed });
        var held = Line(Flight(IssuePriority.High) with { OnHold = new FlightOnHold { Reason = "waiting on the owner", Since = Live.At, By = "owner" } });
        foreach (var line in new[] { landed, held })
        {
            FlightAction.PriorityChoices(line).ShouldBeEmpty();
            using var page = Open(line);
            page.Has(Toggle).ShouldBeFalse();
            page.View.OpenMenu(line, 0, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
            page.View.MenuItems.Select(i => i.Label).ShouldNotContain(l => l.StartsWith("Priority", StringComparison.Ordinal) || l == PriorityPicker<RgbaImage>.NoPriorityLabel);
        }
    }

    [Fact]
    public void TheRowMenuListsEachLevelWithTheCurrentOneMarkedAndNoPriorityColonEntries()
    {
        var line = Line(Flight(IssuePriority.Medium));
        using var page = Open(line);
        page.View.OpenMenu(line, 0, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
        var labels = page.View.MenuItems.Select(i => i.Label).ToList();
        labels.ShouldNotContain(l => l.StartsWith("Priority: ", StringComparison.Ordinal));
        labels.ShouldContain("Priority Urgent");
        labels.ShouldContain("Priority Medium (current)");
        labels.ShouldContain(PriorityPicker<RgbaImage>.NoPriorityLabel);
        labels.Count(l => l.Contains("(current)", StringComparison.Ordinal)).ShouldBe(1);

        // The current entry is dead and says why; another level's entry sends flight-priority to the flight.
        var current = page.View.MenuItems.Single(i => i.Label == "Priority Medium (current)");
        current.IsEnabled.ShouldBeFalse();
        current.Tooltip.ShouldBe("the flight's priority now");
        page.View.MenuItems.Single(i => i.Label == "Priority Urgent").OnChoose.ShouldNotBeNull()();
        page.Sent.Single().ShouldSatisfyAllConditions(
            a => a.Verb.ShouldBe(Verbs.FlightPriority),
            a => a.Target.ShouldBe("flight/PIL1491"),
            a => a.Args.ShouldBe(["urgent"]));
    }

    [Fact]
    public void AStaleFlightsMenuEntriesAreDeadWithTheReason()
    {
        var line = Line(Flight(IssuePriority.Medium), stale: "DE1");
        using var page = Open(line);
        page.View.OpenMenu(line, 0, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
        var levels = page.View.MenuItems.Where(i => i.Label.StartsWith("Priority ", StringComparison.Ordinal) || i.Label == PriorityPicker<RgbaImage>.NoPriorityLabel).ToList();
        levels.Count.ShouldBe(5);
        levels.ShouldAllBe(i => !i.IsEnabled && i.Tooltip == FlightsView<RgbaImage>.StaleWhy(line));
    }

    [Theory]
    [InlineData(600, false, false)]
    [InlineData(600, true, true)]
    [InlineData(1900, false, true)]
    [InlineData(1900, true, false)]
    public void ThePageDrawsWithNoTextOverTextAndThePillSharesTheActionRowsHeightAndMiddle(int width, bool night, bool open)
    {
        using var page = Open(Line(Flight(IssuePriority.High)), width, 900, night);
        if (open)
        {
            page.Click(Toggle);
        }
        var arranged = Layout.Engine.Arrange(page.View.Tree(page.Screen), new Rect<float>(0, 0, width, 900), new PixelMeasureContext<RgbaImage>(page.Renderer, SessionsCapture.FontPath, 1f));
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty($"at {width} wide");

        // Pills on one flow line share a height and a middle: the priority pill against the Hold button beside it.
        var texts = Texts(page);
        var pill = texts.First(t => t.Text.StartsWith("Priority: High", StringComparison.Ordinal)).Bounds;
        var hold = texts.First(t => t.Text == "Hold").Bounds;
        pill.Height.ShouldBe(hold.Height, 0.5f);
        if (Math.Abs((pill.Y + pill.Height / 2) - (hold.Y + hold.Height / 2)) < pill.Height)
        {
            (pill.Y + pill.Height / 2).ShouldBe(hold.Y + hold.Height / 2, 0.5f);
        }

        page.Regions();
        // Light and dark, closed and open: the frame is kept where PILOT_TEST_CAPTURE names a folder, or in a job's artifacts (outside the plane).
        var folder = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? capture
            : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? Path.Combine(artifacts, "flight-priority") : null;
        if (folder is not null)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"flight-priority-{width}-{(night ? "dark" : "light")}-{(open ? "open" : "closed")}.png"),
                PngWriter.Encode(page.Renderer.Surface.Pixels, width, 900));
        }
    }
}
