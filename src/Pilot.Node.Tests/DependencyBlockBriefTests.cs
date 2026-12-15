using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1552 defect 1: a leg whose check cannot pass until a dependency's repo changes and releases is told the way through
/// (a `--package` follow-up, then `leg finish failed`), and the unrelated-failure rule no longer reads as that way.
/// </summary>
public sealed class DependencyBlockBriefTests
{
    private static readonly FlightRow Flight = new()
    {
        Code = "PIL9", Repo = "pilot", RepoPath = "/r/pilot", Issue = 9, Branch = "flight/pil9", Worktree = "/w/PIL9", Base = "origin/main",
        State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private static readonly LegRow Leg = new() { Flight = "PIL9", Name = "one", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned };

    [Fact]
    public void TheWorkerBriefNamesTheBlockedOnADependencyLine()
    {
        var brief = Briefs.For(Flight, Leg, [Leg]);

        brief.ShouldContain("cannot pass until another repo changes and releases");
        brief.ShouldContain("follow-up <owner/name> --package");
        brief.ShouldContain("leg finish failed` naming the issue it opened");
        brief.ShouldContain("do not work round the dependency's bug");
        brief.ShouldContain("The node then holds the leg itself");
        brief.ShouldContain("rings nobody");
    }

    [Fact]
    public void ThePlannerBriefRecordsANeededChangeInAnotherRepoWithPackageBeforeTheLegsAreLaid()
    {
        var brief = Briefs.Plan(Flight, [], "pilot");

        brief.ShouldContain("is never laid as a step of a leg");
        brief.ShouldContain("follow-up <owner/name> --package --title");
        brief.ShouldContain("before the first `leg plan`");
        brief.ShouldContain("the first bumping the pin, and name the other flight in the planned summary");
        brief.ShouldContain("recorded without --package");
    }

    [Fact]
    public void WorkerAndReviewerSayWhichRepoWaitsForWhichAndWhenEachFlightIsMade()
    {
        foreach (var brief in new[] { Briefs.For(Flight, Leg, [Leg]), Briefs.Review(Flight, [Leg], new Briefs.PlaneState("", ""), "pilot") })
        {
            brief.ShouldContain("makes that repo's flight at once and holds this flight until its package is out");
            brief.ShouldContain("next leg bumps the pin");
            brief.ShouldContain("Without it the follow-up's flight is made when this flight lands");
            brief.ShouldContain("only when this flight cannot land without it");
        }
    }

    [Fact]
    public void TheUnrelatedFailureRuleSaysWhatADependencyBugDoesInsteadOnItsOwn()
    {
        var rule = Briefs.UnrelatedFailureRule("pilot");

        rule.ShouldContain("A check failing on a bug in a dependency is not this case");
        rule.ShouldContain("it is recorded with `follow-up <owner/name>` and the package switch, then `leg finish failed`, not with `gh issue create`");
    }

    [Fact]
    public void AResumedWorkerOfALegHeldForAnUnblockerOfAnotherRepoIsToldToBumpThePinNotMergeMain()
    {
        var other = $"{LegCommander.HeldForUnblockerLead}PIL1: a fix in tianwen{LegCommander.OtherRepoMarker}(pdf-viewer); it is not in this plane";
        var same = $"{LegCommander.HeldForUnblockerLead}PIL1: the next worker merges origin/main before its first step, as PIL1 lands first";
        var held = Leg with { Worker = "du1-pil9-one", Report = other };

        var brief = Briefs.For(Flight, held, [held], resumed: other);
        var sameBrief = Briefs.For(Flight, held with { Report = same }, [held], resumed: same);

        brief.ShouldContain("## Resumed after a hold for an unblocker");
        brief.ShouldContain("bumping the pin to that version");
        brief.ShouldNotContain("Merge origin/main before your first step");
        sameBrief.ShouldContain("Merge origin/main before your first step");
        sameBrief.ShouldNotContain("bumping the pin to that version");
    }
}
