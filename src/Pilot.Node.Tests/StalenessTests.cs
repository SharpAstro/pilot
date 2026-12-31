using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The pure reading of what has gone stale (pilot #736).</summary>
public class StalenessTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 5, 20, 0, 0, TimeSpan.Zero);
    private static readonly StaleBounds Bounds = new();

    private static FlightRow Flight(string code = "DIR178", TimeSpan? age = null, FlightState state = FlightState.Flying, int? pr = null, FlightHolding? holding = null, ReviewRow? review = null, string[]? connections = null, PeerConnection[]? peers = null) => new()
    {
        PeerConnections = peers ?? [],
        Code = code, Repo = "dir", RepoPath = "C:/r/dir", Issue = 178, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"C:/r/dir/.claude/worktrees/{code}",
        Base = "origin/main", State = state, CreatedAt = Now - (age ?? TimeSpan.FromHours(1)), PullRequest = pr, Holding = holding, Review = review, Connections = connections ?? [],
    };

    private static LegRow Leg(string flight, string name = "main", LegState state = LegState.Flying, LegRecheck? recheck = null, DateTimeOffset? started = null) => new()
    {
        Flight = flight, Name = name, Order = 1, Goal = "g", DoneWhen = "d", State = state, Recheck = recheck, StartedAt = started,
    };

    private static CardRow Card(string id, string subject, string kind = "x", CardBin bin = CardBin.Ring, TimeSpan? age = null, CardState state = CardState.Open) => new()
    {
        Id = id, Bin = bin, Kind = kind, Subject = subject, Title = $"title of {id}", At = Now - (age ?? TimeSpan.FromMinutes(5)), State = state,
    };

    private static JobRow Job(string id, string? flight, string? leg, JobState state, TimeSpan queuedAgo) => new()
    {
        Id = id, Command = "dotnet test", Cwd = "C:/r", Flight = flight, Leg = leg, State = state, LogPath = "l", Timeout = TimeSpan.FromHours(1),
        StartedAt = Now - queuedAgo, QueuedAt = Now - queuedAgo,
    };

    private static PullRequestsRow Prs(params PullRequestRow[] rows) => new() { PullRequests = rows, ReadAt = Now };

    private static PullRequestRow Pr(string flight, int number, TimeSpan age, PullRequestKind kind = PullRequestKind.Ready) => new()
    {
        Repo = "dir", Number = number, Title = "t", Url = "u", Kind = kind, Label = "l", Flight = flight, CreatedAt = Now - age,
    };

    private static StalenessReading Read(FlightRow[]? flights = null, LegRow[]? legs = null, CardRow[]? cards = null, JobRow[]? jobs = null, PullRequestsRow? prs = null, StaleBounds? bounds = null) =>
        Staleness.Read(flights ?? [], legs ?? [], cards ?? [], jobs ?? [], prs, Now, bounds ?? Bounds, TimeZoneInfo.Utc);

    /// <summary>A card counts for its own flight and that flight's legs, and never for one whose code only starts the same.</summary>
    [Theory]
    [InlineData("flight/DIR17", true)]
    [InlineData("flight/DIR17/main", true)]
    [InlineData("flight/DIR178", false)]
    [InlineData("flight/DIR178/main", false)]
    public void ACardIsReadForTheFlightItNamesOnly(string subject, bool counts)
    {
        var flight = Flight("DIR17", age: TimeSpan.FromHours(3));
        var answered = Card("c1", subject, bin: CardBin.ForYou, state: CardState.Closed) with { ClosedAt = Now - TimeSpan.FromMinutes(1), ClosedBy = "gui" };

        var move = Staleness.LastMove(flight, [], [answered], null, TimeZoneInfo.Utc).ShouldNotBeNull();

        move.At.ShouldBe(counts ? Now - TimeSpan.FromMinutes(1) : flight.CreatedAt);
    }

    [Fact]
    public void AFlightWaitingForThePrThatHoldsItsFixIsNoStaleFlight()
    {
        var flight = Flight(age: TimeSpan.FromHours(19)) with
        {
            PlannerAsks = new PlannerQuestion { Session = "s", Question = "PR #12", At = Now, NothingToPlan = true, FixPr = new FixPrWait { Number = 12, Since = Now } },
        };

        var reading = Read([flight]);

        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
        Staleness.WaitsOn(flight, [], [], [], null, [flight], Now).ShouldBe("PR #12 to merge, which holds its whole fix");
    }

    [Fact]
    public void AFlightOpenPastItsBoundIsStale()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(19))], [Leg("DIR178")]);
        var item = reading.Stale.ShouldHaveSingleItem();
        item.Kind.ShouldBe(StaleKind.Flight);
        item.AgeText.ShouldBe("19 h");
        item.WaitsOn.ShouldBe("leg main flying");
        item.Action.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void AFlightPastHalfItsBoundIsNearingNotStale()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(7))], [Leg("DIR178")]);
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldHaveSingleItem().Kind.ShouldBe(StaleKind.Flight);
    }

    [Fact]
    public void NothingFreshIsListed()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(1))], [Leg("DIR178")], [Card("c1", "flight/DIR178", age: TimeSpan.FromMinutes(10))]);
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void AFlightThatLandedIsNeverStale()
    {
        Read([Flight(age: TimeSpan.FromDays(3), state: FlightState.Landed)]).Stale.ShouldBeEmpty();
    }

    [Fact]
    public void APullRequestWithGreenCiOpenPastItsBoundIsStale()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(2), pr: 12)], [], [], [], Prs(Pr("DIR178", 12, TimeSpan.FromHours(13))));
        var item = reading.Stale.ShouldHaveSingleItem();
        item.Kind.ShouldBe(StaleKind.PullRequest);
        item.Subject.ShouldBe("DIR178 PR #12");
        item.AgeText.ShouldBe("13 h");
    }

    [Fact]
    public void APullRequestWhoseChecksFailAreNotAGreenOne()
    {
        Read([Flight(age: TimeSpan.FromHours(2), pr: 12)], [], [], [], Prs(Pr("DIR178", 12, TimeSpan.FromHours(30), PullRequestKind.ChecksFailed))).Stale.ShouldBeEmpty();
    }

    [Fact]
    public void APullRequestOpenTimeFallsBackToThePrReadyCard()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(2), pr: 12)], [], [Card("c9", "flight/DIR178", LegCommander.PrReady, CardBin.ForYou, TimeSpan.FromHours(14))], [], Prs(new PullRequestRow
        {
            Repo = "dir", Number = 12, Title = "t", Url = "u", Kind = PullRequestKind.Ready, Label = "l", Flight = "DIR178",
        }));
        reading.Stale.ShouldContain(i => i.Kind == StaleKind.PullRequest && i.AgeText == "14 h");
    }

    [Fact]
    public void ALegRecheckingPastItsBoundIsStale()
    {
        var recheck = new LegRecheck { Check = "dotnet test", Since = Now - TimeSpan.FromHours(3) };
        var reading = Read([Flight(age: TimeSpan.FromHours(4))], [Leg("DIR178", recheck: recheck)]);
        var item = reading.Stale.ShouldHaveSingleItem();
        item.Kind.ShouldBe(StaleKind.Leg);
        item.Subject.ShouldBe("DIR178/main");
        item.AgeText.ShouldBe("3 h");
    }

    [Fact]
    public void ALegPastTheGoAroundLimitIsStaleWithItsLegStaleCardsTableAsItsDetailNotInItsSummary()
    {
        var leg = Leg("DIR178", started: Now - TimeSpan.FromHours(1)) with { GoArounds = StaleLegs.MostGoArounds + 1 };
        var card = Card("c4", "flight/DIR178/main", LegWatch.LegStale, CardBin.Handled, TimeSpan.FromMinutes(5), CardState.Closed) with
        {
            Detail = "job | started | duration | result | failed\nj9 | 2026-11-05 19:10 | 4 m | failed | ParserTests.Parses (the flight's)",
        };
        var item = Read([Flight(age: TimeSpan.FromHours(2))], [leg], [card]).Stale.ShouldHaveSingleItem();
        (item.Kind, item.Subject).ShouldBe((StaleKind.LegStale, "DIR178/main"));
        StaleSection.Line(item).ShouldNotContain("rechecking", Case.Sensitive, "a leg past its go-arounds is not rechecking (#809)");
        StaleWatch.BoundKey(item.Kind).ShouldNotBe(StaleWatch.BoundKey(StaleKind.Leg), "its raise does not hold back a recheck's");
        item.Cause.ShouldContain($"go-around {StaleLegs.MostGoArounds + 1}");
        item.Cause.ShouldContain("card c4");
        item.Cause.ShouldNotContain("ParserTests", Case.Sensitive, "the cause is the flight's one-line summary; the table is its detail");
        item.Summary.ShouldNotContain("job | started");
        item.Detail.ShouldNotBeNull().ShouldContain("ParserTests.Parses (the flight's)");
        StaleSection.Line(item).ShouldContain("ParserTests.Parses (the flight's)", Case.Sensitive, "the digest and the brief still carry the table");
    }

    [Fact]
    public void ALegFlyingPastSixHoursIsStaleWithATableBuiltFromItsCheckJobsBeforeAnyCard()
    {
        var check = Job("j7", "DIR178", "main", JobState.Failed, TimeSpan.FromHours(7)) with
        {
            Kind = JobKind.Check, EndedAt = Now - TimeSpan.FromHours(7) + TimeSpan.FromMinutes(3), FirstTestFailed = "ParserTests.Parses",
        };
        var leg = Leg("DIR178", started: Now - TimeSpan.FromHours(5)) with
        {
            Rounds = [new LegRound { From = Now - TimeSpan.FromHours(8), To = Now - TimeSpan.FromHours(6) }],
        };
        var item = Read([Flight(age: TimeSpan.FromHours(8))], [leg], jobs: [check])
            .Stale.Single(i => i.Kind == StaleKind.LegStale);
        item.AgeText.ShouldBe("7 h", "two hours in an earlier round and five in this one");
        item.Cause.ShouldContain("flown 7 h 0 m in 2 rounds");
        item.Detail.ShouldNotBeNull().ShouldContain("j7");
        item.Detail.ShouldContain("ParserTests.Parses (the flight's)");
    }

    [Fact]
    public void ALegUnderBothStaleLimitsIsNotAStaleLeg()
    {
        var leg = Leg("DIR178", started: Now - TimeSpan.FromHours(5)) with { GoArounds = StaleLegs.MostGoArounds };
        Read([Flight(age: TimeSpan.FromHours(5))], [leg]).Stale.ShouldNotContain(i => i.Kind == StaleKind.LegStale);
    }

    [Fact]
    public void ARingingCardPastItsBoundIsStaleButAHandledOneIsNot()
    {
        var reading = Read(cards: [Card("c1", "flight/DIR178", age: TimeSpan.FromHours(5)), Card("c2", "node", bin: CardBin.Handled, age: TimeSpan.FromHours(9))]);
        var item = reading.Stale.ShouldHaveSingleItem();
        item.Kind.ShouldBe(StaleKind.Card);
        item.Subject.ShouldBe("c1");
        item.WaitsOn.ShouldContain("c1");
    }

    [Fact]
    public void AHoldPastItsTimeoutMoreThanOnceIsStaleAndOnceIsNearing()
    {
        var holding = new FlightHolding { Reason = "small fixes", Since = Now - TimeSpan.FromHours(2) };
        var once = Read([Flight(holding: holding)], [], [Card("h1", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromMinutes(90), state: CardState.Closed)]);
        once.Stale.ShouldBeEmpty();
        once.Nearing.ShouldHaveSingleItem().Kind.ShouldBe(StaleKind.Hold);

        var twice = Read([Flight(holding: holding)], [], [
            Card("h1", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromMinutes(90), state: CardState.Closed),
            Card("h2", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromMinutes(30), state: CardState.Closed)]);
        twice.Stale.ShouldContain(i => i.Kind == StaleKind.Hold);
    }

    private static PeerConnection Peer(TimeSpan? unreachableFor) => new()
    {
        Code = "PIL735", Node = "SE1", Since = Now - TimeSpan.FromHours(5), UnreachableSince = unreachableFor is { } f ? Now - f : null,
    };

    [Fact]
    public void AHoldOnANodeThatIsNotAKnownPeerIsNeverAnUnreachableItemHoweverOldItIs_780()
    {
        // AnswerAsync sets no UnreachableSince on a wait whose node is not a peer this one holds a grant for, so the node is not called unreachable.
        var reading = Read([Flight(state: FlightState.Held, peers: [Peer(null)])]);
        reading.Stale.ShouldNotContain(i => i.Kind == StaleKind.Unreachable);
        reading.Nearing.ShouldNotContain(i => i.Kind == StaleKind.Unreachable);
    }

    [Fact]
    public void AHoldOnAnUnreachableNodePastAnHourIsStaleNamingTheNode_753()
    {
        var reading = Read([Flight(state: FlightState.Held, peers: [Peer(TimeSpan.FromMinutes(90))])]);
        var item = reading.Stale.ShouldHaveSingleItem();
        item.Kind.ShouldBe(StaleKind.Unreachable);
        item.Cause.ShouldContain("SE1");
        item.WaitsOn.ShouldContain("PIL735 on SE1");
        item.AgeText.ShouldBe("1 h");
        item.Action.ShouldContain("mcp__pilot__flight_disconnect DIR178 PIL735");
    }

    [Fact]
    public void AHoldOnAnUnreachableNodeUnderAnHourOrOnAReachableOneIsNotStale_753()
    {
        Read([Flight(state: FlightState.Held, peers: [Peer(TimeSpan.FromMinutes(20))])]).Stale.ShouldNotContain(i => i.Kind == StaleKind.Unreachable);
        Read([Flight(state: FlightState.Held, peers: [Peer(null)])]).Stale.ShouldNotContain(i => i.Kind == StaleKind.Unreachable);
        Read([Flight(state: FlightState.Held, peers: [Peer(TimeSpan.FromMinutes(90))])], bounds: new StaleBounds { UnreachableHours = 2 }).Stale
            .ShouldNotContain(i => i.Kind == StaleKind.Unreachable);
    }

    [Fact]
    public void AHoldThatEndedIsNoLongerStaleHoweverOftenItTimedOut()
    {
        var cards = new[]
        {
            Card("h1", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromHours(5), state: CardState.Closed),
            Card("h2", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromHours(4), state: CardState.Closed),
        };
        var cleared = Read([Flight(holding: null)], [], cards);
        cleared.Stale.ShouldNotContain(i => i.Kind == StaleKind.Hold);
        cleared.Nearing.ShouldNotContain(i => i.Kind == StaleKind.Hold);

        // A new hold counts only the timeouts raised since it began.
        var again = Read([Flight(holding: new FlightHolding { Reason = "small fixes", Since = Now - TimeSpan.FromHours(1) })], [], cards);
        again.Stale.ShouldNotContain(i => i.Kind == StaleKind.Hold);
        again.Nearing.ShouldNotContain(i => i.Kind == StaleKind.Hold);
    }

    [Fact]
    public void TheBoundsComeFromTheSettings()
    {
        Read([Flight(age: TimeSpan.FromHours(7))], [Leg("DIR178")], bounds: new StaleBounds { FlightHours = 6 }).Stale.ShouldHaveSingleItem();
        NodeSettings.StaleKeys.Count.ShouldBe(6);
        new StaleBounds().Value(NodeSettings.StaleUnreachableHoursKey).ShouldBe(1);
        NodeSettings.StaleKeys.ShouldAllBe(k => NodeSettings.Keys.Contains(k));
        new StaleBounds().Value(NodeSettings.StaleFlightHoursKey).ShouldBe(12);
        new StaleBounds().Value(NodeSettings.StaleHoldsKey).ShouldBe(2);
    }

    [Fact]
    public void TheOldestComesFirst()
    {
        var reading = Read([Flight("A1", TimeSpan.FromHours(14)), Flight("B2", TimeSpan.FromHours(40)), Flight("C3", TimeSpan.FromHours(20))],
            [Leg("A1"), Leg("B2"), Leg("C3")]);
        reading.Stale.Select(i => i.Subject).ShouldBe(["B2", "C3", "A1"]);
    }

    [Fact]
    public void AQueuedRecheckJobIsNamedWithItsPlaceInTheQueue()
    {
        var recheck = new LegRecheck { Check = "dotnet test", Since = Now - TimeSpan.FromHours(3) };
        var jobs = new[]
        {
            Job("j3170", "OTH1", "x", JobState.Queued, TimeSpan.FromMinutes(50)),
            Job("j3178", "DIR178", "main", JobState.Queued, TimeSpan.FromMinutes(40)),
            Job("j3179", "OTH2", "y", JobState.Queued, TimeSpan.FromMinutes(30)),
        };
        var item = Read([Flight(age: TimeSpan.FromHours(4))], [Leg("DIR178", recheck: recheck)], jobs: jobs).Stale.Single(i => i.Kind == StaleKind.Leg);
        item.WaitsOn.ShouldBe("job j3178, 2nd in the queue");
    }

    [Fact]
    public void AFlyingLegWithARunningJobNamesTheJobAndItsReading()
    {
        var running = Job("j12", "DIR178", "main", JobState.Running, TimeSpan.FromMinutes(40)) with
        {
            Progress = new JobProgress { Done = 412, Total = 512, Unit = "frames", State = "stacking M42" },
        };
        var item = Read([Flight(age: TimeSpan.FromHours(19))], [Leg("DIR178")], jobs: [running]).Stale.ShouldHaveSingleItem();
        item.WaitsOn.ShouldBe("leg main flying, job j12 running: 412/512 frames · stacking M42");
        item.Action.ShouldContain("pilot job j12");

        var quiet = Read([Flight(age: TimeSpan.FromHours(19))], [Leg("DIR178")], jobs: [running with { Progress = null }]).Stale.ShouldHaveSingleItem();
        quiet.WaitsOn.ShouldBe("leg main flying, job j12 running");
    }

    [Fact]
    public void ARecheckingLegWithARunningJobNamesItsReading()
    {
        var recheck = new LegRecheck { Check = "dotnet test", Since = Now - TimeSpan.FromHours(3) };
        var running = Job("j12", "DIR178", "main", JobState.Running, TimeSpan.FromMinutes(40)) with { Progress = new JobProgress { Done = 57, Total = 100, Unit = JobProgress.PercentUnit } };
        var item = Read([Flight(age: TimeSpan.FromHours(4))], [Leg("DIR178", recheck: recheck)], jobs: [running]).Stale.Single(i => i.Kind == StaleKind.Leg);
        item.WaitsOn.ShouldBe("job j12, running: 57%");
    }

    [Fact]
    public void ADir178LikeFlightSaysItsTimelineAndCause()
    {
        var review = new ReviewRow
        {
            State = ReviewState.Passed, Reviewer = "DE1-DIR178-review", StartedAt = Now - TimeSpan.FromHours(20), FinishedAt = Now - TimeSpan.FromHours(19),
        };
        var holding = new FlightHolding { Reason = "the watchtower is making the review's small fixes", Since = Now - TimeSpan.FromHours(18) };
        var recheck = new LegRecheck { Check = "dotnet test", Since = Now - TimeSpan.FromHours(3) };
        var cards = new[]
        {
            Card("h1", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromHours(17), state: CardState.Closed),
            Card("h2", "flight/DIR178", LegCommander.HoldingTimeoutKind, age: TimeSpan.FromHours(10), state: CardState.Closed),
        };
        var jobs = new[]
        {
            Job("j3170", "OTH1", "x", JobState.Queued, TimeSpan.FromMinutes(50)),
            Job("j3178", "DIR178", "main", JobState.Queued, TimeSpan.FromMinutes(40)),
        };
        var reading = Read([Flight(age: TimeSpan.FromHours(22), pr: 5, holding: holding, review: review)], [Leg("DIR178", recheck: recheck, started: Now - TimeSpan.FromHours(21))], cards, jobs);

        var flight = reading.Stale.Single(i => i.Kind == StaleKind.Flight);
        flight.AgeText.ShouldBe("22 h");
        flight.WaitsOn.ShouldBe("job j3178, 2nd in the queue");
        flight.Timeline.ShouldBe([
            "01:00 review passed",
            "02:00 hold began: the watchtower is making the review's small fixes",
            "03:00 holding-timeout card h1 raised, the hold passed its timeout",
            "10:00 holding-timeout card h2 raised, the hold passed its timeout",
            "17:00 leg main began rechecking `dotnet test`",
        ], "a timeline starts at the last thing that moved it, in order, with local times");
        flight.Cause.ShouldBe("open 22 h, waiting on job j3178, 2nd in the queue");
        flight.Summary.ShouldContain("open 22 h");

        var hold = reading.Stale.Single(i => i.Kind == StaleKind.Hold);
        hold.Cause.ShouldBe("its hold passed the timeout 2 times, waiting on job j3178, 2nd in the queue");
    }

    [Fact]
    public void WaitsOnNamesAReviewRoundAHoldAConnectedFlightAndARingingCard()
    {
        var reviewing = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "DE1-DIR178-review", StartedAt = Now - TimeSpan.FromHours(7) };
        Read([Flight(age: TimeSpan.FromHours(13), review: reviewing)], [Leg("DIR178", state: LegState.Done)]).Stale.Single().WaitsOn.ShouldContain("a review round");

        // A review or a hold that began within half the bound is a move: these began longer ago, so the flight is stale and says on what.
        var holding = new FlightHolding { Reason = "small fixes", Since = Now - TimeSpan.FromHours(7) };
        Read([Flight(age: TimeSpan.FromHours(13), holding: holding)]).Stale.Single().WaitsOn.ShouldContain("a hold");

        Read([Flight(age: TimeSpan.FromHours(13), state: FlightState.Held, connections: ["PIL9"])]).Stale.Single().WaitsOn.ShouldContain("never released");

        Read([Flight(age: TimeSpan.FromHours(13))], [Leg("DIR178", state: LegState.Done)], [Card("c7", "flight/DIR178", age: TimeSpan.FromMinutes(10))])
            .Stale.Single().WaitsOn.ShouldContain("a ringing card (c7");
    }

    [Fact]
    public void AFlightOpenLongButMovingIsNeitherStaleNorNearing()
    {
        // Released from a hold, a leg started 12 minutes ago: the row read "stale · no progress for 12 m" (SE1, 2026-11-09).
        var reading = Read([Flight(age: TimeSpan.FromHours(30))], [Leg("DIR178", state: LegState.Flying) with { StartedAt = Now - TimeSpan.FromMinutes(12) }]);
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();

        // Still for longer than the bound, it is stale again.
        Read([Flight(age: TimeSpan.FromHours(30))], [Leg("DIR178", state: LegState.Flying) with { StartedAt = Now - TimeSpan.FromHours(13) }]).Stale.ShouldNotBeEmpty();
    }

    [Fact]
    public void TheLastMoveIsTheLastRealEventWhateverTheFlightsAge()
    {
        var review = new ReviewRow
        {
            State = ReviewState.Passed, Reviewer = "DE1-DIR178-review", StartedAt = Now - TimeSpan.FromHours(11), FinishedAt = Now - TimeSpan.FromHours(10),
        };
        var flight = Flight(age: TimeSpan.FromHours(30), review: review);

        var last = Staleness.LastMove(flight, [Leg("DIR178", state: LegState.Done) with { StartedAt = Now - TimeSpan.FromHours(20) }], [], null, TimeZoneInfo.Utc).ShouldNotBeNull();

        last.At.ShouldBe(Now - TimeSpan.FromHours(10));
        last.Text.ShouldBe("review passed");
    }

    [Fact]
    public void ACardAnsweredByAPersonIsAMoveButOneTheNodeClosedIsNot()
    {
        var answered = Card("c1", "flight/DIR178", state: CardState.Closed) with { ClosedAt = Now - TimeSpan.FromHours(2), ClosedBy = "sebastian" };
        var swept = Card("c2", "flight/DIR178", state: CardState.Closed) with { ClosedAt = Now - TimeSpan.FromHours(1), ClosedBy = "node" };
        var flight = Flight(age: TimeSpan.FromHours(30));

        var last = Staleness.LastMove(flight, [], [answered, swept], null, TimeZoneInfo.Utc).ShouldNotBeNull();

        last.At.ShouldBe(Now - TimeSpan.FromHours(2));
        last.Text.ShouldBe("card c1 answered");
    }

    [Fact]
    public void ACardGitHubClosedIsNotAnAnswerSoItIsNotAMove()
    {
        var answered = Card("c1", "flight/DIR178", state: CardState.Closed) with { ClosedAt = Now - TimeSpan.FromHours(5), ClosedBy = "gui" };
        var closedOnGitHub = Card("c2", "flight/DIR178", state: CardState.Closed) with { ClosedAt = Now - TimeSpan.FromHours(1), ClosedBy = "github" };

        var last = Staleness.LastMove(Flight(age: TimeSpan.FromHours(30)), [], [answered, closedOnGitHub], null, TimeZoneInfo.Utc).ShouldNotBeNull();

        last.At.ShouldBe(Now - TimeSpan.FromHours(5));
        last.Text.ShouldBe("card c1 answered");
    }

    [Fact]
    public void APushAndACheckFinishingAreNotMovesBecauseALoopOfFailingChecksIsTheStaleCase()
    {
        var review = new ReviewRow { State = ReviewState.Passed, Reviewer = "r", StartedAt = Now - TimeSpan.FromHours(11), FinishedAt = Now - TimeSpan.FromHours(10) };
        var flight = Flight(age: TimeSpan.FromHours(30), review: review, pr: 12);
        // The PR was updated (a push, a comment) minutes ago and a check job for the leg ended a minute ago: neither moves the flight.
        var pr = Pr("DIR178", 12, TimeSpan.FromHours(20)) with { UpdatedAt = Now - TimeSpan.FromMinutes(3) };
        var check = Job("j1", "DIR178", "main", JobState.Succeeded, TimeSpan.FromMinutes(5)) with { Kind = JobKind.Check, EndedAt = Now - TimeSpan.FromMinutes(1) };

        var last = Staleness.LastMove(flight, [Leg("DIR178", state: LegState.Flying, started: Now - TimeSpan.FromHours(20))], [], Prs(pr), TimeZoneInfo.Utc).ShouldNotBeNull();
        var item = Read([flight], [Leg("DIR178", state: LegState.Flying, started: Now - TimeSpan.FromHours(20))], jobs: [check], prs: Prs(pr)).Stale.First(i => i.Kind == StaleKind.Flight);

        last.At.ShouldBe(Now - TimeSpan.FromHours(10));
        last.Text.ShouldBe("review passed");
        item.Idle.ShouldBe(TimeSpan.FromHours(10));
    }

    [Fact]
    public void ALandedFlightHasNoLastMove()
    {
        Staleness.LastMove(Flight(state: FlightState.Landed), [], [], null, TimeZoneInfo.Utc).ShouldBeNull();
    }

    [Fact]
    public void AStaleLineSaysHowLongTheFlightHasNotMoved()
    {
        var review = new ReviewRow
        {
            State = ReviewState.Passed, Reviewer = "DE1-DIR178-review", StartedAt = Now - TimeSpan.FromHours(11), FinishedAt = Now - TimeSpan.FromHours(10),
        };
        var item = Read([Flight(age: TimeSpan.FromHours(30), review: review)], [Leg("DIR178", state: LegState.Done)]).Stale.ShouldHaveSingleItem();

        item.Idle.ShouldBe(TimeSpan.FromHours(10));
        StaleSection.Line(item).ShouldContain("no progress for 10 h, waiting on ");
    }

    private const string Held = "waiting for the repo dotcc: DOT242 holds it (a leg is flying)";

    [Fact]
    public void AFlightWaitingItsTurnIsNeitherStaleNorNearing()
    {
        var own = Read([Flight(age: TimeSpan.FromHours(20)) with { Queued = Held }]);
        own.Stale.ShouldBeEmpty();
        own.Nearing.ShouldBeEmpty();

        var planned = Read([Flight(age: TimeSpan.FromHours(20))], [Leg("DIR178", state: LegState.Planned) with { Queued = Held }]);
        planned.Stale.ShouldBeEmpty();
        planned.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void AFlightWaitingItsTurnGetsNoPullRequestItemEither()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(2), pr: 12) with { Queued = Held }], [], [], [], Prs(Pr("DIR178", 12, TimeSpan.FromHours(13))));
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void AFlightWaitingItsTurnWaitsOnAdmissionsOwnWords()
    {
        var flight = Flight(age: TimeSpan.FromHours(20)) with { Queued = Held };
        Staleness.WaitsOn(flight, [], [], [], null, [], Now).ShouldBe("the repo dotcc: DOT242 holds it (a leg is flying)");
        Staleness.WaitsItsTurn(flight, []).ShouldBeTrue();
    }

    [Fact]
    public void AnAdmittedFlightsClockCountsFromItsAdmission()
    {
        var recent = Flight(age: TimeSpan.FromHours(20)) with { AdmittedAt = Now - TimeSpan.FromHours(3) };
        var reading = Read([recent]);
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
        Staleness.LastMove(recent, [], [], null, TimeZoneInfo.Utc).ShouldNotBeNull().At.ShouldBe(Now - TimeSpan.FromHours(3));

        var nearing = Read([Flight(age: TimeSpan.FromHours(20)) with { AdmittedAt = Now - TimeSpan.FromHours(7) }]);
        nearing.Stale.ShouldBeEmpty();
        var item = nearing.Nearing.ShouldHaveSingleItem();
        item.AgeText.ShouldBe("7 h");
        item.Cause.ShouldContain("since its turn came");
    }

    [Fact]
    public void AFlightAdmittedLongAgoWithNoMoveSinceIsStale()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(20)) with { AdmittedAt = Now - TimeSpan.FromHours(13) }]);
        reading.Stale.ShouldHaveSingleItem().Kind.ShouldBe(StaleKind.Flight);
    }

    [Fact]
    public void ALaterAdmissionWaitThatEndsRestartsTheClockAndCountsAsAMove()
    {
        // AdmittedAt is the latest admission: a first wait ended 13 h ago, a second (an Opus-cap wait mid-flight) ended 2 h ago.
        var flight = Flight(age: TimeSpan.FromHours(20)) with { AdmittedAt = Now - TimeSpan.FromHours(2) };
        var reading = Read([flight]);
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
        var move = Staleness.LastMove(flight, [], [], null, TimeZoneInfo.Utc).ShouldNotBeNull();
        move.At.ShouldBe(Now - TimeSpan.FromHours(2));
        move.Text.ShouldBe("got its turn (admission wait ended)");
    }

    [Fact]
    public void AFlightHeldOnAConnectedFlightStillInTheAirIsNeitherStaleNorNearing()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"], pr: 5), Flight("PIL9", TimeSpan.FromHours(2))],
            prs: Prs(Pr("DIR178", 5, TimeSpan.FromHours(30))));
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void AReleasedFlightsClockCountsFromItsRelease()
    {
        var recent = Flight(age: TimeSpan.FromHours(20)) with { ReleasedAt = Now - TimeSpan.FromHours(3) };
        var reading = Read([recent]);
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
        var move = Staleness.LastMove(recent, [], [], null, TimeZoneInfo.Utc).ShouldNotBeNull();
        move.At.ShouldBe(Now - TimeSpan.FromHours(3));
        move.Text.ShouldContain("released");

        var old = Read([Flight(age: TimeSpan.FromHours(20)) with { ReleasedAt = Now - TimeSpan.FromHours(13) }]);
        old.Stale.ShouldHaveSingleItem().Cause.ShouldContain("since it was released");
    }

    [Fact]
    public void AFlightHeldOnALandedOrGoneConnectionIsStaleAndSaysItWasNeverReleased()
    {
        var landed = Flight("PIL9", TimeSpan.FromHours(30), state: FlightState.Landed) with { LandedAt = Now - TimeSpan.FromHours(20) };
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"]);
        foreach (var flights in new[] { new[] { held, landed }, new[] { held } })
        {
            var item = Read(flights).Stale.ShouldHaveSingleItem();
            item.WaitsOn.ShouldContain("never released");
            item.Action.ShouldContain("mcp__pilot__flight_disconnect DIR178 PIL9");
        }
    }

    [Fact]
    public void AFlightHeldOnlyOnAPackageWaitIsStaleWithoutANeverReleasedDiagnosis()
    {
        var wait = new PackageWait { Id = "Drawboard.Core", Line = "1.2", Producer = "PIL9", Since = Now - TimeSpan.FromHours(30) };
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held) with { PackageWaits = [wait] };
        var item = Read([held]).Stale.ShouldHaveSingleItem();
        item.WaitsOn.ShouldContain("Drawboard.Core");
        item.WaitsOn.ShouldNotContain("never released");
        item.Action.ShouldNotContain("<code>");
        item.Action.ShouldNotContain("disconnect");
    }

    [Fact]
    public void AFlightHeldOnlyOnAPackageWaitKeepsThePackageWording()
    {
        var wait = new PackageWait { Id = "Drawboard.Core", Line = "1.2", Producer = "PIL9", Since = Now - TimeSpan.FromHours(30) };
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held) with { PackageWaits = [wait] };
        var item = Read([held]).Stale.ShouldHaveSingleItem();
        item.WaitsOn.ShouldBe("a package (Drawboard.Core 1.2 on nuget.org) to be listed on nuget.org");
        item.Action.ShouldContain("wait for the package to be published");
    }

    [Fact]
    public void AHeldFlightWithNoConnectionAndNoPackageWaitIsNotCalledAPackageOrAConnectedFlight()
    {
        var item = Read([Flight(age: TimeSpan.FromHours(30), state: FlightState.Held)]).Stale.ShouldHaveSingleItem();
        item.WaitsOn.ShouldNotContain("package");
        item.WaitsOn.ShouldNotContain("connected flight");
        item.WaitsOn.ShouldNotContain("never released");
    }

    [Fact]
    public void ANeverReleasedHoldNamesEveryConnectionAndSaysWhichHasNoRow()
    {
        var landed = Flight("PIL9", TimeSpan.FromHours(30), state: FlightState.Landed) with { LandedAt = Now - TimeSpan.FromHours(20) };
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9", "PIL8"]);
        var item = Read([held, landed]).Stale.ShouldHaveSingleItem();
        item.WaitsOn.ShouldContain("PIL9 landed");
        item.WaitsOn.ShouldContain("PIL8 has no row on this node");
        item.WaitsOn.ShouldNotContain("left the node");
        item.Action.ShouldContain("one disconnect per connection");
        item.Action.ShouldContain("mcp__pilot__flight_disconnect DIR178 PIL9");
        item.Action.ShouldContain("mcp__pilot__flight_disconnect DIR178 PIL8");
        // A press is its MCP tool, never a shell command the watchtower would copy (#1691).
        WatchtowerBriefTests.ShellPressesIn(item.Action).ShouldBeEmpty();
    }

    // ---- a connected flight that has only just landed: the release is on its way (#2135) ----

    private static FlightRow Landed(string code, TimeSpan ago) =>
        Flight(code, TimeSpan.FromHours(30), state: FlightState.Landed) with { LandedAt = Now - ago };

    private static readonly TimeSpan JustNow = TimeSpan.FromSeconds(10);

    [Fact]
    public void AFlightHeldOnAFlightThatJustLandedIsNeitherStaleNorNearingAndNorIsItsGreenPr()
    {
        var reading = Read([Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"], pr: 5), Landed("PIL9", JustNow)],
            prs: Prs(Pr("DIR178", 5, TimeSpan.FromHours(30))));
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void AFlightStillHeldWhenTheReleaseGraceIsOverIsStaleAndSaysItWasNeverReleased()
    {
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"]);
        var item = Read([held, Landed("PIL9", Staleness.ReleaseGrace)]).Stale.ShouldHaveSingleItem();
        item.WaitsOn.ShouldContain("never released");
        item.Action.ShouldContain("mcp__pilot__flight_disconnect DIR178 PIL9");
    }

    [Fact]
    public void OfSeveralLandedConnectionsTheLatestLandingCounts()
    {
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9", "PIL8", "PIL7"]);
        var early = Landed("PIL9", TimeSpan.FromHours(20));

        Read([held, early, Landed("PIL8", JustNow)]).Stale.ShouldBeEmpty();
        Read([held, early, Landed("PIL8", Staleness.ReleaseGrace + JustNow)]).Stale.ShouldHaveSingleItem().WaitsOn.ShouldContain("never released");
    }

    [Fact]
    public void TheReleaseGraceIsLongerThanThePeerWatchsInterval()
    {
        Staleness.ReleaseGrace.ShouldBeGreaterThan(PeerConnectionWatch.DefaultInterval);
    }

    [Fact]
    public void TheReleaseGraceCountsOnlyTimeTheMachineWasAwake()
    {
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"]);
        var reading = ReadSlept([held, Landed("PIL9", TimeSpan.FromHours(1))], [], Slept(TimeSpan.FromHours(1) - JustNow, TimeSpan.FromHours(1) - JustNow));
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void AConnectionThatMovedToAnotherNodeGetsNoReleaseGrace()
    {
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"]);
        var moved = Landed("PIL9", JustNow) with { MovedTo = new FlightMovedTo { To = "SE1", At = Now - JustNow } };
        Read([held, moved]).Stale.ShouldHaveSingleItem();
    }

    [Fact]
    public void AFlightWhoseConnectedFlightJustLandedIsSaidToBeReleasedWithNothingToPress()
    {
        var held = Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, connections: ["PIL9"]);
        var waits = Staleness.WaitsOn(held, [], [], [], null, [held, Landed("PIL9", JustNow)], Now);
        waits.ShouldContain("has just landed");
        waits.ShouldContain("being released");
        waits.ShouldNotContain("never released");
        waits.ShouldNotContain("disconnect");
    }

    [Fact]
    public void AFlightHeldOnAnUnreachablePeerStillGetsTheUnreachableItem()
    {
        var peer = new PeerConnection { Code = "DE1-1", Node = "DE1", UnreachableSince = Now - TimeSpan.FromHours(30), Since = Now - TimeSpan.FromHours(40) };
        var reading = Read([Flight(age: TimeSpan.FromHours(30), state: FlightState.Held, peers: [peer])]);
        reading.Stale.ShouldContain(i => i.Kind == StaleKind.Unreachable);
        reading.Stale.ShouldNotContain(i => i.Kind == StaleKind.Flight);
    }

    // ---- the machine's sleep is not a leg gone stale (#1889) ----

    private static SleptSpan[] Slept(TimeSpan before, TimeSpan length) => [new SleptSpan(Now - before, Now - before + length)];

    private StalenessReading ReadSlept(FlightRow[] flights, LegRow[] legs, SleptSpan[] slept) =>
        Staleness.Read(flights, legs, [], [], null, Now, Bounds, TimeZoneInfo.Utc, slept);

    [Fact]
    public void ALegRecheckingTwoHoursFiveOfWhichTwoHoursSleptIsNeitherStaleNorNearing()
    {
        var recheck = new LegRecheck { Check = "dotnet test", Since = Now - TimeSpan.FromMinutes(125) };
        var reading = ReadSlept([Flight(age: TimeSpan.FromMinutes(130))], [Leg("DIR178", recheck: recheck)], Slept(TimeSpan.FromMinutes(120), TimeSpan.FromHours(2)));
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }

    [Fact]
    public void ALegRecheckingPastItsBoundAwakeIsStaleAndItsTextNamesTheSleptPart()
    {
        var awake = TimeSpan.FromHours(Bounds.RecheckHours) + TimeSpan.FromMinutes(30);
        var recheck = new LegRecheck { Check = "dotnet test", Since = Now - awake - TimeSpan.FromHours(2) };
        var reading = ReadSlept([Flight(age: awake + TimeSpan.FromHours(3))], [Leg("DIR178", recheck: recheck)], Slept(awake + TimeSpan.FromHours(1), TimeSpan.FromHours(2)));
        var item = reading.Stale.Single(i => i.Kind == StaleKind.Leg);
        item.AgeText.ShouldEndWith("(slept 2 h)");
        item.Cause.ShouldContain("(slept 2 h)");
        item.Age.ShouldBe(awake);
    }

    [Fact]
    public void AFlightIdleAcrossASleepIsNotNearingAndItsIdleIsAwakeTime()
    {
        var open = TimeSpan.FromHours(Bounds.FlightHours) + TimeSpan.FromHours(1);
        var reading = ReadSlept([Flight(age: open)], [Leg("DIR178")], Slept(open - TimeSpan.FromHours(1), open - TimeSpan.FromHours(2)));
        reading.Stale.ShouldBeEmpty();
        reading.Nearing.ShouldBeEmpty();
    }
}
