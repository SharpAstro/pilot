using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>flight-order</c> (pilot #260): puts a flight at a level and in the person's place inside it, before or after a neighbour or first, and
/// numbers the level's flights of the node. Flights are rows put straight into the state, so no git, gh or process runs.
/// </summary>
public sealed class FlightOrderTests : LegCommanderTestsBase
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    // The base builds its commanders without a GitHub client, so this one has the tracker the verb writes through.
    private readonly FlightCommander _tracked;

    public FlightOrderTests() => _tracked = new FlightCommander(_state, new Planes(_git), TimeProvider.System, _workers, _github);

    private async Task<CommandResult> Order(string code, params string[] args) =>
        await _tracked.RunAsync(new CommandRequest { Verb = Verbs.FlightOrder, Target = Verbs.FlightTarget(code), Args = args, Who = "tests" }, Ct);

    private void Put(int issue, IssuePriority? level, int ageMinutes = 0, FlightState state = FlightState.Flying, bool field = true) =>
        _state.PutFlight(new FlightRow
        {
            Code = $"TIA{issue}",
            Repo = "tianwen",
            RepoPath = Repo,
            Issue = issue,
            Branch = $"flight/tia{issue}",
            Worktree = Path.Combine(Repo, ".claude", "worktrees", $"tia{issue}"),
            Base = "origin/main",
            State = state,
            CreatedAt = T0.AddMinutes(ageMinutes),
            HasPriorityField = field,
            IssuePriority = level,
            Queued = state == FlightState.Landed ? null : "waits for the Opus cap",
        });

    private FlightRow Row(int issue) => _state.Flights().Single(f => f.Code == $"TIA{issue}");

    private string[] Order(IssuePriority? level) =>
        [.. _state.Flights().Where(f => f.QueuePlace is { } p && p.Level == level).OrderBy(f => f.QueuePlace?.Rank).Select(f => f.Code)];

    [Fact]
    public async Task AnUnplacedLevelIsNumberedInTheOrderTheListShowsItReviewNextThenAge()
    {
        // TIA1 is oldest; TIA3 has only its review left (all legs done, PR open), so it goes ahead of the older TIA1 and TIA2; TIA4 is the flight placed.
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        Put(4, IssuePriority.High, 3);
        _state.PutFlight(Row(3) with { PullRequest = 7, PullRequestUrl = "https://github.com/SharpAstro/tianwen/pull/7", Queued = null });
        _state.PutLeg(new LegRow { Flight = "TIA3", Name = "only", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });

        var result = await Order("TIA4", "high", "after", "TIA1");

        result.Ok.ShouldBeTrue(result.Error);
        // The others in the list's order are TIA3 (review-next), TIA1, TIA2; TIA4 goes after TIA1.
        Order(IssuePriority.High).ShouldBe(["TIA3", "TIA1", "TIA4", "TIA2"]);
        // The very order the Planned list sorts by, so the next read shows the flight where it was put.
        QueueOrder.Of(_state.Flights().Where(f => f.QueuePlace is not null).Select(f => QueueOrder.ItemOf("", f, _state.Legs(f.Code), IssuePriority.High)))
            .Select(s => s.Code).ShouldBe(["TIA3", "TIA1", "TIA4", "TIA2"]);
    }

    [Fact]
    public async Task AMoveBesideAPlacedFlightLandsWhereAskedWhateverIsQueued()
    {
        Put(1, IssuePriority.High, 0, state: FlightState.Flying);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        (await Order("TIA2", "high")).Ok.ShouldBeTrue();

        var result = await Order("TIA3", "high", "before", "TIA2");

        result.Ok.ShouldBeTrue(result.Error);
        Order(IssuePriority.High).ShouldBe(["TIA3", "TIA2", "TIA1"]);
    }

    [Fact]
    public async Task AFlightGoesFirstInItsLevelWithNoNeighbour()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 5);

        var result = await Order("TIA2", "high");

        result.Ok.ShouldBeTrue(result.Error);
        Order(IssuePriority.High).ShouldBe(["TIA2", "TIA1"]);
        result.Made.ShouldBe("TIA2 now first at High, before TIA1");
    }

    [Fact]
    public async Task AFlightGoesAfterANeighbourAndTheLevelIsRenumbered()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);

        var result = await Order("TIA1", "high", "after", "TIA2");

        result.Ok.ShouldBeTrue(result.Error);
        Order(IssuePriority.High).ShouldBe(["TIA2", "TIA1", "TIA3"]);
        Row(2).QueuePlace.ShouldBe(new QueuePlace(IssuePriority.High, 0) { Given = false });
        Row(1).QueuePlace.ShouldBe(new QueuePlace(IssuePriority.High, 1) { Given = true });
        Row(3).QueuePlace.ShouldBe(new QueuePlace(IssuePriority.High, 2) { Given = false });
        result.Made.ShouldBe("TIA1 now after TIA2 at High");
    }

    [Fact]
    public async Task AFlightGoesBeforeANeighbour()
    {
        Put(1, IssuePriority.Medium, 0);
        Put(2, IssuePriority.Medium, 1);
        Put(3, IssuePriority.Medium, 2);

        var result = await Order("TIA3", "medium", "before", "TIA2");

        result.Ok.ShouldBeTrue(result.Error);
        Order(IssuePriority.Medium).ShouldBe(["TIA1", "TIA3", "TIA2"]);
        result.Made.ShouldBe("TIA3 now before TIA2 at Medium");
    }

    [Fact]
    public async Task APlaceOfAnEarlierOrderKeepsItsWayAheadOfUnplacedFlights()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        (await Order("TIA3", "high")).Ok.ShouldBeTrue();

        (await Order("TIA2", "high", "after", "TIA3")).Ok.ShouldBeTrue();

        Order(IssuePriority.High).ShouldBe(["TIA3", "TIA2", "TIA1"]);
    }

    [Fact]
    public async Task ALevelChangeIsWrittenThroughTheTrackerAndTheFlightIsPlacedAtTheNewLevel()
    {
        _github.HasPriorityField = true;
        Put(1, IssuePriority.Low, 0);
        Put(2, IssuePriority.Urgent, 1);

        var result = await Order("TIA1", "urgent", "after", "TIA2");

        result.Ok.ShouldBeTrue(result.Error);
        _github.PrioritySets.ShouldBe([(1, (IssuePriority?)IssuePriority.Urgent)]);
        Row(1).IssuePriority.ShouldBe(IssuePriority.Urgent);
        Order(IssuePriority.Urgent).ShouldBe(["TIA2", "TIA1"]);
    }

    [Fact]
    public async Task ALevelOfNoneIsPlacedAmongTheUnsetFlights()
    {
        Put(1, null, 0);
        Put(2, null, 1);

        (await Order("TIA2", "none")).Ok.ShouldBeTrue();

        Order(null as IssuePriority?).ShouldBe(["TIA2", "TIA1"]);
        _github.PrioritySets.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALevelChangeInARepoWithoutTheFieldIsRefusedNamingTheLabel()
    {
        Put(1, null, 0, field: false);

        var result = await Order("TIA1", "high");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("pilot: priority");
        Row(1).QueuePlace.ShouldBeNull();
    }

    [Fact]
    public async Task AnUnknownFlightIsRefused()
    {
        var result = await Order("TIA9", "high");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("There is no flight TIA9");
    }

    [Fact]
    public async Task ALandedFlightIsRefused()
    {
        Put(1, IssuePriority.High, 0, FlightState.Landed);

        var result = await Order("TIA1", "high");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("has landed");
    }

    [Fact]
    public async Task TheFlightItselfAsNeighbourIsRefused()
    {
        Put(1, IssuePriority.High, 0);

        var result = await Order("TIA1", "high", "before", "TIA1");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("itself");
        Row(1).QueuePlace.ShouldBeNull();
    }

    [Fact]
    public async Task ALandedUnknownOrOtherLevelNeighbourIsRefusedAndNothingIsWritten()
    {
        _github.HasPriorityField = true;
        Put(1, IssuePriority.Low, 0);
        Put(2, IssuePriority.High, 1, FlightState.Landed);
        Put(3, IssuePriority.Medium, 2);

        var landed = await Order("TIA1", "high", "after", "TIA2");
        var unknown = await Order("TIA1", "high", "after", "TIA9");
        var other = await Order("TIA1", "high", "after", "TIA3");

        landed.Error.ShouldNotBeNull().ShouldContain("has landed");
        unknown.Error.ShouldNotBeNull().ShouldContain("There is no flight TIA9");
        other.Error.ShouldNotBeNull().ShouldContain("TIA3 is at Medium, not High");
        _github.PrioritySets.ShouldBeEmpty();
        Row(1).IssuePriority.ShouldBe(IssuePriority.Low);
        Row(1).QueuePlace.ShouldBeNull();
    }

    [Fact]
    public async Task ABadShapeOfArgumentsIsRefused()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);

        (await Order("TIA1", "high", "next", "TIA2")).Error.ShouldNotBeNull().ShouldContain("before or after");
        (await Order("TIA1", "high", "before")).Error.ShouldNotBeNull().ShouldContain("<level> [before|after <code>]");
        (await Order("TIA1", "soon")).Error.ShouldNotBeNull().ShouldContain("urgent, high, medium, low or none");
    }

    [Fact]
    public async Task APlaceStopsCountingOnceTheLevelIsSetAnotherWay()
    {
        _github.HasPriorityField = true;
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        (await Order("TIA2", "high")).Ok.ShouldBeTrue();
        QueuedFlight.Of(_state.Flights(), [], null).Select(q => q.Code).ShouldBe(["TIA2", "TIA1"]);

        var send = await _tracked.RunAsync(new CommandRequest { Verb = Verbs.FlightPriority, Target = Verbs.FlightTarget("TIA2"), Args = ["medium"], Who = "tests" }, Ct);

        send.Ok.ShouldBeTrue(send.Error);
        // The picker clears the place, so it cannot revive if the level returns; at Medium TIA1 (High) leads.
        Row(2).QueuePlace.ShouldBeNull();
        QueuedFlight.Of(_state.Flights(), [], null).Select(q => q.Code).ShouldBe(["TIA1", "TIA2"]);

        // A level changed some other way (GitHub, the label) leaves the place asleep: it counts for nothing at Medium.
        _state.UpdateFlight("TIA1", f => f with { QueuePlace = new QueuePlace(IssuePriority.High, 0), IssuePriority = IssuePriority.Medium });
        QueueOrder.LiveRank(Row(1).QueuePlace, Row(1).IssuePriority).ShouldBeNull();
    }

    // The one order of this node's flights, with the waits of their rows.
    private string[] Queue() =>
        [.. QueueOrder.Of(_state.Flights().Where(f => f.State != FlightState.Landed).Select(f => new QueueItem("DE1", f.Code, f.IssuePriority,
            QueueOrder.LiveRank(f.QueuePlace, f.IssuePriority), f.QueuePlace?.Given == true, false, f.CreatedAt, [.. f.Connections.Select(c => ("DE1", c))])))
            .Select(s => s.Code)];

    private void Waits(int issue, params int[] on) => _state.UpdateFlight($"TIA{issue}", f => f with { Connections = [.. on.Select(i => $"TIA{i}")] });

    [Fact]
    public async Task OnlyTheFlightNamedIsGivenAPlaceAndTheOthersFollowALaterDependent()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        Put(4, IssuePriority.High, 3);

        (await Order("TIA4", "high")).Ok.ShouldBeTrue();

        _state.Flights().Where(f => f.QueuePlace?.Given == true).Select(f => f.Code).ShouldBe(["TIA4"]);
        Queue().ShouldBe(["TIA4", "TIA1", "TIA2", "TIA3"]);
        // Now TIA2 is waited for: it goes ahead of the older TIA1, whatever rank it was numbered with.
        Put(5, IssuePriority.High, 4);
        Waits(5, 3);
        Queue().ShouldBe(["TIA4", "TIA3", "TIA1", "TIA2", "TIA5"]);
    }

    [Fact]
    public async Task AnEarlierGivenPlaceSurvivesAnotherFlightsOrder()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        (await Order("TIA3", "high")).Ok.ShouldBeTrue();

        (await Order("TIA2", "high", "after", "TIA3")).Ok.ShouldBeTrue();

        Row(3).QueuePlace.ShouldBe(new QueuePlace(IssuePriority.High, 0) { Given = true });
        Row(2).QueuePlace.ShouldBe(new QueuePlace(IssuePriority.High, 1) { Given = true });
        Row(1).QueuePlace.ShouldBe(new QueuePlace(IssuePriority.High, 2) { Given = false });
    }

    [Theory]
    [InlineData("after", 3, "TIA3 waits for TIA1", "cannot go after TIA3")]
    [InlineData("before", 4, "TIA1 waits for TIA4", "cannot go before TIA4")]
    public async Task APlaceTheOrderCouldNotHoldIsRefusedAndNothingIsWritten(string side, int neighbour, string waits, string cannot)
    {
        _github.HasPriorityField = true;
        Put(1, IssuePriority.Low, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        Put(4, IssuePriority.High, 3);
        // Either TIA3 waits for TIA1, or TIA1 waits for TIA4, both through TIA2.
        if (side == "after")
        {
            Waits(3, 2);
            Waits(2, 1);
        }
        else
        {
            Waits(1, 2);
            Waits(2, 4);
        }

        var result = await Order("TIA1", "high", side, $"TIA{neighbour}");

        result.Ok.ShouldBeFalse();
        var error = result.Error.ShouldNotBeNull();
        error.ShouldContain(waits);
        error.ShouldContain(cannot);
        _github.PrioritySets.ShouldBeEmpty();
        Row(1).IssuePriority.ShouldBe(IssuePriority.Low);
        _state.Flights().ShouldAllBe(f => f.QueuePlace == null);
    }

    [Fact]
    public async Task AFlightAThirdOneWaitsForIsSaidToGoEarlierThanAsked()
    {
        Put(1, IssuePriority.Urgent, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        Waits(1, 3);

        var result = await Order("TIA3", "high", "after", "TIA2");

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("TIA3 now after TIA2 at High; it still goes earlier than that, as TIA1 waits for it");
    }

    private void PeerWaiter(string code, string on) => _state.PutAdmission(new AdmissionRow
    {
        PeerWaiters = [new PeerWaiter { Node = "SE1", Code = code, Level = IssuePriority.High, Since = T0, Waits = [new QueueWait("", on)] }],
    });

    [Fact]
    public async Task APeersWaitingFlightIsNumberedByAsTheListShowsIt()
    {
        // SE1's flight waits for TIA3, the youngest, so the list shows TIA3, TIA1, TIA2.
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        PeerWaiter("DOT9", "TIA3");
        QueuedFlight.Of(_state.Flights(), [], _state.Admission()).Select(q => q.Code).ShouldBe(["TIA3", "TIA1", "TIA2"]);

        var result = await Order("TIA2", "high", "before", "TIA1");

        result.Ok.ShouldBeTrue(result.Error);
        QueuedFlight.Of(_state.Flights(), [], _state.Admission()).Select(q => q.Code).ShouldBe(["TIA3", "TIA2", "TIA1"]);
    }

    [Fact]
    public async Task AWaitThatRunsThroughAPeersFlightIsRefusedToo()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        _state.UpdateFlight("TIA1", f => f with { PeerConnections = [new PeerConnection { Node = "SE1", Code = "DOT9", Since = T0 }] });
        PeerWaiter("DOT9", "TIA2");

        var result = await Order("TIA1", "high", "before", "TIA2");

        result.Error.ShouldNotBeNull().ShouldContain("TIA1 waits for TIA2");
        _state.Flights().ShouldAllBe(f => f.QueuePlace == null);
    }

    [Theory]
    [InlineData("high")]
    [InlineData("urgent")]
    public async Task FirstIsTakenForAFlightThatWaitsOnlyForAPeersFlightThatWaitsForNoneOfOurs(string level)
    {
        // SE1's DOT9 is not among this node's peer waiters, so nothing here holds TIA1 back. The window says the same of the drop (PlannedDragTests).
        _github.HasPriorityField = true;
        Put(1, IssuePriority.Medium, 0);
        Put(2, IssuePriority.High, 1);
        _state.UpdateFlight("TIA1", f => f with { PeerConnections = [new PeerConnection { Node = "SE1", Code = "DOT9", Since = T0 }] });

        var result = await Order("TIA1", level);

        result.Ok.ShouldBeTrue(result.Error);
        Row(1).QueuePlace?.Given.ShouldBe(true);
    }

    [Fact]
    public async Task FirstIsRefusedForAFlightThatWaitsForAnother()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Waits(2, 1);

        var result = await Order("TIA2", "high");

        result.Error.ShouldNotBeNull().ShouldContain("TIA2 waits for TIA1");
        _state.Flights().ShouldAllBe(f => f.QueuePlace == null);
    }

    [Fact]
    public async Task FirstIsTakenForAFlightThatWaitsOnlyForAMoreUrgentOne()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.Urgent, 2);
        Waits(2, 3);

        var result = await Order("TIA2", "high");

        result.Made.ShouldBe("TIA2 now first at High, before TIA1");
        Queue().ShouldBe(["TIA3", "TIA2", "TIA1"]);
    }

    [Fact]
    public async Task BeforeAFlightThatAMoreUrgentOneWaitsForIsRefused()
    {
        _github.HasPriorityField = true;
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.Urgent, 1);
        Put(3, IssuePriority.Low, 2);
        Waits(2, 1);

        var result = await Order("TIA3", "high", "before", "TIA1");

        result.Error.ShouldNotBeNull().ShouldContain("TIA1 goes earlier than its place, as TIA2 waits for it");
        _github.PrioritySets.ShouldBeEmpty();
        _state.Flights().ShouldAllBe(f => f.QueuePlace == null);
    }

    [Fact]
    public async Task BeforeAFlightThatAGivenOneHoldsAheadIsRefused()
    {
        // TIA1 (N) is brought forward by TIA2 (W), which has the first place; TIA3 cannot get ahead of TIA1.
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.High, 2);
        (await Order("TIA2", "high")).Ok.ShouldBeTrue();
        Waits(2, 1);

        var result = await Order("TIA3", "high", "before", "TIA1");

        result.Error.ShouldNotBeNull().ShouldContain("as TIA2 waits for it");
        Row(3).QueuePlace?.Given.ShouldBe(false);
    }

    [Fact]
    public async Task APeersPulledFlightIsSaidInTheReply()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        _state.PutAdmission(new AdmissionRow
        {
            PeerWaiters = [new PeerWaiter { Node = "SE1", Code = "DOT9", Level = IssuePriority.Urgent, Since = T0, Waits = [new QueueWait("", "TIA2")] }],
        });

        var result = await Order("TIA2", "high", "after", "TIA1");

        result.Made.ShouldBe("TIA2 now after TIA1 at High; it still goes earlier than that, as DOT9 waits for it");
    }

    [Fact]
    public void TheQueueFollowsThePlaceInsideALevelAndNeverAboveAHigherOne()
    {
        Put(1, IssuePriority.High, 0);
        Put(2, IssuePriority.High, 1);
        Put(3, IssuePriority.Urgent, 9);
        _state.UpdateFlight("TIA2", f => f with { QueuePlace = new QueuePlace(IssuePriority.High, 0) { Given = true } });

        QueuedFlight.Of(_state.Flights(), [], null).Select(q => q.Code).ShouldBe(["TIA3", "TIA2", "TIA1"]);

        // A place made at another level counts for nothing.
        _state.UpdateFlight("TIA2", f => f with { QueuePlace = new QueuePlace(IssuePriority.Low, 0) { Given = true } });
        QueuedFlight.Of(_state.Flights(), [], null).Select(q => q.Code).ShouldBe(["TIA3", "TIA1", "TIA2"]);
    }
}
