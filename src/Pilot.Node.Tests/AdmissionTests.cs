using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Whether a worker, planner, fixer or reviewer may start: the Opus cap, one flight per repo with its deadlock walk, priority.</summary>
public sealed class AdmissionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 10, 30, 8, 0, 0, TimeSpan.Zero);

    private static FleetSession Opus(string label, string node = "DE1") => new(node, label, "opus");

    private static AdmissionInput Cap(int cap, params FleetSession[] sessions) => new(sessions, [], cap, false);

    private static AdmissionInput Repo(params FleetFlight[] flights) => new([], flights, 3, true);

    private static FleetFlight Flight(string code, string repo, AdmissionPhase phase, string node = "DE1", int age = 0, params FlightWait[] waits) =>
        new(node, code, repo, phase) { Waits = waits, Since = T0.AddMinutes(age) };

    // A held flight whose plane is up, so it holds its repo while it waits.
    private static FleetFlight Holding(string code, string repo, string node = "DE1", params FlightWait[] waits) =>
        new(node, code, repo, AdmissionPhase.Held) { Holds = true, Waits = waits };

    private static AdmissionRequest Start(string flight, string? model = "opus", string node = "DE1") => new(AdmissionRole.Worker, model, node, flight);

    [Fact]
    public void ACapThatIsFullHoldsAnOpusStartAndNamesTheSessionsInTheAir()
    {
        var input = Cap(3, Opus("PIL418/x"), Opus("TIA1871/y"), Opus("review of #424"));
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Worker, "opus")).ShouldBe(
            new AdmissionDecision.Wait("waiting for an Opus slot: 3 of 3 flying: PIL418/x, TIA1871/y, review of #424", "PIL418/x, TIA1871/y, review of #424"));
    }

    private static FleetFlight FixDue(string code, int age = 0, params FlightWait[] waits) =>
        Flight(code, "tianwen", AdmissionPhase.Ready, age: age, waits: waits) with { FixDue = true };

    // Every flight of the repo asked from one input: the codes let go.
    private static string[] LetGo(params FleetFlight[] flights) =>
        [.. flights.Where(f => Admission.Decide(Repo(flights), Start(f.Code)) is not AdmissionDecision.Wait).Select(f => f.Code)];

    [Fact]
    public void AReviewsFixThatIsDueGoesBeforeAGivenPlaceAndAMoreUrgentLevel()
    {
        var owed = FixDue("TIA1", age: 5);
        var urgent = Flight("TIA2", "tianwen", AdmissionPhase.Ready) with { Level = IssuePriority.Urgent };
        var placed = Flight("TIA3", "tianwen", AdmissionPhase.Ready) with { Place = 1, Given = true };

        LetGo(owed, urgent, placed).ShouldBe(["TIA1"]);
        Admission.Decide(Repo(owed, urgent), Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Why
            .ShouldBe("waiting for the repo tianwen: TIA1 holds it (its review's fix starts next)");
        // Not before a priority flight, which stays outside the rule.
        LetGo(owed, urgent with { Priority = true }).ShouldBe(["TIA1", "TIA2"]);
    }

    [Fact]
    public void ARunningFlightGoesBeforeAFixThatIsDueAndOfSeveralDueTheFirstInTheQueueGoes()
    {
        LetGo(FixDue("TIA1"), Flight("TIA2", "tianwen", AdmissionPhase.Flying), Flight("TIA3", "tianwen", AdmissionPhase.Ready)).ShouldBe(["TIA2"]);
        LetGo(FixDue("TIA1", age: 5), FixDue("TIA2"), Flight("TIA3", "tianwen", AdmissionPhase.Ready)).ShouldBe(["TIA2"]);
        // A fix not asked for yet still keeps the turn.
        var later = Flight("TIA1", "tianwen", AdmissionPhase.Held) with { FixDue = true };
        Admission.Decide(Repo(later, Flight("TIA2", "tianwen", AdmissionPhase.Ready)), Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA1");
    }

    [Fact]
    public void AFixThatWaitsForAnotherFlightTakesNoTurnSoTwoNeverWaitForEachOther()
    {
        var owed = FixDue("TIA1", waits: new FlightWait("DE1", "TIA2", WaitKind.Package));
        LetGo(owed, Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 5)).ShouldBe(["TIA2"]);

        // A holder that waits for the flight behind the fix: the walk goes through the turn and lets the fix go.
        var holder = Holding("TIA3", "tianwen", waits: new FlightWait("DE1", "TIA2", WaitKind.Connection));
        var input = Repo(FixDue("TIA1", age: 9), Flight("TIA2", "tianwen", AdmissionPhase.Ready), holder);
        Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.AdmitToBreakCycle>();
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA1");
    }

    [Fact]
    public void AWaitSaysWhoItIsBehind()
    {
        // A repo hold: the holder; a turn on the repo: the one going first; a peer's flight carries its node.
        var held = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Flying), Flight("TIA2", "tianwen", AdmissionPhase.Ready));
        Admission.Decide(held, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA1");
        var peers = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Flying, node: "SE1"), Flight("TIA2", "tianwen", AdmissionPhase.Ready));
        Admission.Decide(peers, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA1 on SE1");
        var turn = Repo(Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 0), Flight("TIA4", "tianwen", AdmissionPhase.Ready, age: 5));
        Admission.Decide(turn, Start("TIA4")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA2");
        // The Opus cap: the flights of the sessions counted, else their labels.
        var cap = Cap(2, new FleetSession("DE1", "du1-tia1-plan", "opus") { Identity = "planner:TIA1" }, Opus("du1-other-worker", "SE1"));
        Admission.Decide(cap, new AdmissionRequest(AdmissionRole.Worker, "opus", "DE1")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA1, du1-other-worker on SE1");
    }

    [Fact]
    public void TwoCountedSessionsOfOneFlightNameThatFlightOnceInBehind()
    {
        // TIA1's planner and worker both hold an Opus slot: the wait is behind TIA1, once.
        var cap = Cap(2,
            new FleetSession("DE1", "du1-tia1-plan", "opus") { Identity = "planner:TIA1" },
            new FleetSession("DE1", "du1-tia1-parser", "opus") { Identity = "worker:TIA1" });
        Admission.Decide(cap, new AdmissionRequest(AdmissionRole.Worker, "opus", "DE1")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA1");
    }

    [Fact]
    public void AFreeSlotAdmitsAndASonnetStartNeverWaitsForOne()
    {
        Admission.Decide(Cap(3, Opus("a"), Opus("b")), new AdmissionRequest(AdmissionRole.Planner, "opus")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(Cap(2, Opus("a"), Opus("b")), new AdmissionRequest(AdmissionRole.Worker, "sonnet")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void ACapOfZeroIsNoCap()
    {
        var many = Cap(0, [.. Enumerable.Range(0, 20).Select(i => Opus("s" + i))]);
        Admission.Decide(many, new AdmissionRequest(AdmissionRole.Reviewer, "opus")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("none", true)]
    [InlineData("opus", true)]
    [InlineData("claude-opus-5-5[1m]", true)]
    [InlineData("sonnet", false)]
    [InlineData("haiku", false)]
    public void ARoleLeftToClaudeCodesDefaultCountsAsOpus(string? model, bool opus)
    {
        Admission.IsOpus(model).ShouldBe(opus);
        var input = Cap(1, new FleetSession("DE1", "PIL1/a", model));
        var decision = Admission.Decide(input, new AdmissionRequest(AdmissionRole.Worker, "opus"));
        (decision is AdmissionDecision.Wait).ShouldBe(opus);
    }

    [Fact]
    public void AMetaSessionIsNotCounted()
    {
        var input = Cap(1, new FleetSession("DE1", "DE1-watchtower", "opus", Meta: true), new FleetSession("DE1", "assistant", null, Meta: true));
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Worker, "opus")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Theory]
    [InlineData(AdmissionPhase.Flying, true)]
    [InlineData(AdmissionPhase.InReview, true)]
    [InlineData(AdmissionPhase.Fixing, true)]
    [InlineData(AdmissionPhase.CiWait, false)]
    [InlineData(AdmissionPhase.MergeQueue, false)]
    [InlineData(AdmissionPhase.Landed, false)]
    public void ARepoIsHeldByALegOrAPrInReviewOrFixingButNotByOneWaitingOnCiOrTheQueue(AdmissionPhase phase, bool holds)
    {
        var input = Repo(Flight("TIA1", "tianwen", phase), Flight("TIA2", "tianwen", AdmissionPhase.Ready));
        var decision = Admission.Decide(input, Start("TIA2"));
        if (holds)
        {
            decision.ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("TIA1");
        }
        else
        {
            decision.ShouldBeOfType<AdmissionDecision.Admit>();
        }
    }

    [Fact]
    public void TheModeOffHoldsNothingAndAnotherRepoIsFree()
    {
        var flights = new[] { Flight("TIA1", "tianwen", AdmissionPhase.Flying), Flight("TIA2", "tianwen", AdmissionPhase.Ready), Flight("PIL1", "pilot", AdmissionPhase.Ready) };
        Admission.Decide(new AdmissionInput([], flights, 3, false), Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(new AdmissionInput([], flights, 3, true), Start("PIL1")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void AFlightThatHoldsItsRepoGoesOnWithItsNextSession()
    {
        var input = Repo(Flight("TIA1", "tianwen", AdmissionPhase.InReview), Flight("TIA2", "tianwen", AdmissionPhase.Ready));
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Fixer, "opus", "DE1", "TIA1")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void FlightsOthersDependOnGoFirstAndAHeldFlightsDependencyIsNeverBehindIt()
    {
        // TIA2 is older, but the held TIA3 (same repo) connects from TIA4, so TIA4 goes first.
        var input = Repo(
            Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 0),
            Flight("TIA4", "tianwen", AdmissionPhase.Ready, age: 5),
            Flight("TIA3", "tianwen", AdmissionPhase.Held, age: 1, waits: new FlightWait("DE1", "TIA4", WaitKind.Connection)));
        Admission.Decide(input, Start("TIA4")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("TIA4 goes first");
    }

    [Fact]
    public void APlacedFlightGoesBeforeAnOlderUnplacedOneOfItsLevel()
    {
        var input = Repo(
            Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 0) with { Level = IssuePriority.High },
            Flight("TIA4", "tianwen", AdmissionPhase.Ready, age: 5) with { Level = IssuePriority.High, Place = 0, Given = true });
        Admission.Decide(input, Start("TIA4")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("TIA4 goes first");
    }

    [Fact]
    public void TheReposTurnGoesToItsGivenFlightWhateverOtherReposAreNumberedAheadOfIt()
    {
        FleetFlight Placed(string code, string repo, int age, int rank, bool given = false) =>
            Flight(code, repo, AdmissionPhase.Ready, age: age) with { Level = IssuePriority.High, Place = rank, Given = given };
        var input = Repo(
            Placed("DIR1", "dir", 0, 0), Placed("DIR2", "dir", 1, 1), Placed("DIR3", "dir", 2, 2),
            Placed("TIA1", "tianwen", 3, 3, given: true), Placed("TIA2", "tianwen", 4, 4),
            Flight("TIA3", "tianwen", AdmissionPhase.Held, age: 5, waits: new FlightWait("DE1", "TIA2", WaitKind.Connection)) with { Level = IssuePriority.High });

        Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("TIA1 goes first");
    }

    [Fact]
    public void APlaceNeverLiftsAFlightAboveAHigherLevel()
    {
        var input = Repo(
            Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 5) with { Level = IssuePriority.Urgent },
            Flight("TIA4", "tianwen", AdmissionPhase.Ready, age: 0) with { Level = IssuePriority.High, Place = 0, Given = true });
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("TIA4")).ShouldBeOfType<AdmissionDecision.Wait>();
    }

    [Fact]
    public void APlaceIsAheadOfTheDependentsAndReviewNextRules()
    {
        // TIA3 waits for TIA6 and TIA4 is review-next, yet the person put TIA2 first in the level.
        var input = Repo(
            Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 9) with { Level = IssuePriority.High, Place = 0, Given = true },
            Flight("TIA6", "tianwen", AdmissionPhase.Ready, age: 0) with { Level = IssuePriority.High, Place = 1, Given = true },
            Flight("TIA4", "tianwen", AdmissionPhase.Ready, age: 1) with { Level = IssuePriority.High, ReviewNext = true },
            Flight("TIA3", "tianwen", AdmissionPhase.Held, age: 2, waits: new FlightWait("DE1", "TIA6", WaitKind.Connection)) with { Level = IssuePriority.High });
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("TIA6")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("TIA2 goes first");
    }

    [Fact]
    public void APeersPlacedRowCarriesItsPlace()
    {
        var row = new FlightRow
        {
            Code = "TIA7", Repo = "tianwen", RepoPath = "r", Issue = 7, Branch = "b", Worktree = "w", Base = "origin/main", State = FlightState.Flying, CreatedAt = T0,
            HasPriorityField = true, IssuePriority = IssuePriority.High, QueuePlace = new QueuePlace(IssuePriority.High, 2),
        };
        QueueOrder.LiveRank(row.QueuePlace, row.IssuePriority).ShouldBe(2);
    }

    [Fact]
    public void WithoutDependentsTheOlderFlightGoesFirst()
    {
        var input = Repo(Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 0), Flight("TIA4", "tianwen", AdmissionPhase.Ready, age: 5));
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("TIA4")).ShouldBeOfType<AdmissionDecision.Wait>();
    }

    [Fact]
    public void ATwoFlightCycleIsBrokenByTheFlightThatWaitsForTheRepo()
    {
        // PIL12 holds the repo and waits for PIL15's package; PIL15 waits for the repo.
        var input = Repo(
            Holding("PIL12", "pilot", waits: new FlightWait("DE1", "PIL15", WaitKind.Package)),
            Flight("PIL15", "pilot", AdmissionPhase.Ready));
        var decision = Admission.Decide(input, Start("PIL15")).ShouldBeOfType<AdmissionDecision.AdmitToBreakCycle>();
        decision.Card.ShouldStartWith("two PIL flights in the air: PIL12 waits for PIL15's package and PIL15 for the repo");
    }

    [Fact]
    public void AThreeFlightCycleAcrossTwoReposIsBroken()
    {
        // TIA1 wants the repo; TIA2 holds it and waits for DIR3; DIR3 holds dir.lib and waits for TIA1 to land.
        var input = Repo(
            Flight("TIA1", "tianwen", AdmissionPhase.Ready),
            Holding("TIA2", "tianwen", waits: new FlightWait("DE1", "DIR3", WaitKind.Connection)),
            Holding("DIR3", "DIR.Lib", waits: new FlightWait("DE1", "TIA1", WaitKind.Connection)));
        var card = Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.AdmitToBreakCycle>().Card;
        card.ShouldStartWith("three flights in the air");
        card.ShouldContain("TIA1 for the repo");
    }

    [Fact]
    public void ACycleAcrossNodesIsBroken()
    {
        var input = Repo(
            Holding("PIL12", "pilot", waits: new FlightWait("SE1", "PIL15", WaitKind.PeerConnection)),
            Flight("PIL15", "pilot", AdmissionPhase.Ready, node: "SE1"));
        Admission.Decide(input, Start("PIL15", node: "SE1")).ShouldBeOfType<AdmissionDecision.AdmitToBreakCycle>().Card.ShouldContain("PIL15 on SE1 to land");
    }

    [Fact]
    public void APackageWaitAcrossReposBreaksNothingUntilItClosesACycle()
    {
        // A chain: DIR2 waits for DIR3, which holds dir.lib; TIA1 waits for DIR2's package. No cycle, so DIR2 waits.
        var chain = Repo(
            Holding("TIA1", "tianwen", waits: new FlightWait("DE1", "DIR2", WaitKind.Package)),
            Flight("DIR2", "DIR.Lib", AdmissionPhase.Ready),
            Flight("DIR3", "DIR.Lib", AdmissionPhase.Flying));
        Admission.Decide(chain, Start("DIR2")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("DIR3");
        // Close it: DIR3 now waits for TIA1.
        var cyclic = Repo(
            Holding("TIA1", "tianwen", waits: new FlightWait("DE1", "DIR2", WaitKind.Package)),
            Holding("DIR3", "DIR.Lib", waits: new FlightWait("DE1", "TIA1", WaitKind.Connection)),
            Flight("DIR2", "DIR.Lib", AdmissionPhase.Ready));
        Admission.Decide(cyclic, Start("DIR2")).ShouldBeOfType<AdmissionDecision.AdmitToBreakCycle>().Card.ShouldContain("DIR2's package");
    }

    [Fact]
    public void OnlyOneOfTwoWaitingFlightsOnACycleBreaksIt()
    {
        var input = Repo(
            Holding("PIL12", "pilot", waits: new FlightWait("DE1", "PIL15", WaitKind.Package)),
            Flight("PIL15", "pilot", AdmissionPhase.Ready, age: 0),
            Flight("PIL16", "pilot", AdmissionPhase.Ready, age: 1));
        Admission.Decide(input, Start("PIL15")).ShouldBeOfType<AdmissionDecision.AdmitToBreakCycle>();
        Admission.Decide(input, Start("PIL16")).ShouldBeOfType<AdmissionDecision.Wait>();
    }

    [Fact]
    public void APriorityFlightIsExemptFromBothRulesYetCountsInTheOpusFigure()
    {
        var holder = Flight("TIA1", "tianwen", AdmissionPhase.Flying);
        var priority = Flight("TIA2", "tianwen", AdmissionPhase.Ready) with { Priority = true };
        var full = new AdmissionInput([Opus("a"), Opus("b"), Opus("c")], [holder, priority], 3, true);
        Admission.Decide(full, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
        // Its own session is in the figure, so another flight's start sees the slot it takes.
        var counted = new AdmissionInput([Opus("a"), Opus("b"), Opus("TIA2/x")], [Flight("PIL1", "pilot", AdmissionPhase.Ready)], 3, true);
        Admission.Decide(counted, Start("PIL1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("TIA2/x");
    }

    [Fact]
    public void AFullCapStillHoldsTheFlightThatBreaksACycle()
    {
        var input = new AdmissionInput([Opus("a")], [
            Holding("PIL12", "pilot", waits: new FlightWait("DE1", "PIL15", WaitKind.Package)),
            Flight("PIL15", "pilot", AdmissionPhase.Ready)], 1, true);
        Admission.Decide(input, Start("PIL15")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldStartWith("waiting for an Opus slot");
    }

    // #912: reviews and fixers wait in a queue, and a starved machine starts nothing.
    private static FleetSession Reviewing(string label, AdmissionRole role) => new("SE1", label, "sonnet") { Role = role, Identity = label };

    [Fact]
    public void AtTheReviewLimitAReviewOrAFixerWaitsAndAWorkerDoesNot()
    {
        var input = new AdmissionInput([Reviewing("se1-review-pilot-887", AdmissionRole.Reviewer), Reviewing("se1-fix-pilot-911", AdmissionRole.Fixer)], [], 3, false) { ReviewLimit = 2 };

        var review = Admission.Decide(input, new AdmissionRequest(AdmissionRole.Reviewer, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Wait>();
        review.Why.ShouldContain("waiting for a review slot: 2 of 2");
        review.Why.ShouldContain("se1-fix-pilot-911");
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Fixer, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Wait>();
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Worker, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Admit>();

        // One ends: the next starts.
        Admission.Decide(input with { Sessions = [input.Sessions[0]] }, new AdmissionRequest(AdmissionRole.Reviewer, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Admit>();
        // 0 is no limit.
        Admission.Decide(input with { ReviewLimit = 0 }, new AdmissionRequest(AdmissionRole.Reviewer, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void TheGatesAreAskedInOrderAndTheFirstThatWaitsIsWhatAStartIsTold()
    {
        // #937: the waits are one ordered list. A starved machine with its Opus cap full says memory, the earlier gate, and the Opus cap once
        // memory is back.
        const long Gb = 1024L * 1024 * 1024;
        var full = new AdmissionInput([new FleetSession("DE1", "du1-tia1-worker", "opus")], [], 1, false) { FreeMemory = Gb / 2, MemoryFloor = Gb * 3 / 2 };
        var request = new AdmissionRequest(AdmissionRole.Worker, "opus", "DE1");

        Admission.Decide(full, request).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldStartWith("waiting for memory");
        Admission.Decide(full with { FreeMemory = Gb * 2 }, request).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldStartWith("waiting for an Opus slot");
        Admission.Decide(full with { FreeMemory = Gb * 2, OpusCap = 2 }, request).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void UnderTheMemoryFloorNothingStarts()
    {
        const long Gb = 1024L * 1024 * 1024;
        // A session of the node's runs: what it frees is what the next start waits for.
        var starved = new AdmissionInput([Reviewing("se1-pil895-teardown", AdmissionRole.Worker)], [], 3, false) { FreeMemory = Gb / 2, MemoryFloor = Gb * 3 / 2 };
        foreach (var role in new[] { AdmissionRole.Worker, AdmissionRole.Planner, AdmissionRole.Reviewer, AdmissionRole.Fixer })
        {
            Admission.Decide(starved, new AdmissionRequest(role, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldStartWith("waiting for memory: 0.5 GB available, 1.5 GB needed");
        }
        Admission.Decide(starved with { FreeMemory = Gb * 2 }, new AdmissionRequest(AdmissionRole.Reviewer, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Admit>();
        // A memory that was not read holds nothing back.
        Admission.Decide(starved with { FreeMemory = null }, new AdmissionRequest(AdmissionRole.Worker, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Admit>();
        // Nothing of the node's running: nothing would free memory, so a start goes whatever it is (as the job queue's head does).
        Admission.Decide(starved with { Sessions = [] }, new AdmissionRequest(AdmissionRole.Worker, "sonnet", "SE1")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void OfFlightsThatEachHoldTheRepoAlreadyOnlyTheFirstGoesAndTheOthersWaitForIt()
    {
        // Released from a hold together, each with a leg done: each held the repo and each was admitted, five at once (SE1, 2026-11-09).
        var input = Repo(
            Flight("PIL895", "pilot", AdmissionPhase.Flying, age: 0),
            Flight("PIL891", "pilot", AdmissionPhase.Flying, age: 5),
            Flight("PIL893", "pilot", AdmissionPhase.InReview, age: 10),
            Flight("TIA9", "tianwen", AdmissionPhase.Flying, age: 20));

        Admission.Decide(input, Start("PIL895")).ShouldBeOfType<AdmissionDecision.Admit>();
        var waits = Admission.Decide(input, Start("PIL891")).ShouldBeOfType<AdmissionDecision.Wait>();
        waits.Why.ShouldContain("PIL895 goes first");
        waits.Why.ShouldContain("one flight per repo");
        Admission.Decide(input, Start("PIL893")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("PIL895");
        // Another repo is its own turn.
        Admission.Decide(input, Start("TIA9")).ShouldBeOfType<AdmissionDecision.Admit>();
        // With the mode off, every holder goes as before.
        Admission.Decide(input with { OneFlightPerRepo = false }, Start("PIL891")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void AHoldingFlightIsNeverTheFirstHolderSoTheFlightItWaitsForStillGoes()
    {
        // PIL12 is held with its plane up, waiting for PIL15's package, and outranks it (Urgent, which the ranking puts before the
        // flights others wait for): were it a candidate, PIL15 would wait for the flight that waits for it. PIL15 goes.
        var input = Repo(
            Holding("PIL12", "pilot", waits: new FlightWait("DE1", "PIL15", WaitKind.Package)) with { Level = Pilot.Contracts.IssuePriority.Urgent, Since = T0 },
            Flight("PIL15", "pilot", AdmissionPhase.Flying, age: 30) with { Level = Pilot.Contracts.IssuePriority.Low });
        Admission.Decide(input, Start("PIL15")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void APriorityFlightIsOutsideTheOneHolderRule()
    {
        // PIL2 is a priority flight and the older holder, so it would rank first; it is outside the rule, so PIL1 does not wait for it.
        var input = Repo(Flight("PIL2", "pilot", AdmissionPhase.Flying, age: 0) with { Priority = true }, Flight("PIL1", "pilot", AdmissionPhase.Flying, age: 5));
        Admission.Decide(input, Start("PIL1")).ShouldBeOfType<AdmissionDecision.Admit>();
        Admission.Decide(input, Start("PIL2")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void AHeldAskingFlightWithNobodyElseReadyOnTheRepoGetsADecision()
    {
        // PIL1 waits for PIL2 (another repo), holds no repo, and nobody on pilot wants it: the set of flights wanting the repo is empty.
        var input = Repo(Flight("PIL1", "pilot", AdmissionPhase.Held, waits: new FlightWait("DE1", "DIR2", WaitKind.Connection)), Flight("DIR2", "DIR.Lib", AdmissionPhase.Flying));
        Should.NotThrow(() => Admission.Decide(input, Start("PIL1")));
    }

    [Fact]
    public void AHeldAskingFlightWhoseOnlyReadyNeighbourOnTheRepoIsPriorityGetsADecision()
    {
        // PIL2 is Ready on the repo but a priority flight, so it is outside the wanting set; PIL1 (held, asking) is not Ready either. The set
        // is empty and nobody holds the repo: this threw (First() of nothing) before the fix. A priority asker never reaches RepoVerdict.
        var input = Repo(
            Flight("PIL1", "pilot", AdmissionPhase.Held, waits: new FlightWait("DE1", "DIR2", WaitKind.Connection)),
            Flight("PIL2", "pilot", AdmissionPhase.Ready) with { Priority = true },
            Flight("DIR2", "DIR.Lib", AdmissionPhase.Flying));
        Admission.Decide(input, Start("PIL1")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void ACycleWhoseWantingSetIsEmptyMakesTheAskingFlightWaitOnTheHolder()
    {
        // PIL1 (held, asking) waits for PIL2, which holds the repo and waits for PIL1: a cycle with no flight wanting the repo.
        var input = Repo(
            Flight("PIL1", "pilot", AdmissionPhase.Held, waits: new FlightWait("DE1", "PIL2", WaitKind.Connection)),
            Holding("PIL2", "pilot", waits: new FlightWait("DE1", "PIL1", WaitKind.Connection)));
        Admission.Decide(input, Start("PIL1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldContain("PIL2");
    }

    // A review-next flight (#1521): its legs are done and its PR waits only for its review to start.
    private static FleetFlight ReviewNext(string code, string repo, int age = 0) => Flight(code, repo, AdmissionPhase.Ready, age: age) with { ReviewNext = true };

    [Fact]
    public void AYoungerReviewNextFlightGoesBeforeAnOlderReadyFlightsLegStart()
    {
        // The older flight has legs left, the younger only its review: the review is the step closest to landing.
        var input = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Ready, age: 0), ReviewNext("TIA2", "tianwen", age: 30));
        Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldBe("waiting for its turn on tianwen: TIA2 goes first (only its review is left)");
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void AYoungerReviewNextFlightGoesBeforeAYoungerPlanner()
    {
        var input = Repo(ReviewNext("TIA2", "tianwen", age: 10), Flight("TIA3", "tianwen", AdmissionPhase.Ready, age: 20));
        Admission.Decide(input, new AdmissionRequest(AdmissionRole.Planner, "opus", "DE1", "TIA3")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA2");
    }

    [Fact]
    public void AHigherLevelStillGoesBeforeAReviewNextFlight()
    {
        var input = Repo(ReviewNext("TIA1", "tianwen", age: 0), Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 30) with { Level = IssuePriority.High });
        Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldBe("waiting for its turn on tianwen: TIA2 goes first");
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void AFlightOthersDependOnStillGoesBeforeAReviewNextFlight()
    {
        // TIA3 is held and waits for TIA2's landing: TIA2 goes first with its dependent, ahead of the review-next TIA1.
        var input = Repo(ReviewNext("TIA1", "tianwen", age: 0), Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 30),
            Flight("TIA3", "other", AdmissionPhase.Held, waits: new FlightWait("DE1", "TIA2", WaitKind.Connection)));
        Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldBe("waiting for its turn on tianwen: TIA2 goes first (1 flight waits for it)");
    }

    [Fact]
    public void AWaitBehindAReviewNextFlightWithDependentsSaysBoth()
    {
        var input = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Ready, age: 0), ReviewNext("TIA2", "tianwen", age: 30),
            Flight("TIA3", "other", AdmissionPhase.Held, waits: new FlightWait("DE1", "TIA2", WaitKind.Connection)));
        Admission.Decide(input, Start("TIA1")).ShouldBeOfType<AdmissionDecision.Wait>().Why.ShouldBe("waiting for its turn on tianwen: TIA2 goes first (1 flight waits for it) (only its review is left)");
    }

    [Fact]
    public void APriorityFlightStaysOutsideTheReviewNextRule()
    {
        var input = Repo(ReviewNext("TIA1", "tianwen"), Flight("TIA2", "tianwen", AdmissionPhase.Ready, age: 30) with { Priority = true });
        Admission.Decide(input, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
    }

    [Fact]
    public void OrderPutsAReviewNextFlightFirstAfterLevelAndDependents()
    {
        var input = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Ready, age: 0), ReviewNext("TIA2", "tianwen", age: 30), Flight("TIA3", "tianwen", AdmissionPhase.Ready, age: 10));
        Admission.Order(input, "DE1", ["TIA1", "TIA3", "TIA2"]).ShouldBe(["TIA2", "TIA1", "TIA3"]);
    }

    [Fact]
    public void ASecondFlightOfTheRepoIsAdmittedWhileTheFirstsPlannerWaitsOnThePersonAndTheAnswersPlanFlightQueuesBehindAHolder()
    {
        // #1929: PIL1's planner asks the person, so its phase is Held (AdmissionPhases): TIA2 is admitted.
        var asks = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Held), Flight("TIA2", "tianwen", AdmissionPhase.Ready));
        Admission.Decide(asks, Start("TIA2")).ShouldBeOfType<AdmissionDecision.Admit>();
        // The answer's plan-flight asks as any start does: behind a holder it waits.
        var answered = Repo(Flight("TIA1", "tianwen", AdmissionPhase.Ready), Flight("TIA2", "tianwen", AdmissionPhase.Flying));
        Admission.Decide(answered, Start("TIA1")).ShouldBeOfType<AdmissionDecision.Wait>().Behind.ShouldBe("TIA2");
    }
}
