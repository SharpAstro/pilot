using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Whose words on GitHub count (<see cref="RepoVoices"/>), and that every brief of a session that reads GitHub itself says so.</summary>
public sealed class RepoVoicesTests
{
    [Theory]
    [InlineData("OWNER", true)]
    [InlineData("MEMBER", true)]
    [InlineData("COLLABORATOR", true)]
    [InlineData("CONTRIBUTOR", false)]
    [InlineData("FIRST_TIMER", false)]
    [InlineData("FIRST_TIME_CONTRIBUTOR", false)]
    [InlineData("MANNEQUIN", false)]
    [InlineData("NONE", false)]
    [InlineData("member", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void TheOwnerMembersAndCollaboratorsHaveASay(string? association, bool say) => RepoVoices.HaveASay(association).ShouldBe(say);

    [Fact]
    public void ThePlannersAndTheReviewersAreToldWhoseWordsDecide()
    {
        var github = new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "/r", Issue = 1, State = FlightState.Flying, Branch = "flight/pil1", Base = "origin/main", Worktree = "/r/w", CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var plane = new Briefs.PlaneState("", "");
        var review = new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Head = "abcdef0123456789", Base = "main", Url = "https://github.com/acme/widget/pull/7",
            ClonePath = "/r", Worktree = "/r/w", Reviewer = "r", State = PrReviewState.Reviewing, StartedAt = DateTimeOffset.UnixEpoch,
        };

        Briefs.Plan(github, [], "pilot").ShouldContain(RepoVoices.Rule);
        Briefs.Review(github, [], plane, "pilot").ShouldContain(RepoVoices.Rule);
        Briefs.ReviewPr(review, plane, null, "pilot").ShouldContain(RepoVoices.Rule);
        // A story in a tracker that only the team writes to needs no such rule.
        Briefs.Plan(github with { Tracker = TrackerKind.Shortcut }, [], "pilot").ShouldNotContain(RepoVoices.Rule);
    }
}
