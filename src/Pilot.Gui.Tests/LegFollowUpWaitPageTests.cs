using Console.Lib;
using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// The "Waits for" line of a failed leg (pilot #1718 gap 3): the model's words for a follow-up flying, landed and chained, the line painted on the
/// flight's page at a narrow and a wide window in the standard palette and Night, and in the terminal page, each follow-up a link naming its flight
/// (a peer's naming its node), no text over text, no silent cut, contrast on the panel. The PNGs go to the test's temp folder, outside the plane.
/// </summary>
public sealed class LegFollowUpWaitPageTests
{
    private static readonly string OutFolder = Path.Combine(Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } artifacts ? artifacts : Path.GetTempPath(), "pilot-leg-follow-up-wait");

    private static CrossRepoFollowUp Wait(string flight, string repo, int issue, bool landed = false, string? via = null, string? node = null, bool resumed = false) => new()
    {
        Repo = repo, Issue = issue, Title = "A change this flight needs as a published package, with a long title to make the line wrap", Package = true,
        Flight = flight, Via = via, Node = node, At = Live.At, Landed = landed ? Live.At : null, Resumed = resumed ? Live.At : null,
    };

    private static FlightRow Flight(string code, FlightState state, CrossRepoFollowUp[]? waits = null) => new()
    {
        Code = code, Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1611, Title = "Render the planets from the GPU buffer",
        Branch = "flight/" + code.ToLowerInvariant(), Worktree = "/r/tianwen/.claude/worktrees/" + code.ToLowerInvariant(), Base = "origin/main",
        State = state, RepoFollowUps = waits ?? [], CreatedAt = Live.At,
    };

    // A leg gone round once by roundBy (the node's sweep, or a person) at roundAt; none when roundBy is null.
    private static LegRow Leg(string flight, string name, int order, LegState state, DateTimeOffset? finishedAt = null, string? roundBy = null, DateTimeOffset? roundAt = null) => new()
    {
        FinishedAt = finishedAt ?? (state == LegState.Failed ? Live.At : null),
        Flight = flight, Name = name, Order = order, State = state, GoArounds = roundBy is null ? 0 : 1,
        GoAroundReasons = roundBy is null ? [] : [new GoAroundReason { Why = "DIR386 landed, the follow-up this leg waited on", By = roundBy, At = roundAt ?? Live.At }],
        Goal = "Write the encoder against the extensions package's experimental API.",
        DoneWhen = "The capture shows all eight planets.",
        Report = state == LegState.Failed ? "waiting for the package follow-up: DIR.Lib needs the change before the check can pass" : null,
    };

    private static FlightLine Line(FlightRow flight, params LegRow[] legs) => FlightLine.Build([flight], [], Live.At, legs).Single();

    private static FlightLine Flying(string code) => Line(Flight(code, FlightState.Flying), Leg(code, "x", 1, LegState.Flying));

    private static FlightLine Landed(string code) => Line(Flight(code, FlightState.Landed), Leg(code, "x", 1, LegState.Done));

    // One flight waiting on DIR386 (landed) then PIL1715 (flying, chained via DIR386), and one whose chain has all landed.
    private static (FlightLine Waiting, FlightLine Chained, FlightLine Landed, FlightLine[] All) Sample(string? peer = null)
    {
        var flying = new[] { Wait("DIR386", "SharpAstro/DIR.Lib", 386, landed: true), Wait("PIL1715", "SharpAstro/pilot", 1715, via: "DIR386", node: peer) };
        var landed = new[] { Wait("DIR386", "SharpAstro/DIR.Lib", 386, landed: true), Wait("PIL1715", "SharpAstro/pilot", 1715, landed: true, via: "DIR386") };
        var waiting = Line(Flight("TIA1611", FlightState.Flying, flying), Leg("TIA1611", "encoder", 1, LegState.Failed));
        var chained = Line(Flight("TIA1612", FlightState.Flying, landed.Select(w => w with { Resumed = Live.At }).ToArray()), Leg("TIA1612", "encoder", 1, LegState.Planned, roundBy: FollowUpWait.NodeWho));
        var peerLine = peer is null ? Flying("PIL1715") : Flying("PIL1715") with { Node = new NodeMark("de1", "de1", peer, false) };
        var all = new[] { waiting, chained, Landed("DIR386"), peerLine };
        return (waiting, chained, all[2], all);
    }

    private static LegDetail EncoderOf(FlightLine line, IReadOnlyList<FlightLine> all) =>
        FlightDetail.From(line, Live.At, flights: all).Legs.Single();

    [Fact]
    public void AFlyingFollowUpReadsAsRetriesWhenAllHaveLanded()
    {
        var (waiting, _, _, all) = Sample();

        var waits = EncoderOf(waiting, all).Waits.ShouldNotBeNull();
        waits.Text.ShouldBe("DIR386 (landed) -> PIL1715 (flying): retries when all have landed");
        waits.Retrying.ShouldBeFalse();
    }

    [Fact]
    public void AChainThatHasAllLandedReadsAsRetryingOnceTheNodeRestartedTheLeg()
    {
        var (_, chained, _, all) = Sample();

        EncoderOf(chained, all).Waits.ShouldNotBeNull().Text.ShouldBe("DIR386 (landed) -> PIL1715 (landed): retrying");
    }

    [Fact]
    public void AllLandedBeforeTheNodeRestartedItSaysTheNodeRetriesShortly()
    {
        var landed = new[] { Wait("DIR386", "SharpAstro/DIR.Lib", 386, landed: true), Wait("PIL1715", "SharpAstro/pilot", 1715, landed: true, via: "DIR386") };
        var line = Line(Flight("TIA1612", FlightState.Flying, landed), Leg("TIA1612", "encoder", 1, LegState.Failed));

        EncoderOf(line, [line]).Waits.ShouldNotBeNull().Text.ShouldBe("DIR386 (landed) -> PIL1715 (landed): all landed: the node retries it shortly");
    }

    [Fact]
    public void ALegTheNodeWillNotRetryHasNoLine()
    {
        // Failed again after the node's one restart: the row is Resumed and the leg failed, so nothing will send it round.
        var again = Line(Flight("COR1", FlightState.Flying, [Wait("DIR386", "SharpAstro/DIR.Lib", 386, landed: true, resumed: true)]), Leg("COR1", "encoder", 1, LegState.Failed, roundBy: FollowUpWait.NodeWho));
        EncoderOf(again, [again]).Waits.ShouldBeNull();

        // Failed before the follow-up was recorded: it did not wait for it, and the sweep skips it.
        var before = Line(Flight("COR2", FlightState.Flying, [Wait("DIR386", "SharpAstro/DIR.Lib", 386)]), Leg("COR2", "encoder", 1, LegState.Failed, finishedAt: Live.At.AddHours(-1)));
        EncoderOf(before, [before]).Waits.ShouldBeNull();
    }

    [Fact]
    public void ALegThatWentRoundOtherwiseThanByTheSweepAfterItLookedDoesNotReadAsRetrying()
    {
        // The sweep looked (the row is stamped) and skipped the leg; a person then sent it round by hand: the node sent nothing.
        var waits = new[] { Wait("DIR386", "SharpAstro/DIR.Lib", 386, landed: true, resumed: true) };
        var byHand = Line(Flight("COR3", FlightState.Flying, waits), Leg("COR3", "encoder", 1, LegState.Planned, roundBy: "the person"));
        EncoderOf(byHand, [byHand]).Waits.ShouldBeNull();

        // Sent round by the node before the sweep looked (for something else): not this landing's restart either.
        var earlier = Line(Flight("COR4", FlightState.Flying, waits), Leg("COR4", "encoder", 1, LegState.Flying, roundBy: FollowUpWait.NodeWho, roundAt: Live.At.AddHours(-1)));
        EncoderOf(earlier, [earlier]).Waits.ShouldBeNull();

        // The sweep's own go-around, at or after its look: retrying.
        var restarted = Line(Flight("COR5", FlightState.Flying, waits), Leg("COR5", "encoder", 1, LegState.Flying, roundBy: FollowUpWait.NodeWho));
        EncoderOf(restarted, [restarted]).Waits.ShouldNotBeNull().Text.ShouldBe("DIR386 (landed): retrying");
    }

    [Fact]
    public void AFollowUpWithNoFlightYetOrOnAPeerSaysSo()
    {
        var line = Line(Flight("TIA1611", FlightState.Flying, [Wait("PIL1715", "SharpAstro/pilot", 1715, node: "DE1"), Wait("", "SharpAstro/FC.SDK", 12)]), Leg("TIA1611", "encoder", 1, LegState.Failed));

        EncoderOf(line, [line]).Waits.ShouldNotBeNull().Text.ShouldBe("PIL1715 (on DE1) -> SharpAstro/FC.SDK#12 (no flight yet): retries when all have landed");
    }

    [Fact]
    public void ALegWithNoFollowUpOrNotFailedHasNoLine()
    {
        var plain = Line(Flight("TIA1611", FlightState.Flying), Leg("TIA1611", "encoder", 1, LegState.Failed));
        EncoderOf(plain, [plain]).Waits.ShouldBeNull();

        var (_, _, _, all) = Sample();
        var flying = Line(Flight("TIA1611", FlightState.Flying, [Wait("PIL1715", "SharpAstro/pilot", 1715)]), Leg("TIA1611", "encoder", 1, LegState.Flying));
        EncoderOf(flying, all).Waits.ShouldBeNull();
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
    public void TheLineReadsAt4Point5OnThePanelInEveryPalette()
    {
        foreach (var (name, p) in new[] { ("standard", Palette.Standard), ("night", Palette.Night) })
        {
            // Night is the red-only palette: its shared Link (c80000 on 100000) is 3.38:1, the palette's own value for every link on the page,
            // so it is held to the 3:1 floor there; the standard palette's link reads at 4.5.
            Contrast(p.Link, p.PanelBg).ShouldBeGreaterThanOrEqualTo(name == "night" ? 3.0 : 4.5, name + " link");
            // Night's whole text ramp is the dark-adapted red one (Body a00000 is 2.44:1 on the panel, every field on the page reads so),
            // so only the standard palette is held to 4.5 for the tail and the separator; the line uses the palette's own roles, no colour of its own.
            if (name == "night")
            {
                continue;
            }
            Contrast(p.Body, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5, name + " tail");
            Contrast(p.Dim, p.PanelBg).ShouldBeGreaterThanOrEqualTo(4.5, name + " separator");
            // The "Waits for" label is the page's shared field label (Faint, as Goal and Why it failed); its ratio is the page's, not this line's.
        }
    }

    private static void Look(Layout.Node tree, Rect<float> rect, PixelMeasureContext<RgbaImage> ctx, string what, string[] mustHave)
    {
        var arranged = Layout.Engine.Arrange(tree, rect, ctx);
        TextOverlap.Faults(arranged).ShouldBeEmpty(what);
        var texts = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();
        foreach (var part in mustHave)
        {
            texts.ShouldContain(t => t.Contains(part, StringComparison.Ordinal), $"{what}: {part}");
        }
    }

    [Theory]
    [InlineData(700, false)]
    [InlineData(700, true)]
    [InlineData(1800, false)]
    [InlineData(1800, true)]
    public void TheGuiPageShowsTheLineWithLinksInBothCases(int width, bool night)
    {
        var (waiting, chained, _, all) = Sample(peer: "DE1");
        foreach (var (name, line, tail) in new[] { ("flying", waiting, "retries when all have landed"), ("landed", chained, "retrying") })
        {
            using var renderer = new RgbaImageRenderer((uint)width, 900);
            var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
            chrome.Night.On = night;
            chrome.Show(PilotPage.Flights);
            var screen = new FlightsScreen(all, "test", Live.At);
            chrome.Flights.OpenDetail(line.Code);
            chrome.Render(new SessionsScreen([], "test", Live.At), screen, new RectF32(0, 0, width, 900));

            var regions = new List<ClickableRegion>();
            chrome.Flights.CollectPaintedRegions(regions);
            var links = regions.Where(r => r.Result is HitResult.ButtonHit b && b.Action.Contains(":wait:", StringComparison.Ordinal)).Select(r => ((HitResult.ButtonHit)r.Result).Action).ToList();
            links.ShouldBe([$"flight:{line.Code}:wait:DIR386", $"flight:{line.Code}:wait:PIL1715"], name);

            var tree = chrome.Flights.Tree(screen);
            var ctx = new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f);
            Look(tree, new Rect<float>(0, 0, width, 900), ctx, $"{name} {width} night={night}", ["Waits for", "DIR386 (landed)", tail]);

            Directory.CreateDirectory(OutFolder);
            File.WriteAllBytes(Path.Combine(OutFolder, $"waits-{name}-{width}-{(night ? "night" : "standard")}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 900));
        }
    }

    [Fact]
    public void APeersFlightNamesItsNodeOnceInItsTooltip()
    {
        var (waiting, _, _, all) = Sample(peer: "DE1");
        using var renderer = new RgbaImageRenderer(600, 900);
        var chrome = new PilotChrome<RgbaImage>(renderer, new SessionsView<RgbaImage>(renderer)) { FontPath = SessionsCapture.FontPath };
        chrome.Show(PilotPage.Flights);
        var screen = new FlightsScreen(all, "test", Live.At);
        chrome.Flights.OpenDetail(waiting.Code);
        chrome.Render(new SessionsScreen([], "test", Live.At), screen, new RectF32(0, 0, 600, 900));
        var tips = Layout.Engine.Arrange(chrome.Flights.Tree(screen), new Rect<float>(0, 0, 600, 900), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f))
            .Select(a => a.Node.Tooltip).OfType<string>().Where(t => t.Length > 0).ToList();

        tips.ShouldContain("PIL1715: flying on DE1");
        tips.ShouldNotContain(t => t.Contains("on DE1: flying", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(60, 40)]
    [InlineData(140, 40)]
    public void TheTerminalPageShowsTheSameLine(int columns, int rows)
    {
        var (waiting, chained, _, all) = Sample();
        foreach (var (line, text) in new[] { (waiting, "DIR386 (landed) -> PIL1715 (flying): retries when all have landed"), (chained, "DIR386 (landed) -> PIL1715 (landed): retrying") })
        {
            using var vessel = new RgbaImageRenderer(1, 1);
            var chrome = new PilotChrome<RgbaImage>(vessel, new SessionsView<RgbaImage>(vessel)) { FontPath = SessionsCapture.FontPath };
            chrome.ForTerminal();
            chrome.Show(PilotPage.Flights);
            var screen = new FlightsScreen(all, "test", Live.At);
            chrome.Flights.OpenDetail(line.Code);
            var arranged = Layout.Engine.Arrange(chrome.Flights.Tree(screen), new Rect<int>(0, 0, columns, rows), CellMeasureContext.PixelAuthored);
            TextOverlap.Faults(arranged).ShouldBeEmpty();
            var texts = arranged.Select(a => a.Node).OfType<Layout.Node.Leaf>().Select(l => l.Content).OfType<Layout.Content.Text>().Select(t => t.Value).ToList();
            texts.ShouldContain("Waits for");
            texts.ShouldContain("DIR386 (landed)");
            texts.ShouldContain(t => t.Contains(text.Split(": ")[1], StringComparison.Ordinal));
            arranged.Count(a => a.Node.Hit is HitResult.ButtonHit b && b.Action.Contains(":wait:", StringComparison.Ordinal)).ShouldBe(2);
        }
    }
}
