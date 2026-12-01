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
}
