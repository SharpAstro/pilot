using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1235: PIL1229's review blocked three rounds on a sentence of the PR body its worker had already corrected in the leg's finish report.
/// The reviewer's brief gives each leg's report as the node has it now, says the body's leg lines are made from those reports, and names a body
/// that lags a report as the node's lag, not the worker's point.
/// </summary>
public sealed class ReviewBriefReportTests
{
    private static readonly FlightRow Flight = new()
    {
        Code = "PIL1229", Repo = "pilot", RepoPath = "/r/pilot", Issue = 1229, Branch = "flight/pil1229", Worktree = "/w/PIL1229",
        Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UnixEpoch,
    };

    [Fact]
    public void TheReviewerReadsEachLegsCurrentReportAndABodyThatLagsItIsTheNodesLag()
    {
        LegRow[] legs =
        [
            new() { Flight = "PIL1229", Name = "autopilot-default-and-count", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done,
                Report = "this flight refuses none of the watchtower's presses: 0 of its 1,771 closings\nmore lines" },
            new() { Flight = "PIL1229", Name = "two", Order = 2, Goal = "g2", DoneWhen = "d2", State = LegState.Done },
        ];

        var brief = Briefs.Review(Flight, legs, new Briefs.PlaneState("", ""), "pilot");

        brief.ShouldContain("  Its finish report now: this flight refuses none of the watchtower's presses: 0 of its 1,771 closings");
        brief.ShouldNotContain("more lines");
        brief.ShouldContain("The PR body's line for each leg is that leg's finish report");
        brief.ShouldContain("A body that lags the report is the node's lag (answer it `node's own`), not the worker's point.");
    }

    // pilot #1699: CI that is pending or running is a status, never a finding; the line sits before the first-review and re-review split.
    [Fact]
    public void TheReviewerIsToldPendingCiIsAStatusNeverAFinding()
    {
        var brief = Briefs.Review(Flight, [], new Briefs.PlaneState("", ""), "pilot");

        brief.ShouldContain(Briefs.CiStatusRule);
        Briefs.CiStatusRule.ShouldContain("never a finding");
    }

    [Fact]
    public void TheReReviewBriefCarriesTheCiStatusRuleToo()
    {
        var last = new ReviewRound { Round = 1, Head = "abc1234", Verdict = ReviewState.Changes, Findings = "## Blocking\n- a (src/A.cs:1)\n" };

        var brief = Briefs.Review(Flight, [], new Briefs.PlaneState("", ""), "pilot", again: new Briefs.ReReview(last, new Briefs.PlaneState("", "")));

        brief.ShouldContain("This is round 2");
        brief.ShouldContain(Briefs.CiStatusRule);
    }
}
