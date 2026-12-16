using DIR.Lib;
using Layout = DIR.Lib.Layout;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The Flights page lists the PR review and review-fix rounds the node runs outside a flight (pilot #1007).</summary>
public sealed class FlightsPrRoundTests
{
    private const string Fixer = "de1-fix-pilot-1000";

    private static PrReviewRow Review(PrReviewState state = PrReviewState.Reviewed, string? fixer = Fixer, int? round = 4, DateTimeOffset? closed = null) => new()
    {
        Repo = "SharpAstro/pilot",
        Number = 1000,
        Title = "A PR the node keeps fixing until the reviewer is content with it",
        Url = "https://github.com/SharpAstro/pilot/pull/1000",
        Base = "main",
        Head = "abc123",
        ClonePath = "/r/pilot",
        Worktree = "/r/pilot/.claude/worktrees/review-pilot-1000",
        Reviewer = "de1-review-pilot-1000",
        State = state,
        Fixer = fixer,
        FixRound = round,
        StartedAt = Live.At,
        ClosedAt = closed,
    };

    private static FlightsScreen Screen(PrReviewRow[] reviews, params SessionRow[] sessions) =>
        new(FlightLine.Build([], sessions, Live.At), "test", Live.At) { Rounds = PrRoundLine.Build(reviews, sessions) };

    private static (string Text, int Faults) Render(FlightsViewMode mode, FlightsScreen screen, float width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = mode };
        var arranged = Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        return (ArrangedText.Concat(arranged), TextOverlap.Faults(arranged).Count());
    }

    [Theory]
    [InlineData(nameof(FlightsViewMode.List), 1280f)]
    [InlineData(nameof(FlightsViewMode.Grid), 1280f)]
    [InlineData(nameof(FlightsViewMode.Canvas), 1280f)]
    [InlineData(nameof(FlightsViewMode.List), 700f)]
    [InlineData(nameof(FlightsViewMode.Canvas), 700f)]
    public void ARoundWithNoFlightShowsItsPrItsRoundItsSessionAndItsState(string modeName, float width)
    {
        var screen = Screen([Review()], Live.Row("s1", Fixer, SessionState.Working));

        var mode = Enum.Parse<FlightsViewMode>(modeName);
        var (text, faults) = Render(mode, screen, width);

        text.ShouldContain("pilot#1000");
        text.ShouldContain("round 4");
        text.ShouldContain(Fixer);
        text.ShouldContain("fixing · working");
        text.ShouldNotContain("No flights yet");
        faults.ShouldBe(0, $"{mode} at {width}");
    }

    [Fact]
    public void TheHeaderCountNamesTheRoundApartFromTheFlights()
    {
        var screen = Screen([Review()], Live.Row("s1", Fixer, SessionState.Working));

        screen.Counts.ShouldBe("0 flights · 0 flying · 1 fix round");
    }

    [Fact]
    public void ARoundBesideFlightsIsDrawnUnderThemInEveryView()
    {
        var flight = new FlightRow
        {
            Code = "A", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1, Title = "A flight", Branch = "flight/a", Worktree = "/r/pilot/.claude/worktrees/a",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = Live.At,
        };
        var sessions = new[] { Live.Row("s1", Fixer, SessionState.Waiting) };
        var screen = new FlightsScreen(FlightLine.Build([flight], sessions, Live.At), "test", Live.At) { Rounds = PrRoundLine.Build([Review()], sessions) };

        screen.Counts.ShouldBe("1 flight · 1 flying · 1 fix round");
        foreach (var mode in new[] { FlightsViewMode.List, FlightsViewMode.Grid, FlightsViewMode.Canvas })
        {
            var (text, faults) = Render(mode, screen, 1280f);
            text.ShouldContain("round 4");
            text.ShouldContain("fixing · waiting");
            faults.ShouldBe(0, mode.ToString());
        }
    }

    [Fact]
    public void AClosedReviewWhoseFixerSessionEndedShowsNoRow()
    {
        var screen = Screen([Review(PrReviewState.Closed, closed: Live.At)], Live.Row("s1", Fixer, SessionState.Ended));

        screen.Rounds.ShouldBeEmpty();
        var (text, _) = Render(FlightsViewMode.List, screen, 1280f);
        text.ShouldNotContain("round 4");
        text.ShouldContain("No flights yet");
    }

    /// <summary>The band follows the fixer's session: an approved, closed review ends its round once the node ends the idle fixer (pilot #1327).</summary>
    [Fact]
    public void AnApprovedClosedReviewLeavesTheBandWhenItsFixerEndsButNotWhileItIsIdle()
    {
        var approved = Review(PrReviewState.Closed, closed: Live.At) with { Verdict = "approve" };

        Screen([approved], Live.Row("s1", Fixer, SessionState.Ended)).Rounds.ShouldBeEmpty();
        Screen([approved], Live.Row("s1", Fixer, SessionState.Idle)).Rounds.Single().State.ShouldBe("fixing · idle");
    }

    [Fact]
    public void AReviewUnderwayIsAReviewingRowNamingItsReviewer()
    {
        var screen = Screen([Review(PrReviewState.Reviewing, fixer: null, round: null)], Live.Row("s2", "de1-review-pilot-1000", SessionState.Working));

        var line = screen.Rounds.Single();
        line.Round.ShouldBe("review");
        line.Session.ShouldBe("de1-review-pilot-1000");
        line.State.ShouldBe("reviewing · working");
    }

    private static SessionRow[] Rounds(bool newestFirst, SessionState last)
    {
        SessionRow[] rows =
        [
            Live.Row("r1", Fixer, SessionState.Ended) with { StartedAt = Live.At.AddHours(-4) },
            Live.Row("r2", Fixer, SessionState.Ended) with { StartedAt = Live.At.AddHours(-3) },
            Live.Row("r3", Fixer, SessionState.Ended) with { StartedAt = Live.At.AddHours(-2) },
            Live.Row("r4", Fixer, last) with { StartedAt = Live.At.AddHours(-1) },
        ];
        if (newestFirst)
        {
            Array.Reverse(rows);
        }
        return rows;
    }

    [Theory]
    [InlineData(nameof(FlightsViewMode.List), false)]
    [InlineData(nameof(FlightsViewMode.List), true)]
    [InlineData(nameof(FlightsViewMode.Grid), false)]
    [InlineData(nameof(FlightsViewMode.Grid), true)]
    [InlineData(nameof(FlightsViewMode.Canvas), false)]
    [InlineData(nameof(FlightsViewMode.Canvas), true)]
    public void ALiveRound4ShowsAFixingRowWhateverTheOrderOfTheEndedRoundsOfItsName(string modeName, bool newestFirst)
    {
        var screen = Screen([Review()], Rounds(newestFirst, SessionState.Working));

        var (text, _) = Render(Enum.Parse<FlightsViewMode>(modeName), screen, 1280f);

        screen.Rounds.Single().State.ShouldBe("fixing · working");
        text.ShouldContain("fixing · working");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhenEveryRoundOfTheNameEndedThereIsNoRow(bool newestFirst)
    {
        var screen = Screen([Review(PrReviewState.Closed, closed: Live.At)], Rounds(newestFirst, SessionState.Ended));

        screen.Rounds.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AReviewUnderwayTakesTheLiveRowOfItsReviewersNameWhateverTheOrder(bool newestFirst)
    {
        const string Reviewer = "de1-review-pilot-1000";
        SessionRow[] rows =
        [
            Live.Row("a1", Reviewer, SessionState.Idle) with { StartedAt = Live.At.AddHours(-3) },
            Live.Row("a2", Reviewer, SessionState.Ended) with { StartedAt = Live.At.AddHours(-1) },
        ];
        if (newestFirst)
        {
            Array.Reverse(rows);
        }
        var screen = Screen([Review(PrReviewState.Reviewing, fixer: null, round: null)], rows);

        screen.Rounds.Single().State.ShouldBe("reviewing · idle");
    }

    [Fact]
    public void ManyRoundsAreCappedUnderTheFlightsWithAMoreLine()
    {
        var reviews = Enumerable.Range(1, FlightsView<RgbaImage>.MaxRoundRows + 3)
            .Select(n => Review(PrReviewState.Reviewing, fixer: null, round: null) with { Number = 2000 + n })
            .ToArray();
        var screen = Screen(reviews, Live.Row("s2", "de1-review-pilot-1000", SessionState.Working));

        var (text, faults) = Render(FlightsViewMode.List, screen, 1280f);

        text.ShouldContain("pilot#2006");
        text.ShouldNotContain("pilot#2007");
        text.ShouldContain("and 3 more rounds");
        faults.ShouldBe(0);
    }

    /// <summary>One round hidden is "1 more round", not "1 more rounds" (the review of #1016).</summary>
    [Fact]
    public void OneHiddenRoundIsNamedInTheSingular()
    {
        var reviews = Enumerable.Range(1, FlightsView<RgbaImage>.MaxRoundRows + 1)
            .Select(n => Review(PrReviewState.Reviewing, fixer: null, round: null) with { Number = 2000 + n })
            .ToArray();
        var screen = Screen(reviews, Live.Row("s2", "de1-review-pilot-1000", SessionState.Working));

        var (text, _) = Render(FlightsViewMode.List, screen, 1280f);

        text.ShouldContain("and 1 more round, in pilot status");
    }

    private static readonly NodeMark De1 = new("de1", "10.0.0.7:47731", "DE1", false);
    private static readonly NodeMark Se1 = new("se1", "node.sock", "SE1", true);

    private static PrReviewRow TianwenReview(int number, string node, bool fixing) => Review(fixing ? PrReviewState.Reviewed : PrReviewState.Reviewing, fixer: fixing ? $"{node}-fix-tianwen-{number}" : null, round: fixing ? 3 : null) with
    {
        Repo = "SharpAstro/tianwen",
        Number = number,
        Title = "Plate solving keeps the last good solution while the mount slews, and says so in the sequence log instead of guessing",
        Reviewer = $"{node}-review-tianwen-{number}",
    };

    /// <summary>Four rounds with long text: a fixing and a reviewing one on DE1 (marked) and the same on this node SE1 (Here).</summary>
    private static FlightsScreen FourRounds()
    {
        var reviews = new[] { TianwenReview(2701, "de1", true), TianwenReview(2702, "de1", false), TianwenReview(2703, "se1", true), TianwenReview(2704, "se1", false) };
        var sessions = reviews.SelectMany(r => new[] { r.Fixer, r.Reviewer }).Where(n => n is not null)
            .Select((n, i) => Live.Row($"s{i}", n.ShouldNotBeNull(), i % 2 == 0 ? SessionState.Working : SessionState.Idle)).ToArray();
        var rounds = PrRoundLine.Build(reviews, sessions).Select(r => r with { Node = r.Review.Number < 2703 ? De1 : Se1 }).ToArray();
        return new FlightsScreen(FlightLine.Build([], sessions, Live.At), "test", Live.At) { Rounds = rounds };
    }

    /// <summary>With PILOT_TEST_CAPTURE set to a file, writes the band at 700 and 1600 wide, in both palettes, at rest and with the pointer on a fixing and a reviewing session cell.</summary>
    [Fact]
    public void CapturesOfTheRoundBandAtNarrowAndWideWindowsInBothPalettes()
    {
        if (Environment.GetEnvironmentVariable("PILOT_TEST_CAPTURE") is not { Length: > 0 } capture)
        {
            return;
        }
        var dir = Path.GetDirectoryName(capture) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(capture);
        var screen = FourRounds();
        foreach (var night in new[] { false, true })
        {
            foreach (var width in new[] { 700, 1600 })
            {
                foreach (var (state, target) in new[] { ("rest", null), ("fixing", "de1-fix-tianwen-2701"), ("reviewing", "de1-review-tianwen-2702") })
                {
                    using var renderer = new RgbaImageRenderer((uint)width, 500);
                    var view = new FlightsView<RgbaImage>(renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List, Night = new NightSwitch { On = night } };
                    view.OnSession = (_, _) => { };
                    view.Render(screen, new RectF32(0, 0, width, 500));
                    if (target is not null)
                    {
                        var cell = SessionCell(view, target);
                        view.Pointer = (cell.X + cell.Width / 2f, cell.Y + cell.Height / 2f);
                        view.Render(screen, new RectF32(0, 0, width, 500));
                    }
                    File.WriteAllBytes(Path.Combine(dir, $"{stem}-{(night ? "night" : "standard")}-{width}-{state}.png"), SharpAstro.Png.PngWriter.Encode(renderer.Surface.Pixels, width, 500));
                }
            }
        }
    }

    private sealed class Band : IDisposable
    {
        private readonly RgbaImageRenderer _renderer;
        public FlightsView<RgbaImage> View { get; }
        public List<(SessionRow Row, NodeMark? Node)> Sessions { get; } = [];
        public List<(string Repo, int Number)> Prs { get; } = [];
        public float Width { get; }

        public Band(FlightsScreen screen, float width, bool withPr = true)
        {
            Width = width;
            _renderer = new RgbaImageRenderer((uint)width, 500);
            View = new FlightsView<RgbaImage>(_renderer) { FontPath = SessionsCapture.FontPath, Mode = FlightsViewMode.List };
            View.OnSession = (row, node) => Sessions.Add((row, node));
            if (withPr)
            {
                View.OnPullRequest = (repo, number) => Prs.Add((repo, number));
                View.PullRequests = new PullRequestsRow
                {
                    Orgs = ["SharpAstro"],
                    ReadAt = Live.At,
                    PullRequests = [.. screen.Rounds.Select(r => new PullRequestRow { Repo = r.Review.Repo, Number = r.Review.Number, Title = "t", Url = r.Review.Url, Kind = PullRequestKind.Ready, Label = "Ready" })],
                };
            }
            View.Render(screen, new RectF32(0, 0, width, 500));
        }

        public List<ClickableRegion> Regions()
        {
            var regions = new List<ClickableRegion>();
            View.CollectPaintedRegions(regions);
            return regions;
        }

        public ClickableRegion? SessionHit(int pr) => Regions().SingleOrDefault(r => r.Result is HitResult.ButtonHit { Action: var a } && a.Contains($"#{pr}:session:", StringComparison.Ordinal));

        public ClickableRegion RowHit(int pr) => Regions().Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a.EndsWith($"#{pr}", StringComparison.Ordinal));

        // What a click at a point lands on: the last painted region holding it that is not inert chrome (a tooltip-only region, which the router looks past), as the router picks it; run, as the press would.
        public void Click(float x, float y)
        {
            var top = Regions().Where(r => !(r.Result is HitResult.ChromeHit && r.OnClick is null) && x >= r.X && x < r.X + r.Width && y >= r.Y && y < r.Y + r.Height).ToList();
            top.Count.ShouldBeGreaterThan(0);
            top[^1].Result.ShouldBeOfType<HitResult.ButtonHit>();
            top[^1].OnClick.ShouldNotBeNull().Invoke(InputModifier.None);
        }

        public void ClickMiddle(ClickableRegion r) => Click(r.X + r.Width / 2f, r.Y + r.Height / 2f);

        public void Dispose() => _renderer.Dispose();
    }

    [Theory]
    [InlineData(2701, "de1-fix-tianwen-2701", "DE1")]
    [InlineData(2702, "de1-review-tianwen-2702", "DE1")]
    [InlineData(2703, "se1-fix-tianwen-2703", "SE1")]
    [InlineData(2704, "se1-review-tianwen-2704", "SE1")]
    public void TheSessionCellOfARoundOpensItsSessionOnItsNodeAndNeverThePr(int pr, string session, string? node)
    {
        using var band = new Band(FourRounds(), 1600f);

        var hit = band.SessionHit(pr).ShouldNotBeNull();
        band.ClickMiddle(hit);

        var (row, mark) = band.Sessions.ShouldHaveSingleItem();
        row.Name.ShouldBe(session);
        (mark?.Name).ShouldBe(node);
        // The mark the row carries is passed on whole: DE1 not Here, this node SE1 Here.
        mark.ShouldNotBeNull().Here.ShouldBe(node == "SE1");
        band.Prs.ShouldBeEmpty();
    }

    [Fact]
    public void AClickOnTheRestOfTheRowStillOpensThePr()
    {
        using var band = new Band(FourRounds(), 1600f);

        var row = band.RowHit(2701);
        band.Click(row.X + row.Width / 2f, row.Y + row.Height / 2f - 8f);
        band.Click(row.X + 4f, row.Y + row.Height / 2f);

        band.Prs.ShouldBe([("SharpAstro/tianwen", 2701), ("SharpAstro/tianwen", 2701)]);
        band.Sessions.ShouldBeEmpty();
    }

    [Fact]
    public void TheLinkWorksOnARowWithNoPrLink()
    {
        using var band = new Band(FourRounds(), 1600f, withPr: false);

        band.Regions().Any(r => r.Result is HitResult.ButtonHit { Action: var a } && a.EndsWith("#2701", StringComparison.Ordinal)).ShouldBeFalse();
        band.ClickMiddle(band.SessionHit(2701).ShouldNotBeNull());

        band.Sessions.ShouldHaveSingleItem().Row.Name.ShouldBe("de1-fix-tianwen-2701");
    }

    [Fact]
    public void ARoundWhoseSessionIsNotFoundShowsTheNameAsPlainTextWithNoSessionHit()
    {
        var review = Review(PrReviewState.Reviewing, fixer: null, round: null);
        var screen = new FlightsScreen(FlightLine.Build([], [], Live.At), "test", Live.At) { Rounds = PrRoundLine.Build([review], []) };
        screen.Rounds.Single().SessionRow.ShouldBeNull();

        using var band = new Band(screen, 1280f);

        band.Regions().Any(r => r.Result is HitResult.ButtonHit { Action: var a } && a.Contains(":session:", StringComparison.Ordinal)).ShouldBeFalse();
        var (text, _) = Render(FlightsViewMode.List, screen, 1280f);
        text.ShouldContain("de1-review-pilot-1000");
    }

    [Fact]
    public void AHostWithNoOnSessionShowsTheNameAsPlainText()
    {
        var screen = FourRounds();
        using var band = new Band(screen, 1600f);
        band.View.OnSession = null;
        band.View.Render(screen, new RectF32(0, 0, 1600f, 500));

        band.Regions().Any(r => r.Result is HitResult.ButtonHit { Action: var a } && a.Contains(":session:", StringComparison.Ordinal)).ShouldBeFalse();
        ArrangedTextOf(band.View, screen, 1600f).ShouldContain("de1-fix-tianwen-2701");
    }

    [Theory]
    [InlineData(700f)]
    [InlineData(1600f)]
    public void ALongSessionNameEndsInAnEllipsisWithTheWholeNameAsTooltipAndTheButtonSitsOnTheRowMiddle(float width)
    {
        const string Long = "de1-fix-tianwen-2701-with-a-name-far-too-long-for-its-cell";
        var review = Review(PrReviewState.Reviewed, fixer: Long, round: 2);
        var sessions = new[] { Live.Row("s1", Long, SessionState.Working) };
        var screen = new FlightsScreen(FlightLine.Build([], sessions, Live.At), "test", Live.At) { Rounds = PrRoundLine.Build([review], sessions) };

        using var band = new Band(screen, width);
        var hit = band.Regions().Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a.Contains(":session:", StringComparison.Ordinal));
        var row = band.Regions().Single(r => r.Result is HitResult.ButtonHit { Action: var a } && a.EndsWith("#1000", StringComparison.Ordinal));

        hit.Tooltip.ShouldBe(Long);
        (hit.Y).ShouldBeGreaterThanOrEqualTo(row.Y);
        (hit.Y + hit.Height).ShouldBeLessThanOrEqualTo(row.Y + row.Height);
        (hit.Y + hit.Height / 2f).ShouldBe(row.Y + row.Height / 2f, 1.5f);
        row.Height.ShouldBe(28f, 0.5f);
        var (text, faults) = Render(FlightsViewMode.List, screen, width);
        faults.ShouldBe(0, $"at {width}");
        ArrangedTextOf(band.View, screen, width).Any(t => t.EndsWith("…", StringComparison.Ordinal) && Long.StartsWith(t.Substring(0, t.Length - 1), StringComparison.Ordinal)).ShouldBeTrue();
    }

    private static string[] ArrangedTextOf(FlightsView<RgbaImage> view, FlightsScreen screen, float width)
    {
        using var renderer = new RgbaImageRenderer((uint)width, 800);
        var arranged = Layout.Engine.Arrange(view.Tree(screen), new Rect<float>(0, 0, width, 800), new PixelMeasureContext<RgbaImage>(renderer, SessionsCapture.FontPath, 1f));
        return ArrangedText.Runs(arranged);
    }

    /// <summary>The painted region of a round's session cell, found by the session name it carries as its tooltip (the old text cell and the new button both do).</summary>
    private static ClickableRegion SessionCell(FlightsView<RgbaImage> view, string name)
    {
        var regions = new List<ClickableRegion>();
        view.CollectPaintedRegions(regions);
        return regions.Last(r => r.Tooltip == name);
    }
}
