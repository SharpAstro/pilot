using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// From a review's verdict until the worker of its fix has started, the reviewed flight keeps the repo's turn (pilot #2134): one flight
/// per repo, TIA1's review says changes or passes with notes, and TIA2's leg waits for the repo meanwhile.
/// </summary>
public sealed class ReviewFixTurnTests : ReviewTestsBase
{
    private const string Findings = "## Blocking\n- the parser drops a token";

    private const string Notes = "## Not blocking\n- rename the token";

    /// <summary>TIA1's PR is open and its reviewer working; TIA2's planned leg waits for the repo TIA1's review holds.</summary>
    private async Task<FlightRow> ReviewingWithAnotherQueued()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        await NewFlight("2", "other");
        (await Run(Verbs.StartLeg, Verbs.LegTarget("TIA2", "other"), "controller")).Error.ShouldBeNull();
        Other().Queued.ShouldNotBeNull().ShouldContain("TIA1 holds it");
        return flight;
    }

    private LegRow Parser() => _state.Legs("TIA1").Single(l => l.Name == "parser");

    private LegRow NotesLeg() => _state.Legs("TIA1").Single(l => l.Name == LegCommander.ReviewNotesLeg);

    private LegRow Other() => _state.Legs("TIA2").Single(l => l.Name == "other");

    private async Task Sweep()
    {
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, "TIA1");
        await Started(_legs, "TIA2");
    }

    private void TheOtherStartedNothing()
    {
        Other().State.ShouldBe(LegState.Planned);
        _workers.Started.Select(w => w.Name).ShouldNotContain("du1-tia2-other");
    }

    [Fact]
    public async Task AChangesVerdictKeepsTheTurnWhileItsMarksAreWrittenAndTheFixRoundStartsAtOnce()
    {
        var flight = await ReviewingWithAnotherQueued();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _github.LabelHold = held.Task;
        _github.LabelHoldOn = 1;

        var verdict = Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", Findings);
        await _github.LabelHoldReached.Task.WaitAsync(TimeSpan.FromMinutes(1), Ct);
        await Sweep();

        TheOtherStartedNothing();
        held.SetResult();
        (await verdict).Error.ShouldBeNull();
        await Started(_legs, flight.Code);

        Parser().State.ShouldBe(LegState.Flying, $"queued: {F(flight.Code).Queued}");
        Parser().ReviewGoArounds.ShouldBe(1);
        TheOtherStartedNothing();
    }

    [Fact]
    public async Task APassWithNotesKeepsTheTurnWhileTheNotesLegIsPlannedAndValidatedAndItsWorkerStartsNext()
    {
        var flight = await ReviewingWithAnotherQueued();

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Notes)).Error.ShouldBeNull();
        NotesLeg().State.ShouldBe(LegState.Planned);
        await Sweep();

        TheOtherStartedNothing();
        NotesLeg().Validation.ShouldBe(LegValidation.Pending);
        var validator = NotesLeg().Validator.ShouldNotBeNull();
        await Sweep();
        TheOtherStartedNothing();

        (await Run(Verbs.ValidateLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), validator, "go")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);

        NotesLeg().State.ShouldBe(LegState.Flying, $"queued: {NotesLeg().Queued}");
        await Sweep();
        TheOtherStartedNothing();
    }
}
