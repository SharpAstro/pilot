using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using SharpAstro.Png;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The flight page's Wait for... (PIL1853): offered at the gate and on layover only, a search over the flights it may wait for (one tested
/// function over the page's lines), a pick sending connect to the flight's own node, the node's refusal in words under the buttons, the row
/// menu's entry opening the page with the box open, and CPU captures narrow and wide, light and dark, with no text over text.
/// </summary>
public sealed class WaitForPickerTests
{
    private static readonly DateTimeOffset Now = Live.At.AddHours(2);
    private static readonly NodeMark Here = new("here:1", "here:1", "SE1", true);
    private static readonly NodeMark Peer = new("de1:1", "de1:1", "DE1", false);

    private static FlightRow Row(string code, string repo = "pilot", string? title = null, int age = 0, string[]? waits = null, PeerConnection[]? peers = null, FlightState state = FlightState.Flying) => new()
    {
        Code = code, Repo = repo, RepoPath = $"/r/{repo}", Issue = int.Parse(new string([.. code.Where(char.IsDigit)])),
        Title = title ?? $"Title of {code}", Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"/w/{code}", Base = "origin/main", State = state,
        CreatedAt = Live.At.AddMinutes(age), Connections = waits ?? [], PeerConnections = peers ?? [],
    };

    private static FlightLine Line(FlightRow row, FlightPlace place = FlightPlace.AtTheGate, NodeMark? node = null, string? stale = null)
    {
        var line = FlightLine.Build([row], [], Now, []).Single() with { Place = place, State = FlightPlaces.Word(place), Node = node };
        return stale is null ? line : line with { Stale = stale };
    }

    private static string[] Codes(IEnumerable<FlightLine> lines) => [.. lines.Select(l => l.Code)];

    [Theory]
    [InlineData(FlightPlace.AtTheGate, true)]
    [InlineData(FlightPlace.Layover, true)]
    [InlineData(FlightPlace.Flying, false)]
    [InlineData(FlightPlace.InReview, false)]
    [InlineData(FlightPlace.Circling, false)]
    [InlineData(FlightPlace.OnHold, false)]
    [InlineData(FlightPlace.Landed, false)]
    [InlineData(FlightPlace.Moved, false)]
    public void ItIsOfferedAtTheGateAndOnLayoverOnly(FlightPlace place, bool offered)
    {
        WaitChoices.Offered(Line(Row("PIL1"), place)).ShouldBe(offered);
        FlightsPage.Open([Line(Row("PIL1"), place)]).Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBe(offered);
    }

    [Fact]
    public void ItIsNotOfferedForAStaleFlightAWatchOnlyOneOrAWindowThatCannotCommand()
    {
        WaitChoices.Offered(Line(Row("PIL1"), stale: "DE1")).ShouldBeFalse();
        FlightsPage.Open([Line(Row("PIL1"), stale: "DE1")]).Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBeFalse();
        FlightsPage.Open([Line(Row("PIL1"), node: Peer)], steer: false).Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBeFalse();
        FlightsPage.Open([Line(Row("PIL1"))], command: false).Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBeFalse();
        FlightsPage.Open([Line(Row("PIL1") with { OnHold = new FlightOnHold { Reason = "later", Since = Live.At, By = "owner" } })]).Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBeFalse();
    }

    [Fact]
    public void TheChoicesLeaveOutItselfLandedWaitedForAndEveryFlightThatWaitsForIt()
    {
        var me = Line(Row("PIL1", waits: ["PIL5"]));
        FlightLine[] all =
        [
            me,
            Line(Row("PIL2", waits: ["PIL1"])),
            Line(Row("PIL3", waits: ["PIL2"])),
            Line(Row("PIL4", age: 4)),
            Line(Row("PIL5", age: 5)),
            Line(Row("PIL6", age: 6, state: FlightState.Landed), FlightPlace.Landed),
            Line(Row("PIL7", age: 7), FlightPlace.Flying),
        ];
        // PIL2 waits for it, PIL3 through PIL2, PIL5 it waits for already, PIL6 has landed.
        Codes(WaitChoices.Of(me, all)).ShouldBe(["PIL7", "PIL4"]);
    }

    [Fact]
    public void AFlightOfAnotherNodeIsOfferedOnlyInTheSameRepoAndTheSameRepoComesFirstThenTheNewest()
    {
        var me = Line(Row("PIL1", age: 1), node: Here);
        FlightLine[] all =
        [
            me,
            Line(Row("TIA9", "tianwen", age: 9), node: Here),
            Line(Row("PIL3", age: 3), node: Here),
            Line(Row("PIL4", age: 4), node: Peer),
            Line(Row("TIA8", "tianwen", age: 8), node: Peer),
            Line(Row("PIL5", age: 5), node: Here),
        ];
        // TIA8 is another node's and another repo's: a peer connect cannot find it. The pilot flights come first, newest first.
        Codes(WaitChoices.Of(me, all)).ShouldBe(["PIL5", "PIL4", "PIL3", "TIA9"]);
    }

    [Fact]
    public void APeersWaitIsReadThroughItsNodeSoItCountsInTheRing()
    {
        // PIL1 is SE1's own and PIL2 on DE1 waits for it by node name: a wait back would make a ring.
        var here = Line(Row("PIL1"), node: Here);
        var peerLine = Line(Row("PIL2", peers: [new PeerConnection { Code = "PIL1", Node = "SE1", Since = Live.At }]), node: Peer);
        WaitChoices.Of(here, [here, peerLine]).ShouldBeEmpty();
    }

    [Fact]
    public void TheSearchMatchesEveryWordOfTheCodeAndTheTitleAndCapsTheList()
    {
        var all = Enumerable.Range(10, 12).Select(i => Line(Row($"PIL{i}", title: i % 2 == 0 ? $"Render planets {i}" : $"Fix the parser {i}"))).ToArray();
        WaitChoices.Match(all, "").Length.ShouldBe(12);
        Codes(WaitChoices.Match(all, "planets 12")).ShouldBe(["PIL12"]);
        Codes(WaitChoices.Match(all, "PARSER 1")).ShouldBe(["PIL11", "PIL13", "PIL15", "PIL17", "PIL19", "PIL21"]);
        WaitChoices.Match(all, "zzz").ShouldBeEmpty();
        WaitChoices.Shown.ShouldBe(8);
    }

    [Fact]
    public void TheButtonOpensTheSearchRowsPickSendsConnectToTheFlightsOwnNodeAndClosesIt()
    {
        var me = Line(Row("PIL1"), node: Peer);
        var other = Line(Row("PIL2", title: "Render the planets", age: 2), node: Peer);
        using var page = FlightsPage.Open([me, other]);
        page.Has(WaitForPicker<RgbaImage>.PickHit("PIL1", "PIL2")).ShouldBeFalse();

        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        var shown = page.Texts().Select(t => t.Text).ToList();
        shown.ShouldContain("▸ PIL2");
        shown.ShouldContain("Render the planets");

        page.Click(WaitForPicker<RgbaImage>.PickHit("PIL1", "PIL2"));
        page.Sent.Single().ShouldSatisfyAllConditions(
            a => a.Verb.ShouldBe(Verbs.Connect),
            a => a.Target.ShouldBe("flight/PIL1"),
            a => a.Args.ShouldBe(["PIL2"]),
            a => a.Node.ShouldBe(Peer));
        page.Has(WaitForPicker<RgbaImage>.PickHit("PIL1", "PIL2")).ShouldBeFalse();
    }

    [Fact]
    public void TypingNarrowsTheRowsUpAndDownMoveAndEnterPicks()
    {
        var me = Line(Row("PIL1"));
        using var page = FlightsPage.Open([me, Line(Row("PIL2", title: "Render planets", age: 2)), Line(Row("PIL3", title: "Fix parser", age: 3)), Line(Row("PIL4", title: "Render moons", age: 4))]);
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        page.Regions();
        var picker = page.View.WaitPicker;
        Codes(picker.Results).ShouldBe(["PIL4", "PIL3", "PIL2"]);
        picker.SelectedIndex.ShouldBe(0);

        picker.Filter.Text = "render";
        picker.Filter.OnTextChanged.ShouldNotBeNull()("render");
        Codes(picker.Results).ShouldBe(["PIL4", "PIL2"]);

        picker.ActiveSearch.ShouldNotBeNull().HandleNavKey(InputKey.Down).ShouldBeTrue();
        picker.SelectedIndex.ShouldBe(1);
        picker.ActiveSearch.HandleNavKey(InputKey.Up).ShouldBeTrue();
        picker.ActiveSearch.HandleNavKey(InputKey.Down).ShouldBeTrue();
        picker.Filter.OnKeyOverride.ShouldNotBeNull()(TextInputKey.Enter).ShouldBeTrue();
        page.Sent.Single().Args.ShouldBe(["PIL2"]);
        picker.ActiveSearch.ShouldBeNull();
    }

    [Fact]
    public void OpeningItForAFlightWithNothingToWaitForDropsTheRowsOfTheLastOne()
    {
        // PIL2 waits for PIL1 and PIL3 for PIL2: PIL3 may wait for PIL1, PIL1 for nothing.
        var one = Line(Row("PIL1"));
        using var page = FlightsPage.Open([one, Line(Row("PIL2", age: 2, waits: ["PIL1"])), Line(Row("PIL3", age: 3, waits: ["PIL2"]))]);
        var picker = page.View.WaitPicker;
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        page.Regions();
        picker.Results.ShouldBeEmpty();
        page.Texts().Select(t => t.Text).ShouldContain("no other flight to wait for");

        picker.Close();
        page.View.OpenDetail("PIL3");
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL3"));
        page.Regions();
        Codes(picker.Results).ShouldBe(["PIL1"]);

        picker.Close();
        page.View.OpenDetail("PIL1");
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        picker.Results.ShouldBeEmpty();
        page.Regions();
        picker.Results.ShouldBeEmpty();
        page.Texts().Select(t => t.Text).ShouldContain("no other flight to wait for");
    }

    [Fact]
    public void EscapeShutsTheBoxAndStaysOnThePage()
    {
        using var page = FlightsPage.Open([Line(Row("PIL1")), Line(Row("PIL2"))]);
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        page.View.WaitPicker.OpenFor.ShouldBe("PIL1");
        page.View.HandleInput(new InputEvent.KeyDown(InputKey.Escape, InputModifier.None)).ShouldBeTrue();
        page.View.WaitPicker.OpenFor.ShouldBeNull();
        page.View.IsDetailOpen.ShouldBeTrue();
        page.View.ActiveSearch.ShouldBeNull();
    }

    [Fact]
    public void WithNoMatchItSaysSoAndWithMoreThanEightItSaysHowManyMore()
    {
        var lines = new List<FlightLine> { Line(Row("PIL1")) };
        lines.AddRange(Enumerable.Range(20, 11).Select(i => Line(Row($"PIL{i}", age: i))));
        using var page = FlightsPage.Open(lines);
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        var picker = page.View.WaitPicker;
        page.Regions();
        picker.Results.Count.ShouldBe(8);
        picker.Matches.ShouldBe(11);
        page.Texts().Select(t => t.Text).ShouldContain(t => t.StartsWith("and 3 more match", StringComparison.Ordinal));

        picker.Filter.Text = "zzzzz";
        picker.Filter.OnTextChanged.ShouldNotBeNull()("zzzzz");
        page.Regions();
        page.Texts().Select(t => t.Text).ShouldContain(WaitForPicker<RgbaImage>.NoMatch);
    }

    [Fact]
    public async Task APickReadsAsWorkingUntilTheNodeAnswersAndARefusalShowsUnderTheButtons()
    {
        var me = Line(Row("PIL1"));
        using var page = FlightsPage.Open([me, Line(Row("PIL2", age: 2))]);
        var release = new TaskCompletionSource<string?>();
        page.View.OnAction = a => { page.Sent.Add(a); return release.Task; };
        page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        var run = page.View.RunWait(me, page.Screen.Lines[1]);
        _ = page.View.RunWait(me, page.Screen.Lines[1]);
        page.Sent.Count.ShouldBe(1);
        // Working: its button has no hit and takes no second press.
        page.Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBeFalse();

        release.SetResult("PIL2 waits for PIL1 zqxwaitring already");
        await run;
        var texts = page.Texts();
        var refusal = texts.First(t => t.Text.Contains("zqxwaitring", StringComparison.Ordinal)).Bounds;
        var button = texts.First(t => t.Text == "Hold").Bounds;
        refusal.Y.ShouldBeGreaterThan(button.Y + button.Height - 0.5f);
        page.Has(WaitForPicker<RgbaImage>.ButtonHit("PIL1")).ShouldBeTrue();
    }

    [Fact]
    public void TheRowMenuOffersWaitForWhereThePageDoesAndItOpensThePageWithTheBoxOpen()
    {
        var me = Line(Row("PIL1"));
        using var page = FlightsPage.Open([me, Line(Row("PIL2"))], openDetail: false);
        page.View.OpenMenu(me, 0, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
        var item = page.View.MenuItems.Single(i => i.Label == WaitForPicker<RgbaImage>.Label);
        item.OnChoose.ShouldNotBeNull()();
        page.View.OpenCode.ShouldBe("PIL1");
        page.View.WaitPicker.OpenFor.ShouldBe("PIL1");
        page.Regions();
        page.Has(WaitForPicker<RgbaImage>.PickHit("PIL1", "PIL2")).ShouldBeTrue();

        foreach (var place in new[] { FlightPlace.Flying, FlightPlace.InReview, FlightPlace.Circling, FlightPlace.OnHold, FlightPlace.Landed })
        {
            var other = Line(Row("PIL3"), place);
            using var p = FlightsPage.Open([other], openDetail: false);
            p.View.OpenMenu(other, 0, new PointerPress(100f, 100f, MouseButton.Right, InputModifier.None, 1));
            p.View.MenuItems.Select(i => i.Label).ShouldNotContain(WaitForPicker<RgbaImage>.Label);
        }
    }

    public enum Case
    {
        Closed,
        Open,
        ManyLong,
        NoMatch,
    }

    private static List<FlightLine> Many() =>
    [
        Line(Row("PIL1", title: "Chain flights so one starts only when the one before it has landed, whatever happens to it on the way")),
        .. Enumerable.Range(0, 14).Select(i => Line(Row($"PIL{100 + i}", title: $"A very long title number {i} that keeps going well past the end of any row a narrow window could ever give it", age: i), i % 2 == 0 ? FlightPlace.AtTheGate : FlightPlace.Layover)),
    ];

    [Theory]
    [InlineData(1280, false, Case.Closed)]
    [InlineData(1280, false, Case.Open)]
    [InlineData(1280, false, Case.ManyLong)]
    [InlineData(1280, false, Case.NoMatch)]
    [InlineData(1280, true, Case.Closed)]
    [InlineData(1280, true, Case.Open)]
    [InlineData(1280, true, Case.ManyLong)]
    [InlineData(1280, true, Case.NoMatch)]
    [InlineData(600, false, Case.Closed)]
    [InlineData(600, false, Case.Open)]
    [InlineData(600, false, Case.ManyLong)]
    [InlineData(600, false, Case.NoMatch)]
    [InlineData(600, true, Case.Closed)]
    [InlineData(600, true, Case.Open)]
    [InlineData(600, true, Case.ManyLong)]
    [InlineData(600, true, Case.NoMatch)]
    public void ThePageDrawsWithNoTextOverTextNothingCutSilentlyAndOneHeightOnTheButtonRow(int width, bool night, Case state)
    {
        var lines = state is Case.ManyLong or Case.NoMatch ? Many() : [Line(Row("PIL1")), Line(Row("PIL2", title: "Render the planets", age: 2)), Line(Row("PIL3", title: "Fix the parser", age: 3))];
        using var page = FlightsPage.Open(lines, width, 900, night);
        if (state != Case.Closed)
        {
            page.Click(WaitForPicker<RgbaImage>.ButtonHit("PIL1"));
        }
        if (state == Case.NoMatch)
        {
            page.Regions();
            page.View.WaitPicker.Filter.Text = "zqxnothing";
            page.View.WaitPicker.Filter.OnTextChanged.ShouldNotBeNull()("zqxnothing");
        }
        var arranged = page.Arrange();
        TextOverlap.Faults(arranged).Select(f => f.Line).ShouldBeEmpty($"at {width} wide, {state}");

        // One height and one middle for the buttons of the row: Wait for… against Hold.
        var texts = page.Texts();
        var wait = texts.First(t => t.Text == WaitForPicker<RgbaImage>.Label).Bounds;
        var hold = texts.First(t => t.Text == "Hold").Bounds;
        wait.Height.ShouldBe(hold.Height, 0.5f);
        if (Math.Abs((wait.Y + wait.Height / 2) - (hold.Y + hold.Height / 2)) < wait.Height)
        {
            (wait.Y + wait.Height / 2).ShouldBe(hold.Y + hold.Height / 2, 0.5f);
        }

        if (state != Case.Closed)
        {
            TheBoxStandsClearOfTheButtonsAndItsWordsOnOneMiddle(page, arranged, wait);
        }

        // Nothing is cut silently: every long title carries the whole of it on hover.
        foreach (var node in arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Where(l => l.Content is Layout.Content.Text { Value: { } v } && v.StartsWith("A very long title", StringComparison.Ordinal)))
        {
            node.Tooltip.ShouldBe(((Layout.Content.Text)node.Content).Value);
        }
        if (state == Case.NoMatch)
        {
            texts.Select(t => t.Text).ShouldContain(WaitForPicker<RgbaImage>.NoMatch);
        }
        if (state == Case.ManyLong)
        {
            texts.Select(t => t.Text).ShouldContain(t => t.Contains("type to narrow", StringComparison.Ordinal));
        }

        // The words against what they are drawn on, from the palette: 4.5 to 1 for text, on the page and on the lit and hovered rows.
        var p = night ? Palette.Night : Palette.Standard;
        var weak = new List<string>();
        // Night's reds top out near 3.5 to 1 on black: its words must reach 3 to 1 there, and the lit row's selection pair 4.5 to 1.
        var plain = night ? 3.0 : 4.5;
        foreach (var (groundName, ground) in new[] { ("ground", p.Ground), ("hover", p.RowHoverBg) })
        {
            var ink = WaitForPicker<RgbaImage>.Inks(p, false);
            foreach (var (name, color) in new[] { ("code", ink.Code), ("title", ink.Title), ("place", ink.Place) })
            {
                if (Contrast(color, ground) < plain)
                {
                    weak.Add($"{name} on {groundName}: {Contrast(color, ground):0.00}");
                }
            }
        }
        var lit = WaitForPicker<RgbaImage>.Inks(p, true);
        foreach (var (name, color) in new[] { ("code", lit.Code), ("title", lit.Title), ("place", lit.Place) })
        {
            if (Contrast(color, lit.Bg) < 4.5)
            {
                weak.Add($"{name} on the lit row: {Contrast(color, lit.Bg):0.00}");
            }
        }
        weak.ShouldBeEmpty($"night={night}");

        page.Regions();
        var folder = Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is { Length: > 0 } capture ? capture
            : Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? Path.Combine(artifacts, "wait-for") : null;
        if (folder is not null)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(Path.Combine(folder, $"wait-for-{width}-{(night ? "night" : "standard")}-{state.ToString().ToLowerInvariant()}.png"),
                PngWriter.Encode(page.Renderer.Surface.Pixels, width, 900));
        }
    }

    private static float Middle(Rect<float> r) => r.Y + r.Height / 2;

    // The box has a gap over it, and each row's words (code, title and place) are one size on the row's middle, so on one baseline.
    private static void TheBoxStandsClearOfTheButtonsAndItsWordsOnOneMiddle(FlightsPage page, System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> arranged, RectF32 button)
    {
        var box = arranged.Single(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.TextInput { State: var typed } } && ReferenceEquals(typed, page.View.WaitPicker.Filter)).Bounds;
        (box.Y - (button.Y + button.Height)).ShouldBeGreaterThanOrEqualTo(6f);
        foreach (var word in arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text { Value: "Wait for" or "Enter picks · Esc closes" } }))
        {
            Middle(word.Bounds).ShouldBe(Middle(box), 0.5f);
        }

        foreach (var choice in page.View.WaitPicker.Results)
        {
            var hit = WaitForPicker<RgbaImage>.PickHit("PIL1", choice.Code);
            var row = arranged.First(a => a.Node is Layout.Node.Stack && a.Node.Hit is HitResult.ButtonHit b && b.Action == hit).Bounds;
            row.Y.ShouldBeGreaterThanOrEqualTo(box.Y + box.Height + 6f);
            var words = arranged.Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text } && a.Bounds.Y >= row.Y - 0.5f && a.Bounds.Y < row.Y + row.Height - 0.5f && a.Bounds.Width > 0).ToList();
            words.Count.ShouldBe(3, choice.Code);
            words.Select(w => ((Layout.Content.Text)((Layout.Node.Leaf)w.Node).Content).FontSize).Distinct().Count().ShouldBe(1, choice.Code);
            words.ShouldAllBe(w => Math.Abs(Middle(w.Bounds) - Middle(row)) <= 0.5f, choice.Code);
        }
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

    private sealed record FlightsPage(RgbaImageRenderer Renderer, FlightsView<RgbaImage> View, FlightsScreen Screen, List<FlightAction> Sent, float Width, float Height) : IDisposable
    {
        public void Dispose() => Renderer.Dispose();

        public static FlightsPage Open(IReadOnlyList<FlightLine> lines, float width = 1280, float height = 900, bool night = false, bool command = true, bool steer = true, bool openDetail = true)
        {
            var renderer = new RgbaImageRenderer((uint)width, (uint)height);
            var sent = new List<FlightAction>();
            var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, CanCommand = command, CanSteer = _ => steer, Night = new NightSwitch { On = night } };
            view.OnAction = a => { sent.Add(a); return Task.FromResult<string?>(null); };
            var screen = new FlightsScreen(lines, "test", Now);
            view.Render(screen, new RectF32(0, 0, width, height));
            if (openDetail)
            {
                view.OpenDetail(lines[0].Code);
            }
            return new FlightsPage(renderer, view, screen, sent, width, height);
        }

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

        public System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<float>> Arrange() =>
            Layout.Engine.Arrange(View.Tree(Screen), new Rect<float>(0, 0, Width, Height), new PixelMeasureContext<RgbaImage>(Renderer, SessionsCapture.FontPath, 1f));

        public List<(string Text, RectF32 Bounds)> Texts() =>
            [.. Arrange()
                .Where(a => a.Node is Layout.Node.Leaf { Content: Layout.Content.Text })
                .Select(a => (((Layout.Content.Text)((Layout.Node.Leaf)a.Node).Content).Value, new RectF32(a.Bounds.X, a.Bounds.Y, a.Bounds.Width, a.Bounds.Height)))];
    }
}
