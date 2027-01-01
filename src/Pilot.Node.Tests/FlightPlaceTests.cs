using Pilot.Commands;
using Pilot.Node.Flights;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#1891: where a flight is, in the owner's words. In memory, with a fixed zone and clock.</summary>
public class FlightPlaceTests
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("test", TimeSpan.FromHours(2), "test", "test");
    private static readonly DateTimeOffset Now = new(2026, 12, 16, 20, 0, 0, TimeSpan.FromHours(2));

    private static DateTimeOffset At(int hour, int minute, int day = 16) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(2));

    private static FlightRow Flight(Func<FlightRow, FlightRow>? with = null, string code = "PIL1")
    {
        var row = new FlightRow
        {
            Code = code, Repo = "pilot", RepoPath = "C:/r", Issue = 1, Branch = "flight/pil1", Worktree = "C:/r/w", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = At(8, 0),
        };
        return with is null ? row : with(row);
    }

    private static LegRow Leg(string name, int order, LegState state, Func<LegRow, LegRow>? with = null, string flight = "PIL1")
    {
        var row = new LegRow { Flight = flight, Name = name, Order = order, Goal = "g", DoneWhen = "d", State = state };
        return with is null ? row : with(row);
    }

    private static ReviewRow Review(ReviewState state, DateTimeOffset? finished = null) =>
        new() { State = state, Reviewer = "se1-pil1-review", StartedAt = At(18, 0), FinishedAt = finished };

    [Fact]
    public void AHeldFlightSaysWhyTheFlightItWaitsForIsStopped()
    {
        var held = Flight(f => f with { State = FlightState.Held, Connections = ["PIL5"] }, "PIL6");
        var onHold = Flight(f => f with { OnHold = new FlightOnHold { Reason = "wait", Since = At(9, 0), By = "seb" } }, "PIL5");
        var failing = Flight(code: "PIL5");
        var failedLeg = new[] { Leg("parser", 1, LegState.Failed, flight: "PIL5") };
        var flyingLeg = new[] { Leg("parser", 1, LegState.Flying, flight: "PIL5") };

        FlightPlaces.StateWords(held, [], [], [], Zone, Now, [held, onHold]).ShouldContain("waiting for PIL5 to land; PIL5 is on hold");
        FlightPlaces.StateWords(held, failedLeg, [], [], Zone, Now, [held, failing]).ShouldContain("waiting for PIL5 to land; PIL5: leg parser failed");
        var moving = FlightPlaces.StateWords(held, flyingLeg, [], [], Zone, Now, [held, failing]);
        moving.ShouldContain("waiting for PIL5 to land");
        moving.ShouldNotContain(";");
        FlightPlaces.StateWords(held, [], [], [], Zone, Now, [held]).ShouldNotContain(";");
        FlightPlaces.StateWords(held, [], [], [], Zone, Now).ShouldNotContain(";");
    }

    [Fact]
    public void AGoAroundThatWaitsIsSaidAsGoingRoundAgainNotAsAFailedLeg()
    {
        var held = Flight(f => f with { State = FlightState.Held, Connections = ["PIL5"] }, "PIL6");
        var waiting = Leg("parser", 1, LegState.Failed, l => l with { PendingRound = new PendingRound { Args = ["again"], Who = "cli", Since = At(9, 0) } }, "PIL6");

        var words = FlightPlaces.StateWords(held, [waiting], [], [], Zone, Now, [held]);
        words.ShouldContain("leg parser goes round again, waiting for PIL5 to land");
        words.ShouldNotContain("failed");
        FlightPhases.Of(held, [waiting]).ShouldNotBe(FlightPhase.Failed);
        FlightWaiting.LegState(waiting).ShouldBe("goes round again");
        waiting.IsFailed.ShouldBeFalse();

        var failing = Flight(code: "PIL5");
        var waitedFor = Flight(f => f with { State = FlightState.Held, Connections = ["PIL5"] }, "PIL6");
        FlightPlaces.StateWords(waitedFor, [waiting with { Flight = "PIL5" }], [], [], Zone, Now, [waitedFor, failing])
            .ShouldContain("waiting for PIL5 to land; PIL5: leg parser goes round again");
    }

    [Fact]
    public void LandedAndMovedAndOnHoldComeFirst()
    {
        var legs = new[] { Leg("a", 1, LegState.Flying) };
        FlightPlaces.Of(Flight(f => f with { State = FlightState.Landed }), legs).ShouldBe(FlightPlace.Landed);
        FlightPlaces.Of(Flight(f => f with { State = FlightState.Landed, MovedTo = new FlightMovedTo { To = "DE1", AfterLeg = "a", At = At(9, 0) } }), legs).ShouldBe(FlightPlace.Moved);
        var hold = new FlightOnHold { Reason = "wait", Since = At(9, 0), By = "seb" };
        FlightPlaces.Of(Flight(f => f with { OnHold = hold }), legs).ShouldBe(FlightPlace.OnHold);
        FlightPlaces.Of(Flight(f => f with { State = FlightState.Landed, OnHold = hold }), legs).ShouldBe(FlightPlace.Landed);
    }

    [Fact]
    public void AFlyingLegBeatsReviewAndAReviewBeatsTheLegs()
    {
        var review = Review(ReviewState.Reviewing);
        FlightPlaces.Of(Flight(f => f with { Review = review }), [Leg("a", 1, LegState.Done), Leg("b", 2, LegState.Flying)]).ShouldBe(FlightPlace.Flying);
        FlightPlaces.Of(Flight(f => f with { Review = review }), [Leg("a", 1, LegState.Done)]).ShouldBe(FlightPlace.InReview);
    }

    public static TheoryData<string, LegState[], int[], FlightPlace> ByLegs => new()
    {
        // none flown: at the gate, also with no legs at all
        { "no legs", [], [], FlightPlace.AtTheGate },
        { "one planned", [LegState.Planned], [0], FlightPlace.AtTheGate },
        { "two planned", [LegState.Planned, LegState.Planned], [0, 0], FlightPlace.AtTheGate },
        // one flown, one to fly
        { "done then planned", [LegState.Done, LegState.Planned], [0, 0], FlightPlace.Layover },
        { "failed then planned", [LegState.Failed, LegState.Planned], [0, 0], FlightPlace.Layover },
        // a failed leg is still to fly
        { "only a failed leg", [LegState.Failed], [0], FlightPlace.Layover },
        // a planned leg that has go-arounds counts as flown and is still to fly
        { "planned after a go-around", [LegState.Planned], [1], FlightPlace.Layover },
        // all done
        { "all done", [LegState.Done, LegState.Done], [0, 0], FlightPlace.Circling },
    };

    [Theory]
    [MemberData(nameof(ByLegs))]
    public void ThePlaceFollowsTheLegs(string _, LegState[] states, int[] goArounds, FlightPlace expected)
    {
        var legs = states.Select((s, i) => Leg($"leg{i + 1}", i + 1, s, l => l with { GoArounds = goArounds[i] })).ToArray();
        FlightPlaces.Of(Flight(), legs).ShouldBe(expected);
    }

    [Fact]
    public void AStartedLegCountsAsFlown()
    {
        FlightPlaces.Of(Flight(), [Leg("a", 1, LegState.Planned, l => l with { StartedAt = At(9, 0) })]).ShouldBe(FlightPlace.Layover);
    }

    [Fact]
    public void OtherFlightsLegsAreIgnored()
    {
        FlightPlaces.Of(Flight(), [Leg("a", 1, LegState.Flying, flight: "PIL2")]).ShouldBe(FlightPlace.AtTheGate);
    }

    [Fact]
    public void AGoAroundHeldByAdmissionReadsLayoverWhileAllLegsAreDone()
    {
        var flight = Flight(f => f with { Queued = "waiting for an Opus slot: 3 of 3 flying: a, b, c", QueuedSince = At(19, 55), Review = Review(ReviewState.Changes, At(19, 50)) });
        var legs = new[] { Leg("a", 1, LegState.Done, l => l with { FinishedAt = At(19, 0) }), Leg("review-notes", 2, LegState.Done, l => l with { FinishedAt = At(19, 40) }) };
        FlightPlaces.Of(flight, legs).ShouldBe(FlightPlace.Layover);
        var line = FlightPlaces.Describe(flight, legs, Zone, Now);
        line.Next.ShouldBe("review-notes");
        line.Header().ShouldBe("Layover · review-notes is next, waiting for an Opus slot, 3 of 3 in use (since 19:55)");
    }

    [Fact]
    public void AReviewWaitingForAdmissionReadsCircling()
    {
        var flight = Flight(f => f with { Queued = "waiting for a review slot: 2 of 2 reviews and fixers running: a, b", QueuedSince = At(19, 0), PullRequest = 5 });
        var legs = new[] { Leg("a", 1, LegState.Done) };
        FlightPlaces.Of(flight, legs).ShouldBe(FlightPlace.Circling);
        FlightPlaces.Describe(flight, legs, Zone, Now).Header().ShouldBe("Circling · its review is next, waiting for a review slot, 2 of 2 in use (since 19:00)");
    }

    [Fact]
    public void AHeldFlightTakesItsPlaceFromItsLegsAndSaysWhatItWaitsFor()
    {
        var flight = Flight(f => f with { State = FlightState.Held, Connections = ["PIL5"], ReleasedAt = null });
        var legs = new[] { Leg("a", 1, LegState.Planned) };
        FlightPlaces.Of(flight, legs).ShouldBe(FlightPlace.AtTheGate);
        FlightPlaces.Describe(flight, legs, Zone, Now).Header().ShouldBe("At the gate · a is next, waiting for PIL5 to land (since 08:00)");
        var peer = Flight(f => f with { State = FlightState.Held, PeerConnections = [new PeerConnection { Code = "PIL9", Node = "DE1", Since = At(9, 0) }] });
        FlightPlaces.Describe(peer, legs, Zone, Now).WaitsFor.ShouldBe("waiting for PIL9 on DE1 to land");
        var package = Flight(f => f with { State = FlightState.Held, PackageWaits = [new PackageWait { Id = "Drawboard.Core", Line = "1.2", Producer = "X1", Since = At(9, 0) }] });
        FlightPlaces.Describe(package, legs, Zone, Now).WaitsFor.ShouldBe("waiting for Drawboard.Core 1.2 on nuget.org");
    }

    [Fact]
    public void TheOwnersTableForAWaitingLayover()
    {
        var flight = Flight(f => f with { Queued = "waiting for the repo pilot: PIL1856 on SE1 holds it (a leg is flying)", QueuedSince = At(19, 55), QueuedAt = At(19, 58) });
        var legs = new[] { Leg("parser", 1, LegState.Done, l => l with { FinishedAt = At(19, 0) }), Leg("repos-page", 2, LegState.Planned) };
        var line = FlightPlaces.Describe(flight, legs, Zone, Now);
        line.Place.ShouldBe(FlightPlace.Layover);
        line.Header().ShouldBe("Layover · repos-page is next, waiting for PIL1856 on SE1 (since 19:55)");
        line.Bracketed().ShouldBe("Layover · repos-page is next, waiting for PIL1856 on SE1, since 19:55");
        line.WholeReason.ShouldBe("waiting for the repo pilot: PIL1856 on SE1 holds it (a leg is flying)");
    }

    [Fact]
    public void ALayoverSinceIsTheLastFinishedLegNotTheLastAsk()
    {
        var flight = Flight();
        var legs = new[]
        {
            Leg("a", 1, LegState.Done, l => l with { FinishedAt = At(10, 0) }),
            Leg("b", 2, LegState.Done, l => l with { FinishedAt = At(11, 30) }),
            Leg("c", 3, LegState.Planned, l => l with { Queued = "waiting for memory: 0.4 GB available, 1.0 GB needed to start a session", QueuedAt = At(19, 59) }),
        };
        var line = FlightPlaces.Describe(flight, legs, Zone, Now);
        line.Since.ShouldBe("11:30");
        line.Header().ShouldBe("Layover · c is next, waiting for memory, 0.4 of 1.0 GB (since 11:30)");
    }

    [Fact]
    public void TheDateShowsWhenNotToday()
    {
        var flight = Flight(f => f with { Queued = "waiting for the repo pilot: PIL2 holds it", QueuedSince = At(19, 55, day: 15) });
        FlightPlaces.Describe(flight, [Leg("a", 1, LegState.Planned)], Zone, Now).Since.ShouldBe("2026-12-15 19:55");
    }

    [Fact]
    public void AnOldAskAddsLastAsked()
    {
        var flight = Flight(f => f with { Queued = "waiting for the repo pilot: PIL2 holds it", QueuedSince = At(5, 40), QueuedAt = At(5, 46) });
        var line = FlightPlaces.Describe(flight, [Leg("a", 1, LegState.Planned)], Zone, Now);
        line.Header().ShouldBe("At the gate · a is next, waiting for PIL2 (since 05:40, last asked 05:46)");
        line.Bracketed().ShouldBe("At the gate · a is next, waiting for PIL2, since 05:40, last asked 05:46");
        var fresh = Flight(f => f with { Queued = "waiting for the repo pilot: PIL2 holds it", QueuedSince = At(5, 40), QueuedAt = At(19, 58) });
        FlightPlaces.Describe(fresh, [Leg("a", 1, LegState.Planned)], Zone, Now).LastAsked.ShouldBeNull();
    }

    [Fact]
    public void CirclingSinceIsHoldingThenReviewThenLastLeg()
    {
        var legs = new[] { Leg("a", 1, LegState.Done, l => l with { FinishedAt = At(10, 0) }) };
        var plain = Flight(f => f with { PullRequest = 3 });
        FlightPlaces.Describe(plain, legs, Zone, Now).Header().ShouldBe("Circling · its review is next (since 10:00)");
        var passed = Flight(f => f with { PullRequest = 3, Review = Review(ReviewState.Passed, At(12, 15)) });
        FlightPlaces.Describe(passed, legs, Zone, Now).Header().ShouldBe("Circling · its merge is next (since 12:15)");
        var holding = Flight(f => f with { PullRequest = 3, Review = Review(ReviewState.Passed, At(12, 15)), Holding = new FlightHolding { Reason = "the review notes (two small ones) are being made", Since = At(13, 0) } });
        FlightPlaces.Describe(holding, legs, Zone, Now).Header().ShouldBe("Circling · its merge is next, holding: the review notes, two small ones, are being made (since 13:00)");
        var noPr = Flight();
        FlightPlaces.Describe(noPr, legs, Zone, Now).Next.ShouldBe("its PR");
    }

    [Fact]
    public void TheGateSaysAPlannerIsWorking()
    {
        var flight = Flight();
        FlightPlaces.Describe(flight, [], Zone, Now, planning: true).Header().ShouldBe("At the gate · its plan is next, a planner is working (since 08:00)");
        FlightPlaces.Describe(flight, [], Zone, Now).Header().ShouldBe("At the gate · its plan is next (since 08:00)");
        FlightPlaces.Describe(Flight(f => f with { ReleasedAt = At(9, 30) }), [], Zone, Now).Since.ShouldBe("09:30");
    }

    [Fact]
    public void WaitsComeFromWhatTheRowAlreadySays()
    {
        var legs = new[] { Leg("a", 1, LegState.Done, l => l with { FinishedAt = At(10, 0) }), Leg("b", 2, LegState.Planned) };
        FlightPlaces.Describe(Flight(f => f with { Ci = new FlightCi { CappedWhy = "30 h used" } }), legs, Zone, Now, capCard: "c12").WaitsFor
            .ShouldBe("stopped: CI, 30 h used, card c12: pushes wait for your answer");
        FlightPlaces.Describe(Flight(f => f with { InvestigatorHold = "a red build" }), legs, Zone, Now).WaitsFor.ShouldBe("held: an investigator is looking at a red build");
        FlightPlaces.Describe(Flight(), [Leg("a", 1, LegState.Failed), Leg("b", 2, LegState.Planned)], Zone, Now).WaitsFor.ShouldBe("leg a failed");
        FlightPlaces.Describe(Flight(), [Leg("a", 1, LegState.Done), Leg("b", 2, LegState.Planned, l => l with { Hold = new PackageWait { Id = "Pkg", Line = "1.2", Wanted = "1.2.7", Producer = "X", Since = At(9, 0) } })], Zone, Now).WaitsFor
            .ShouldBe("holding: Pkg 1.2.7 not on nuget.org yet");
        var circling = new[] { Leg("a", 1, LegState.Done) };
        FlightPlaces.Describe(Flight(f => f with { PullRequest = 1, Review = Review(ReviewState.Passed) with { LabelOverride = "pilot: conflicts" } }), circling, Zone, Now).WaitsFor.ShouldBe("its PR conflicts with its base");
        FlightPlaces.Describe(Flight(f => f with { PullRequest = 1, Review = Review(ReviewState.Passed), MergeWhenGreen = ["abc", "squash"] }), circling, Zone, Now).WaitsFor.ShouldBe("waiting for its checks to pass, then the merge");
        FlightPlaces.Describe(Flight(f => f with { PullRequest = 1, Review = Review(ReviewState.Passed), MergeQueue = "in the merge queue, position 2" }), circling, Zone, Now).WaitsFor.ShouldBe("in the merge queue, position 2");
    }

    [Fact]
    public void AMovedFlightIsMovedOnTheSendersRowAndAnOrdinaryPlaceOnTheReceivers()
    {
        var sender = Flight(f => f with { State = FlightState.Landed, MovedTo = new FlightMovedTo { To = "DE1", AfterLeg = "parser", At = At(9, 0) } });
        FlightPlaces.Describe(sender, [], Zone, Now).Header().ShouldBe("Moved · moved to DE1 after leg parser (since 09:00)");
        var receiver = Flight(f => f with { MovedFrom = new FlightMoved { From = "SE1", AfterLeg = "parser", At = At(9, 0) } });
        var legs = new[] { Leg("parser", 1, LegState.Done, l => l with { FinishedAt = At(8, 30) }), Leg("page", 2, LegState.Planned) };
        FlightPlaces.Of(receiver, legs).ShouldBe(FlightPlace.Layover);
        FlightPlaces.Describe(receiver, legs, Zone, Now).Header().ShouldBe("Layover · page is next (since 08:30)");
    }

    [Fact]
    public void OnHoldSaysWhoAndWhy()
    {
        var flight = Flight(f => f with { OnHold = new FlightOnHold { Reason = "waiting for the release", Since = At(9, 0), By = "seb" } });
        FlightPlaces.Describe(flight, [], Zone, Now).Header().ShouldBe("On hold · by seb: waiting for the release (since 09:00)");
    }

    [Fact]
    public void WordsAndTooltips()
    {
        foreach (var place in Enum.GetValues<FlightPlace>())
        {
            FlightPlaces.Word(place).ShouldNotBeNullOrWhiteSpace();
            FlightPlaces.Tooltip(place).ShouldEndWith(".");
            FlightPlaces.Lower(place).ShouldBe(FlightPlaces.Word(place).ToLowerInvariant());
        }
        FlightPlaces.Word(FlightPlace.AtTheGate).ShouldBe("At the gate");
        FlightPlaces.Word(FlightPlace.InReview).ShouldBe("In review");
        FlightPlaces.Lower(FlightPlace.Flying).ShouldBe("flying");
        FlightPlaces.Lower(FlightPlace.OnHold).ShouldBe("on hold");
        FlightPlaces.Lower(FlightPlace.Landed).ShouldBe("landed");
        FlightPlaces.Lower(FlightPlace.Moved).ShouldBe("moved");
    }

    [Fact]
    public void TheCountIsByPlaceWithZerosLeftOut()
    {
        var flights = new List<FlightRow>();
        var legs = new List<LegRow>();
        void Add(string code, Func<FlightRow, FlightRow>? with, params LegRow[] own)
        {
            flights.Add(Flight(with, code));
            legs.AddRange(own.Select(l => l with { Flight = code }));
        }
        Add("F1", null, Leg("a", 1, LegState.Flying));
        Add("F2", null, Leg("a", 1, LegState.Flying));
        Add("F3", f => f with { Review = Review(ReviewState.Reviewing) }, Leg("a", 1, LegState.Done));
        Add("F4", null, Leg("a", 1, LegState.Planned));
        Add("F5", null, Leg("a", 1, LegState.Planned));
        Add("F6", null);
        Add("F7", null, Leg("a", 1, LegState.Done), Leg("b", 2, LegState.Planned));
        Add("F8", null, Leg("a", 1, LegState.Done));
        Add("F9", f => f with { OnHold = new FlightOnHold { Reason = "r", Since = At(9, 0), By = "seb" } });
        Add("F10", f => f with { State = FlightState.Landed });
        var counts = FlightPlaceCounts.Of(flights, legs);
        counts.ShouldBe(new FlightPlaceCounts(2, 1, 3, 1, 1, 1));
        counts.Text().ShouldBe("2 flying · 1 in review · 3 at the gate · 1 on layover · 1 circling · 1 on hold");
        new FlightPlaceCounts(0, 0, 2, 0, 0, 0).Text().ShouldBe("2 at the gate");
        new FlightPlaceCounts(0, 0, 0, 0, 0, 0).Text().ShouldBe("");
    }

    // The shapes Admission builds from and the shortening reads, round-tripped so a change of one cannot silently break the other.
    public static TheoryData<string, string> Reasons => new()
    {
        { AdmissionReasons.BuildRepoFirst("pilot", "PIL1", "a leg is flying"), "waiting for PIL1" },
        { AdmissionReasons.BuildRepoFirst("pilot", "PIL1 on SE1", "its plane is up"), "waiting for PIL1 on SE1" },
        { AdmissionReasons.BuildRepoCycle("pilot", "PIL1", "PIL2 on DE1"), "waiting for PIL1" },
        { AdmissionReasons.BuildRepoHolds("pilot", "PIL1"), "waiting for PIL1" },
        { AdmissionReasons.BuildRepoHolds("pilot", "PIL1856 on SE1", "a leg is flying"), "waiting for PIL1856 on SE1" },
        { AdmissionReasons.BuildRepoFirst("pilot", "PIL1", "its planner is planning"), "waiting for PIL1" },
        { AdmissionReasons.BuildRepoHolds("pilot", "PIL1856 on SE1", "its planner is planning"), "waiting for PIL1856 on SE1" },
        { AdmissionReasons.BuildTurn("pilot", "PIL3", 0, false), "waiting for its turn behind PIL3" },
        { AdmissionReasons.BuildTurn("pilot", "PIL3", 1, false), "waiting for its turn behind PIL3" },
        { AdmissionReasons.BuildTurn("pilot", "PIL3", 4, true), "waiting for its turn behind PIL3" },
        { AdmissionReasons.BuildMemory(0.4, 1.0), "waiting for memory, 0.4 of 1.0 GB" },
        { AdmissionReasons.BuildReviewSlot(2, 2, "a, b"), "waiting for a review slot, 2 of 2 in use" },
        { AdmissionReasons.BuildOpus(3, 3, "a (idle), b on DE1, c"), "waiting for an Opus slot, 3 of 3 in use" },
    };

    [Theory]
    [MemberData(nameof(Reasons))]
    public void EachAdmissionReasonShortensAndKeepsItsCount(string reason, string expected)
    {
        AdmissionReasons.Short(reason).ShouldBe(expected);
    }

    [Theory]
    [InlineData("waiting for the repo pilot: PIL1856 on SE1 holds it (a leg is flying)", "waiting for PIL1856 on SE1")]
    [InlineData("waiting for the repo pilot: PIL1856 holds it (its review's fix starts next)", "waiting for PIL1856")]
    [InlineData("start gate: the node (SE1) is in maintenance (reboot pending)", "start gate: the node, SE1, is in maintenance, reboot pending")]
    [InlineData("nested [a (b)] c", "nested, a, b, c")]
    [InlineData("on hold by me (this flight only): why", "on hold by me, this flight only: why")]
    [InlineData("wait (see PIL5) #7 (b). Then", "wait, see PIL5, #7, b. Then")]
    [InlineData("plain words", "plain words")]
    public void AnyOtherTextKeepsEveryWordWithBracketsAsCommas(string reason, string expected)
    {
        var shortened = AdmissionReasons.Short(reason);
        shortened.ShouldBe(expected);
        shortened.ShouldNotContain("(");
        shortened.ShouldNotContain("[");
    }

    [Fact]
    public void NoLineNestsBrackets()
    {
        var flight = Flight(f => f with { Queued = "waiting for an Opus slot: 3 of 3 flying: a (idle), b", QueuedSince = At(19, 0), Holding = null, InvestigatorHold = "x (y)" });
        var line = FlightPlaces.Describe(flight, [Leg("a", 1, LegState.Done, l => l with { FinishedAt = At(10, 0) }), Leg("b", 2, LegState.Planned)], Zone, Now);
        var header = line.Header();
        header.Count(c => c == '(').ShouldBeLessThanOrEqualTo(1);
        header.Count(c => c == ')').ShouldBeLessThanOrEqualTo(1);
        line.Bracketed().ShouldNotContain("(");
        line.Bracketed().ShouldNotContain(")");
    }

    /// <summary>A hold's own words may hold brackets (a label's hold comment, an owner's reason): a status line has one pair, its own, in each place that says it.</summary>
    [Theory]
    [InlineData(true, null, "why", "on hold by the label pilot: hold on #1, seb: why")]
    [InlineData(true, null, "wait (see PIL5)", "on hold by the label pilot: hold on #1, seb: wait, see PIL5")]
    [InlineData(null, null, "wait (see PIL5)", "on hold by seb: wait, see PIL5")]
    [InlineData(null, true, "wait [PIL5] first", "on hold by seb, this flight only: wait, PIL5, first")]
    public void AHeldFlightsStatusLineNestsNoBrackets(bool? label, bool? own, string reason, string expected)
    {
        var held = Flight(f => f with { OnHold = new FlightOnHold { Reason = reason, Since = At(9, 0), By = "seb", FromLabel = label, Own = own } });
        var legs = new[] { Leg("a", 1, LegState.Planned) };
        var snapshot = new SnapshotEvent { Seq = 1, At = Now, Stream = "s", Sessions = [], Notes = [], Flights = [held], Legs = legs };

        var plain = PilotCommand.Status(snapshot, now: Now, zone: Zone).Split('\n').Single(l => l.StartsWith("PIL1 ", StringComparison.Ordinal)).TrimEnd();
        plain.ShouldEndWith($"(pilot #1, {expected})");
        plain.Count(c => c is '(' or '[').ShouldBe(1, plain);

        var brief = Briefs.Watchtower("wt", [held], legs, [], "pilot").Split('\n').Single(l => l.StartsWith("- PIL1: ", StringComparison.Ordinal)).TrimEnd();
        brief.ShouldEndWith($"(pilot #1, {expected})");
        brief.Count(c => c is '(' or '[').ShouldBe(1, brief);

        // Markdown has the state on its own in bold, and the issue's link after it.
        var markdown = StatusMarkdown.Build(snapshot, now: Now, zone: Zone).Split('\n').Single(l => l.StartsWith("**on hold", StringComparison.Ordinal));
        var bold = markdown[2..markdown.IndexOf("**", 2, StringComparison.Ordinal)].Replace("\\", "", StringComparison.Ordinal);
        bold.ShouldBe(expected);
    }

    [Fact]
    public void StatusMarkdownAndFlightStatusSayThePlaceAndFlyingOnlyForALegFlying()
    {
        var hold = new FlightOnHold { Reason = "wait", Since = At(9, 0), By = "seb" };
        var flights = new[]
        {
            Flight(code: "FLY"),
            Flight(f => f with { Review = Review(ReviewState.Reviewing) }, "REV"),
            Flight(code: "GAT"),
            Flight(code: "LAY"),
            Flight(f => f with { Queued = "waiting for an Opus slot: 3 of 3 flying", QueuedSince = At(19, 0) }, "WAI"),
            Flight(code: "CIR"),
            Flight(f => f with { OnHold = hold }, "HLD"),
        };
        var legs = new[]
        {
            Leg("a", 1, LegState.Flying, flight: "FLY"),
            Leg("a", 1, LegState.Done, flight: "REV"),
            Leg("a", 1, LegState.Planned, flight: "GAT"),
            Leg("a", 1, LegState.Done, flight: "LAY"), Leg("b", 2, LegState.Planned, flight: "LAY"),
            Leg("a", 1, LegState.Done, flight: "CIR"),
            Leg("a", 1, LegState.Flying, flight: "HLD"),
        };
        var snapshot = new SnapshotEvent { Seq = 1, At = Now, Stream = "s", Sessions = [], Notes = [], Flights = flights, Legs = legs };

        var status = PilotCommand.Status(snapshot, now: Now, zone: Zone).Split('\n');
        var markdown = StatusMarkdown.Build(snapshot, now: Now, zone: Zone);
        string Line(string code) => status.Single(l => l.StartsWith(code + " ", StringComparison.Ordinal));

        Line("FLY").ShouldContain(", Flying");
        Line("REV").ShouldContain(", In review");
        Line("GAT").ShouldContain(", At the gate");
        Line("LAY").ShouldContain(", Layover");
        Line("WAI").ShouldContain(", At the gate");
        Line("CIR").ShouldContain(", Circling");
        Line("HLD").ShouldContain("on hold by seb");
        foreach (var code in new[] { "REV", "GAT", "LAY", "WAI", "CIR", "HLD" })
        {
            Line(code).ShouldNotContain(", Flying");
        }
        status.ShouldAllBe(l => !l.Contains("queued"));
        markdown.ShouldNotContain("queued");
        markdown.ShouldContain("**Layover");
        markdown.ShouldContain("**Circling");
        markdown.ShouldContain("**waiting** WAI");

        foreach (var flight in flights)
        {
            var words = Briefs.FlightStatus(flight, legs);
            words.ShouldNotContain("queued");
            words.Contains(", Flying").ShouldBe(flight.Code == "FLY");
        }
    }

    // #1934: the next step waits for GitHub to be reachable, from the row's GitHubAwaySince.
    private const string AwayWords = "waiting for GitHub to be reachable";

    [Fact]
    public void APlannedLegWhoseStartMetAnOutageWaitsForGitHubSince()
    {
        var flight = Flight(f => f with { GitHubAwaySince = At(19, 30) });
        var line = FlightPlaces.Describe(flight, [Leg("a", 1, LegState.Done), Leg("b", 2, LegState.Planned)], Zone, Now);
        (line.WaitsFor, line.Since).ShouldBe((AwayWords, "19:30"));
    }

    [Fact]
    public void AHoldingFlightWaitsForGitHubInsteadOfSayingItHolds()
    {
        var flight = Flight(f => f with
        {
            PullRequest = 3, Review = Review(ReviewState.Passed, At(12, 15)), GitHubAwaySince = At(19, 40),
            Holding = new FlightHolding { Reason = "the review notes are being made", Since = At(13, 0) },
        });
        var line = FlightPlaces.Describe(flight, [Leg("a", 1, LegState.Done)], Zone, Now);
        (line.WaitsFor, line.Since).ShouldBe((AwayWords, "19:40"));
    }

    [Fact]
    public void AnOpenPrAndAnUnreadHeadWaitForGitHubToo()
    {
        var legs = new[] { Leg("a", 1, LegState.Done) };
        var openPr = Flight(f => f with { GitHubAwaySince = At(19, 10) });
        FlightPlaces.Describe(openPr, legs, Zone, Now).WaitsFor.ShouldBe(AwayWords);
        var unread = Flight(f => f with { PullRequest = 3, Review = Review(ReviewState.Changes, At(12, 15)), GitHubAwaySince = At(19, 20) });
        var line = FlightPlaces.Describe(unread, legs, Zone, Now);
        (line.WaitsFor, line.Since).ShouldBe((AwayWords, "19:20"));
    }

    [Fact]
    public void AFlyingOrInReviewFlightSaysNothingOfGitHubAndTheCiCapComesFirst()
    {
        FlightPlaces.Describe(Flight(f => f with { GitHubAwaySince = At(19, 0) }), [Leg("a", 1, LegState.Flying)], Zone, Now).WaitsFor.ShouldBeNull();
        var reviewing = Flight(f => f with { PullRequest = 3, Review = Review(ReviewState.Reviewing), GitHubAwaySince = At(19, 0) });
        FlightPlaces.Describe(reviewing, [Leg("a", 1, LegState.Done)], Zone, Now).WaitsFor.ShouldBeNull();
        var capped = Flight(f => f with { GitHubAwaySince = At(19, 0), Ci = new FlightCi { CappedWhy = "8 runs" } });
        FlightPlaces.Describe(capped, [Leg("a", 1, LegState.Done)], Zone, Now).WaitsFor.ShouldNotBeNull().ShouldStartWith("stopped: CI");
    }
}
