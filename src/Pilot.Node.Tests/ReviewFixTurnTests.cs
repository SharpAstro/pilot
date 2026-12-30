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
        await _github.LabelHoldReached.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await Sweep();

        TheOtherStartedNothing();
        held.SetResult();
        (await verdict).Error.ShouldBeNull();
        await Started(_legs, flight.Code);

        Parser().State.ShouldBe(LegState.Flying, $"queued: {F(flight.Code).Queued}");
        Parser().ReviewGoArounds.ShouldBe(1);
        F(flight.Code).Review.ShouldNotBeNull().FixDue.ShouldBeNull();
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
        Other().Queued.ShouldNotBeNull().ShouldContain("TIA1 holds it (its review's fix starts next)");
        NotesLeg().Validation.ShouldBe(LegValidation.Pending);
        var validator = NotesLeg().Validator.ShouldNotBeNull();
        await Sweep();
        TheOtherStartedNothing();

        (await Run(Verbs.ValidateLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), validator, "go")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);

        NotesLeg().State.ShouldBe(LegState.Flying, $"queued: {NotesLeg().Queued}");
        F(flight.Code).Review.ShouldNotBeNull().FixDue.ShouldBeNull();
        await Sweep();
        TheOtherStartedNothing();
    }

    private bool? Due() => F("TIA1").Review.ShouldNotBeNull().FixDue;

    private async Task TheOtherGoes()
    {
        Due().ShouldBeNull();
        await Sweep();
        Other().State.ShouldBe(LegState.Flying, $"queued: {Other().Queued}");
    }

    private async Task Verdict(FlightRow flight, string verdict, string report)
    {
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), verdict, report)).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
    }

    private async Task<FlightRow> NotesPlanned()
    {
        var flight = await ReviewingWithAnotherQueued();
        await Verdict(flight, "pass", Notes);
        Due().ShouldBe(true);
        return flight;
    }

    [Fact]
    public async Task AFindingsCardAtTheLegsCapGivesTheTurnUp()
    {
        var flight = await ReviewingWithAnotherQueued();
        _state.PutLeg(Parser() with { ReviewGoArounds = LegCommander.MaxReviewGoArounds });

        await Verdict(flight, "changes", Findings);

        Open().ShouldContain(c => c.Kind == LegCommander.ReviewChanges);
        await TheOtherGoes();
    }

    [Fact]
    public async Task AHeldReviewLoopGivesTheTurnUp()
    {
        var flight = await ReviewingWithAnotherQueued();
        _state.UpdateFlight(flight.Code, f => f with
        {
            ReviewRounds = [.. Enumerable.Range(1, ReviewConvergence.RunawayRounds - 1).Select(i => new ReviewRound { Round = i, Verdict = ReviewState.Changes, Findings = "" })],
        });

        await Verdict(flight, "changes", Findings);

        Open().ShouldContain(c => c.Kind == LegCommander.ReviewLoopKind);
        await TheOtherGoes();
    }

    [Fact]
    public async Task TheNotesCapCardGivesTheTurnUp()
    {
        var flight = await ReviewingWithAnotherQueued();
        foreach (var i in Enumerable.Range(1, LegCommander.MaxReviewNotesLegs))
        {
            _state.PutLeg(Parser() with { Name = $"{LegCommander.ReviewNotesLeg}-{i}", Order = i + 1 });
        }

        await Verdict(flight, "pass", Notes);

        Open().ShouldContain(c => c.Kind == LegCommander.ReviewNotesCapKind);
        await TheOtherGoes();
    }

    [Fact]
    public async Task ARemovedNotesLegAndTheNotesUnmadeCardGiveTheTurnUp()
    {
        var flight = await NotesPlanned();
        (await Run(Verbs.RemoveLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), "controller", "not now")).Error.ShouldBeNull();
        Due().ShouldBeNull();

        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review is { } r ? r with { FixDue = true } : null });
        await _legs.SettleNodeHoldAsync(flight.Code, F(flight.Code).Holding.ShouldNotBeNull().Since, Ct);

        Open().ShouldContain(c => c.Kind == LegCommander.NotesUnmadeKind);
        await TheOtherGoes();
    }

    [Fact]
    public async Task AClearedHoldGivesTheTurnUp()
    {
        var flight = await NotesPlanned();
        (await Run(Verbs.Clear, Verbs.FlightTarget(flight.Code), "controller", "land it")).Error.ShouldBeNull();

        await Sweep();

        Other().State.ShouldBe(LegState.Flying, $"queued: {Other().Queued}");
    }

    [Fact]
    public async Task TheOwnersHoldGivesTheTurnUp()
    {
        var flight = await NotesPlanned();
        _state.UpdateFlight(flight.Code, f => f with { OnHold = new FlightOnHold { Reason = "wait", Since = DateTimeOffset.UtcNow, By = "du1" } });

        await Sweep();

        Other().State.ShouldBe(LegState.Flying, $"queued: {Other().Queued}");
    }

    [Fact]
    public async Task AWorkerThatDoesNotStartGivesTheTurnUp()
    {
        var flight = await ReviewingWithAnotherQueued();
        _workers.Fail = new InvalidOperationException("claude refused");

        // The command answers with what the start said; the verdict is kept.
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", Findings)).Error.ShouldBe("claude refused");
        await Started(_legs, flight.Code);
        _workers.Fail = null;

        Parser().State.ShouldBe(LegState.Done);
        await TheOtherGoes();
    }

    [Fact]
    public async Task ANoGoGivesTheTurnUp()
    {
        var flight = await NotesPlanned();
        await Sweep();
        var validator = NotesLeg().Validator.ShouldNotBeNull();

        (await Run(Verbs.ValidateLeg, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), validator, "no-go", "the file is gone")).Error.ShouldBeNull();

        await TheOtherGoes();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AValidatorThatStopsWithoutAnAnswerGivesTheTurnUp(bool failed)
    {
        var flight = await NotesPlanned();
        await Sweep();
        var job = NotesLeg().ValidatorJob.ShouldNotBeNull();
        var watch = new LegWatch(_state, (c, _) => Task.FromResult(_state.Complete(c, null)), _clock);
        if (failed)
        {
            _state.PutSession(new SessionRow
            {
                Id = job, SessionId = job + "-0000-4000-8000-000000000000", Name = NotesLeg().Validator.ShouldNotBeNull(), Kind = SessionKind.Background, Cwd = "/work/tia1",
                Role = SessionRole.AdHoc, Flight = flight.Code, State = SessionState.Failed, ContextTokens = 1_000, ContextWindow = 200_000, SpendWeighted = 0, Model = "claude-opus-5-5",
                Account = "a@example.org", StartedAt = _clock.GetUtcNow(), LastRequestAt = _clock.GetUtcNow(), LastResponseAt = _clock.GetUtcNow(),
            });
        }

        // With no session row the node starts it once more before it rings.
        foreach (var _ in Enumerable.Range(0, failed ? 1 : 2))
        {
            _clock.Advance(TimeSpan.FromMinutes(10));
            await watch.LookAsync(Ct);
        }

        Open().ShouldContain(c => c.Kind == LegWatch.ValidationStalled);
        await TheOtherGoes();
    }

    [Fact]
    public async Task ALatchedStepGivesTheTurnUp()
    {
        await NotesPlanned();
        _state.PutLeg(NotesLeg() with { Validation = LegValidation.Go });
        var pr = _github.PrOrThrow;
        _github.DisarmFails = "GitHub refused";

        // The take-back a start makes is refused twice running: the step is latched.
        foreach (var _ in Enumerable.Range(0, 2))
        {
            _github.AutoMergeArmed.Enqueue((pr.Number, pr.Head, "squash"));
            await Sweep();
        }

        _legs.LatchedOf("TIA1").ShouldNotBeNull();
        await TheOtherGoes();
    }

    [Fact]
    public async Task ALegHeldForAPackageGivesTheTurnUp()
    {
        await NotesPlanned();
        _state.PutLeg(NotesLeg() with { Hold = new PackageWait { Id = "SharpAstro.DIR", Line = "1.0", Producer = "DIR1", Since = DateTimeOffset.UtcNow } });

        await Sweep();

        Other().State.ShouldBe(LegState.Flying, $"queued: {Other().Queued}");
    }

    [Fact]
    public async Task ALegHeldForAnUnblockerGivesTheTurnUp()
    {
        await NotesPlanned();
        _state.PutLeg(NotesLeg() with { State = LegState.Failed, Worker = "du1-tia1-review-notes" });

        await _legs.HoldForUnblockerAsync($"TIA1/{LegCommander.ReviewNotesLeg}", "TIA2", Ct);

        await TheOtherGoes();
    }

    [Fact]
    public async Task ALegHeldForAFollowUpGivesTheTurnUp()
    {
        var flight = await NotesPlanned();
        _state.PutLeg(NotesLeg() with { State = LegState.Failed, Worker = "du1-tia1-review-notes" });
        _state.UpdateFlight(flight.Code, f => f with { RepoFollowUps = [new CrossRepoFollowUp { Repo = "SharpAstro/DIR.Lib", Issue = 5, Title = "a fix", Package = true, Flight = "TIA2" }] });

        (await Run(Verbs.HoldForFollowUp, Verbs.LegTarget(flight.Code, LegCommander.ReviewNotesLeg), "controller")).Error.ShouldBeNull();

        await TheOtherGoes();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task APausedPlanGivesTheTurnUpAndTheLegPlannedLaterKeepsItAgain(bool outage)
    {
        var flight = await ReviewingWithAnotherQueued();
        var pr = _github.PrOrThrow;
        _github.AutoMergeArmed.Enqueue((pr.Number, pr.Head, "squash"));
        _github.DisarmFailure = outage
            ? new GitHubUnreachableException("gh could not turn auto-merge off")
            : new RateLimitedException("gh could not turn auto-merge off: API rate limit exceeded", _clock.GetUtcNow().AddMinutes(25));

        await Verdict(flight, "pass", Notes);

        _state.Legs(flight.Code).ShouldNotContain(l => l.Name == LegCommander.ReviewNotesLeg);
        Due().ShouldBeNull();

        _github.DisarmFailure = null;
        _clock.Advance(TimeSpan.FromMinutes(30));
        await _legs.SettleNodeHoldAsync(flight.Code, F(flight.Code).Holding.ShouldNotBeNull().Since, Ct);

        NotesLeg().State.ShouldBe(LegState.Planned);
        Due().ShouldBe(true);
    }

    private LegCommander Restarted()
    {
        var options = new NodeOptions(Path.Combine(_root, "node2.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        return new LegCommander(_state, _workers, new FakeChecks(), _github, _git, new Planes(_git), _flights, options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
            Models = _legs.Models,
        };
    }

    [Fact]
    public async Task ARestartBeforeTheRoundRaisesTheCardAtTheFirstSweepAndTheOtherGoes()
    {
        var flight = await ReviewingWithAnotherQueued();
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review is { } r ? r with { State = ReviewState.Changes, Report = Findings, FixDue = true } : null });

        var restarted = Restarted();
        await restarted.AdvanceAllAsync(Ct);
        await Started(restarted, "TIA2");

        Open().Single(c => c.Kind == LegCommander.ReviewChanges).Detail.ShouldNotBeNull().ShouldContain("the parser drops a token");
        Due().ShouldBeNull();
        await restarted.AdvanceAllAsync(Ct);
        await Started(restarted, "TIA2");
        Other().State.ShouldBe(LegState.Flying, $"queued: {Other().Queued}");
    }

    [Fact]
    public async Task ARestartBeforeTheNotesLegLetsTheOtherGoAndTheHoldsSettlingPlansTheLeg()
    {
        var flight = await NotesPlanned();
        _state.RemoveLeg(flight.Code, LegCommander.ReviewNotesLeg);

        var restarted = Restarted();
        await restarted.AdvanceAllAsync(Ct);
        await Started(restarted, "TIA2");
        Due().ShouldBeNull();
        await restarted.SettleNodeHoldAsync(flight.Code, F(flight.Code).Holding.ShouldNotBeNull().Since, Ct);

        NotesLeg().State.ShouldBe(LegState.Planned);
    }
}
