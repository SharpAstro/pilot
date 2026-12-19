using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A node open-pr refused because the flight changed while its GitHub and git calls were out (RefusalWays.Moved) is a wait: no miss, no latch,
/// no card, and the next sweep finds the PR its branch made meanwhile (#1982, COD128's Codecs#131). Bounded by StuckAfter, so a writer that
/// moves the flight on every sweep still rings. In memory on the fake clock: no process and no wall-clock wait.
/// </summary>
public sealed class MovedStepTests : ReviewTestsBase
{
    private int _writes;
    private int _writeCount;
    private Action<string>? _write;

    public MovedStepTests()
    {
        // The fake's CreateAsync awaits OnCall first: a writer there moves the flight while the create is out, as an investigator did on COD128.
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.CreateAsync) && _writeCount > 0 && _state.Flights().SingleOrDefault() is { } flight)
            {
                _writeCount--;
                _write?.Invoke(flight.Code);
            }
            return Task.CompletedTask;
        };
    }

    // A member Unmarked keeps, written for the next <paramref name="times"/> creates (int.MaxValue: every one).
    private void WritesTitle(int times)
    {
        _writeCount = times;
        _write = code => _state.UpdateFlight(code, f => f with { Title = $"moved {++_writes}" });
    }

    // GitHub does not show the PR its create made yet, so the next open creates again: what a writer that moves the flight at every create looks like.
    private void NotYetShown() => _github.Pr = null;

    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    private async Task<FlightRow> FlownOpenedByTheFinish(int moves)
    {
        NodeAdvances();
        var flight = await NewFlight("1", "parser");
        WritesTitle(moves);
        await Fly(flight, "parser");
        if (moves > 1)
        {
            NotYetShown();
        }
        return F(flight.Code);
    }

    [Fact]
    public async Task AFlightMovedUnderTheFinishsOpenWaitsAndTheNextSweepRecordsThePrItsBranchMade()
    {
        var flight = await FlownOpenedByTheFinish(1);

        flight.PullRequest.ShouldBeNull();
        _github.Created.Count.ShouldBe(1);
        StepCards().ShouldBeEmpty();
        _legs.LatchedOf(flight.Code).ShouldBeNull();
        _legs.MissedOnceOf(flight.Code).ShouldBeNull();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        F(flight.Code).PullRequest.ShouldBe(71);
        _github.Created.Count.ShouldBe(1);
        F(flight.Code).Review.ShouldNotBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task MovedOnTwoSweepsInARowRingsNothingAndTheThirdSweepOpens()
    {
        var flight = await FlownOpenedByTheFinish(3);

        for (var i = 0; i < 2; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await _legs.AdvanceAllAsync(Ct);
            NotYetShown();
            F(flight.Code).PullRequest.ShouldBeNull();
            StepCards().ShouldBeEmpty();
            _legs.LatchedOf(flight.Code).ShouldBeNull();
            _legs.MissedOnceOf(flight.Code).ShouldBeNull();
        }

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, flight.Code);

        F(flight.Code).PullRequest.ShouldNotBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task MovedOnEverySweepPastStuckAfterRingsAtTheSecondMissAfterIt()
    {
        var flight = await FlownOpenedByTheFinish(int.MaxValue);
        StepCards().ShouldBeEmpty();

        // Within the bound it is a wait.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        NotYetShown();
        StepCards().ShouldBeEmpty();

        // Past it the refusal counts as a miss again: the first is noted, the second rings.
        _clock.Advance(_legs.StuckAfter + TimeSpan.FromMinutes(1));
        await _legs.AdvanceAllAsync(Ct);
        NotYetShown();
        _legs.MissedOnceOf(flight.Code).ShouldNotBeNull();
        StepCards().ShouldBeEmpty();

        await _legs.AdvanceAllAsync(Ct);
        StepCards().ShouldHaveSingleItem().Title.ShouldContain("could not open its PR");
        _legs.LatchedOf(flight.Code).ShouldNotBeNull();
    }

    [Fact]
    public async Task AnOpenPrAskedByTheControllerWhileTheFlightIsWrittenCarriesTheMovedWay()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        WritesTitle(1);

        var result = await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBe(RefusalWays.Moved);
        result.Error.ShouldNotBeNull().ShouldContain("changed while GitHub and git were being asked");
        RefusalWays.Is(result.Way).ShouldBeTrue();
    }

    [Fact]
    public async Task TheNodesOwnMarksWrittenWhileTheCreateIsOutAreNoChange()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        _writeCount = 1;
        _write = code => _state.UpdateFlight(code, f => f with
        {
            InvestigatorHold = "c18",
            CiWaitSince = _clock.GetUtcNow(),
            CiWaitWhy = "CI full (16 of 16 in use)",
        });

        var result = await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");

        result.Error.ShouldBeNull();
        result.Way.ShouldBeNull();
        F(flight.Code).PullRequest.ShouldNotBeNull();
        _github.Created.Count.ShouldBe(1);
    }
}
