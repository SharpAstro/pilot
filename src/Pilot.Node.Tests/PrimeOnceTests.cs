using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight's issue (priority and labels) is read once per step and per change, not on every minute's sweep (#1403): the start gate
/// holds, so the same step is due every minute. Driven through <c>AdvanceAllAsync</c> and <c>RunAsync</c> on the in-memory node.
/// </summary>
public sealed class PrimeOnceTests : LegCommanderTestsBase
{
    public PrimeOnceTests()
    {
        _github.Issues[1] = "Planets";
        _flights.Trackers = new Trackers([new GitHubTracker(_github)]);
        _legs.Models = new RoleModels(new NodeSettings());
        _legs.GhBudget = new GhBudget(_clock);
        var outage = new TurnOutage(_state);
        outage.OpenLimit(_clock.GetUtcNow().AddDays(1), "the account's usage limit", _clock.GetUtcNow());
        _legs.Gate = new StartGate(_state, _clock) { Outage = outage };
    }

    private int Reads => _github.PriorityReads + _github.IssueLabelListReads;

    private Task<CommandResult> Run(string who) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.StartLeg, Target = Verbs.LegTarget("TIA1", "parser"), Who = who }, Ct);

    [Fact]
    public async Task AHeldStepIsReadOnceOverManySweeps()
    {
        await FlightWithTwoLegs();
        var before = Reads;

        await _legs.AdvanceAllAsync(Ct);
        var first = Reads;
        first.ShouldBeGreaterThan(before);
        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await _legs.AdvanceAllAsync(Ct);
        }

        Reads.ShouldBe(first);
    }

    [Fact]
    public async Task AWaitingPlannerIsReadOnce()
    {
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Planets"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        _state.UpdateFlight(_state.Flights().Single().Code, f => f with { Queued = "waiting for a slot" });
        var before = Reads;

        await _legs.AdvanceAllAsync(Ct);
        var first = Reads;
        first.ShouldBeGreaterThan(before);
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await _legs.AdvanceAllAsync(Ct);
        }

        Reads.ShouldBe(first);
    }

    [Fact]
    public async Task TheNodesOwnCommandForTheStepTheSweepJustPrimedDoesNotReadAgainAndAPersonsDoes()
    {
        await FlightWithTwoLegs();
        await _legs.AdvanceAllAsync(Ct);
        var primed = Reads;

        // The repeats are refused by the gate or the leg's state: what counts is the read made before that.
        await Run(LegWatch.Who);
        Reads.ShouldBe(primed, "RunQueuedCoreAsync takes the sweep's read of the same step");

        await Run("controller");
        var person = Reads;
        person.ShouldBeGreaterThan(primed, "a person's command reads afresh");
        await Run("controller");
        Reads.ShouldBeGreaterThan(person);
    }

    [Fact]
    public async Task AChangeTheNodeLearnsOfReadsAgain()
    {
        var flight = await FlightWithTwoLegs();
        await _legs.AdvanceAllAsync(Ct);
        var first = Reads;

        // The repo sweep saw the issue updated on GitHub.
        _state.PutIssues(flight.Repo, [new IssueRow { Repo = flight.Repo, Number = flight.Issue, Title = "Planets", UpdatedAt = _clock.GetUtcNow().AddMinutes(1), Flight = flight.Code }]);
        await _legs.AdvanceAllAsync(Ct);
        var second = Reads;
        second.ShouldBeGreaterThan(first);

        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBe(second, "the change is read once");

        // The node's own hold write drops the kept read too.
        _legs.ForgetPrime(flight.Code);
        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBeGreaterThan(second);
    }

    [Fact]
    public async Task APriorityTheNodeWroteItselfIsReadAgainAtTheNextSweep()
    {
        var flight = await FlightWithTwoLegs();
        await _legs.AdvanceAllAsync(Ct);
        var first = Reads;
        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBe(first, "kept while nothing changed");

        // A Projects v2 field edit leaves the issue's updatedAt alone: only the node's own note of the write tells the prime.
        _state.NotePriorityWritten(flight.Repo, flight.Issue);
        await _legs.AdvanceAllAsync(Ct);
        var second = Reads;
        second.ShouldBeGreaterThan(first);
        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBe(second, "the write is read once");
    }

    [Fact]
    public async Task AKeptReadIsTrustedForAtMostPrimeMaxAgeSoABoardEditInGitHubIsSeen()
    {
        await FlightWithTwoLegs();
        await _legs.AdvanceAllAsync(Ct);
        var first = Reads;

        _clock.Advance(LegCommander.PrimeMaxAge + TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        var second = Reads;
        second.ShouldBeGreaterThan(first);
        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBe(second, "read once per bound, not per sweep");
    }

    [Fact]
    public async Task AReadMadeWhileGitHubRefusesIsNotKeptAndTheRowKeepsWhatItHad()
    {
        var flight = await FlightWithTwoLegs();
        _state.UpdateFlight(flight.Code, f => f with { HumanVerification = true });
        var budget = new GhBudget(_clock);
        _legs.GhBudget = budget;
        budget.Saw(["api", "graphql"], 1, "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeTrue();
        var before = Reads;

        await _legs.AdvanceAllAsync(Ct);
        var first = Reads;
        first.ShouldBeGreaterThan(before);
        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBeGreaterThan(first, "a refused read answered nothing: the next sweep reads again");
        _state.Flights().Single().HumanVerification.ShouldBeTrue();

        // A primary refusal holds for UnknownReset even when points are read as left at once (#1305), so GitHub lets the node back in after it.
        _clock.Advance(GhBudget.UnknownReset + TimeSpan.FromSeconds(1));
        budget.Observe(5000, 5000, _clock.GetUtcNow().AddMinutes(30));
        await _legs.AdvanceAllAsync(Ct);
        var whole = Reads;
        await _legs.AdvanceAllAsync(Ct);
        Reads.ShouldBe(whole, "a whole read is kept");
    }

    [Fact]
    public async Task ALandedOrArchivedFlightKeepsNoPrime()
    {
        var flight = await FlightWithTwoLegs();
        await _legs.AdvanceAllAsync(Ct);
        _legs.HoldsPrime(flight.Code).ShouldBeTrue();

        _state.UpdateFlight(flight.Code, f => f with { State = FlightState.Landed });
        await _legs.AdvanceAllAsync(Ct);

        _legs.HoldsPrime(flight.Code).ShouldBeFalse("a landed flight's kept read and its time are both dropped");
    }

    [Fact]
    public async Task AnArchivedFlightKeepsNoPrime()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2po-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var flight = await FlightWithTwoLegs();
            await _legs.AdvanceAllAsync(Ct);
            _legs.HoldsPrime(flight.Code).ShouldBeTrue();

            _state.Archive = new FlightArchive(folder);
            _state.UpdateFlight(flight.Code, f => f with { State = FlightState.Landed });
            _state.ArchiveFlight(flight.Code);
            _state.Flights().ShouldNotContain(f => f.Code == flight.Code, "an archived flight leaves the live list");
            await _legs.AdvanceAllAsync(Ct);

            _legs.HoldsPrime(flight.Code).ShouldBeFalse("an archived flight's kept read and its time are both dropped");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }

    [Fact]
    public async Task ForgetPrimeDropsTheReadAndItsTime()
    {
        var flight = await FlightWithTwoLegs();
        await _legs.AdvanceAllAsync(Ct);
        _legs.HoldsPrime(flight.Code).ShouldBeTrue();

        _legs.ForgetPrime(flight.Code);

        _legs.HoldsPrime(flight.Code).ShouldBeFalse();
    }
}
