using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1436: the one rule for a flight review's label. Once a verdict is in, a leg still planned or flying (a review-notes leg after a pass
/// with notes, a leg sent round with the findings) makes it <c>pilot: fixing</c>, as the PR changes again before it merges; passed and
/// changes are for a PR with nothing being made. Pure: rows only.
/// </summary>
public sealed class FixingLabelTests
{
    private static ReviewRow Review(ReviewState state, string? over = null) =>
        new() { State = state, Reviewer = "du1-pil1-review", StartedAt = DateTimeOffset.UnixEpoch, LabelOverride = over };

    private static LegRow Leg(LegState state, string name) => new() { Flight = "PIL1", Name = name, Order = 1, Goal = "g", DoneWhen = "d", State = state };

    [Theory]
    [InlineData(ReviewState.Passed, LegState.Done, PilotMarks.Passed)]
    [InlineData(ReviewState.Passed, LegState.Planned, PilotMarks.Fixing)]
    [InlineData(ReviewState.Passed, LegState.Flying, PilotMarks.Fixing)]
    [InlineData(ReviewState.Changes, LegState.Done, PilotMarks.Changes)]
    [InlineData(ReviewState.Changes, LegState.Flying, PilotMarks.Fixing)]
    [InlineData(ReviewState.Changes, LegState.Failed, PilotMarks.Changes)]
    [InlineData(ReviewState.Reviewing, LegState.Planned, PilotMarks.Reviewing)]
    public void TheLabelIsFixingWhileALegMakesWhatTheVerdictLeft(ReviewState state, LegState second, string label)
    {
        LegRow[] legs = [Leg(LegState.Done, "parser"), Leg(second, "review-notes")];

        PrMarks.VerdictLabel(Review(state), legs).ShouldBe(label);
        PrMarks.Intended(Review(state), legs).Label.ShouldBe(label);
    }

    [Fact]
    public void APassGivenOverALegAlreadyFlyingReadsPassedAndALegStartedAfterItReadsFixing()
    {
        // PIL483: a PR review's approve passes the flight over the fix round under way, so that round's leg is no fix of the pass.
        var verdict = DateTimeOffset.UnixEpoch.AddHours(1);
        var passed = Review(ReviewState.Passed) with { FinishedAt = verdict };

        PrMarks.VerdictLabel(passed, [Leg(LegState.Flying, "parser") with { StartedAt = verdict.AddMinutes(-10) }]).ShouldBe(PilotMarks.Passed);
        PrMarks.VerdictLabel(passed, [Leg(LegState.Done, "parser"), Leg(LegState.Flying, "review-notes") with { StartedAt = verdict.AddMinutes(2) }]).ShouldBe(PilotMarks.Fixing);
        // A changes verdict counts any leg left: the round sent with its findings is its fix.
        PrMarks.VerdictLabel(Review(ReviewState.Changes) with { FinishedAt = verdict }, [Leg(LegState.Flying, "parser") with { StartedAt = verdict.AddMinutes(-10) }]).ShouldBe(PilotMarks.Fixing);
    }

    [Fact]
    public void AChangesVerdictALegFinishedAfterReadsAddressedAndOneFinishedBeforeItReadsChanges()
    {
        // #469: tianwen #1873's fix was pushed after its leg's last go-around, no review followed, and the PR still read changes.
        var verdict = DateTimeOffset.UnixEpoch.AddHours(1);
        var changes = Review(ReviewState.Changes) with { FinishedAt = verdict };

        PrMarks.VerdictLabel(changes, [Leg(LegState.Done, "parser") with { FinishedAt = verdict.AddMinutes(40) }]).ShouldBe(PilotMarks.Addressed);
        PrMarks.Intended(changes, [Leg(LegState.Done, "parser") with { FinishedAt = verdict.AddMinutes(40) }]).ShouldBe(("failure", PilotMarks.Addressed));
        // The leg that was reviewed finished before the verdict: nothing has answered it.
        PrMarks.VerdictLabel(changes, [Leg(LegState.Done, "parser") with { FinishedAt = verdict.AddMinutes(-5) }]).ShouldBe(PilotMarks.Changes);
        // A leg still making the changes is fixing, whatever an earlier leg did.
        PrMarks.VerdictLabel(changes, [Leg(LegState.Done, "parser") with { FinishedAt = verdict.AddMinutes(40) }, Leg(LegState.Flying, "review-notes")]).ShouldBe(PilotMarks.Fixing);
        // A fresh review reads, and its own verdict decides again.
        PrMarks.VerdictLabel(Review(ReviewState.Reviewing), [Leg(LegState.Done, "parser") with { FinishedAt = verdict.AddMinutes(40) }]).ShouldBe(PilotMarks.Reviewing);
        PilotMarks.LabelStyle(PilotMarks.Addressed).Description.ShouldContain("no review has read them yet");
    }

    [Fact]
    public void ALabelThePrsStateCallsForStillWinsAndTheStatusKeepsTheVerdict() =>
        PrMarks.Intended(Review(ReviewState.Passed, PilotMarks.Conflicts), [Leg(LegState.Planned, "review-notes")]).ShouldBe(("success", PilotMarks.Conflicts));

    [Fact]
    public void TheFixingLabelIsMadeInARepoAsTheOtherPilotLabelsAre() =>
        PilotMarks.LabelStyle(PilotMarks.Fixing).Description.ShouldContain("making the changes or notes");
}
