using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

public class TrackerBriefTests
{
    private static FlightRow Row(TrackerKind tracker, FoldedIssue[]? folded = null) => new()
    {
        Code = "BUL101645",
        Repo = "bullclip",
        RepoPath = "/r/bullclip",
        Issue = 101645,
        Tracker = tracker,
        Branch = "flight/bul101645",
        Worktree = "/w/BUL101645",
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = DateTimeOffset.UnixEpoch,
        FoldedIn = folded ?? [],
    };

    private static LegRow Leg() => new()
    {
        Flight = "BUL101645",
        Name = "one",
        Order = 1,
        Goal = "g",
        DoneWhen = "d",
        State = LegState.Planned,
    };

    private static readonly Briefs.PlaneState Plane = new("", "");

    private static string[] Briefs_(FlightRow flight) =>
    [
        Briefs.Plan(flight, [], "pilot"),
        Briefs.Validate(flight, Leg(), [Leg()], "pilot"),
        Briefs.Review(flight, [Leg()], Plane, "pilot"),
    ];

    [Fact]
    public void AShortcutFlightsBriefsNameTheMcpToolAndTheCurlFallbackAndNeverGhIssueView()
    {
        foreach (var brief in Briefs_(Row(TrackerKind.Shortcut, [new FoldedIssue { Number = 7, From = "BUL7" }])))
        {
            brief.ShouldContain("stories-get-by-id");
            brief.ShouldContain("curl -s -H \"Shortcut-Token: $SHORTCUT_API_TOKEN\" https://api.app.shortcut.com/api/v3/stories/101645");
            brief.ShouldNotContain("gh issue view");
        }
    }

    [Fact]
    public void AShortcutPlannerReadsTheFoldedStoryAndListsOtherFlightsByTheirOwnTracker()
    {
        var plan = Briefs.Plan(Row(TrackerKind.Shortcut, [new FoldedIssue { Number = 7, From = "BUL7" }]), [], "pilot");

        plan.ShouldContain("- sc-7, from flight BUL7: read it (the Shortcut MCP tool `stories-get-by-id` with id 7");
        plan.ShouldContain("read its story (a Shortcut story (shown as sc-N)");
        plan.ShouldContain("a GitHub issue (shown as #N)");
    }

    [Fact]
    public void AGitHubFlightsPlannerReadsTheIssueAndItsCommentsAsJsonWithWhoWroteEach()
    {
        var plan = Briefs.Plan(Row(TrackerKind.GitHub, [new FoldedIssue { Number = 7, From = "BUL7" }]), [], "pilot");

        plan.ShouldContain($"Read the issue\n({RepoVoices.ReadIssue(101645)}), the repo's CLAUDE.md".ReplaceLineEndings());
        plan.ShouldContain($"- #7, from flight BUL7: read it ({RepoVoices.ReadIssue(7)}) and plan its points");
        plan.ShouldContain("read its issue (`gh api repos/<owner>/<repo>/issues/<number>` and its `/comments`) and its legs' goals");
        RepoVoices.ReadIssue(7).ShouldBe("`gh api 'repos/{owner}/{repo}/issues/7' --jq '{by: .user.login, association: .author_association, title, labels: [.labels[].name], body}'`, and its comments with "
            + "`gh api 'repos/{owner}/{repo}/issues/7/comments' --paginate --jq '.[] | {by: .user.login, association: .author_association, body}'`");
        plan.ShouldNotContain("stories-get-by-id");
    }

    [Fact]
    public void TheWorkerValidatorAndReviewerBriefsSayTheNodePutsPicturesInThePrAndPointAtPilotAttachments()
    {
        var flight = Row(TrackerKind.GitHub);

        string[] briefs =
        [
            Briefs.For(flight, Leg(), [Leg()]),
            Briefs.Validate(flight, Leg(), [Leg()], "pilot"),
            Briefs.Review(flight, [Leg()], Plane, "pilot"),
        ];
        foreach (var brief in briefs)
        {
            brief.ShouldContain("The node puts the pictures a leg records into the flight's PR: attach none yourself.");
            brief.ShouldContain("The PR may be public: record no picture that shows an account");
            brief.ShouldContain("pilot attachments <code>");
        }
    }

    [Fact]
    public void AGitHubFlightsValidatorAndReviewerSayNothingOfAnyTracker()
    {
        var flight = Row(TrackerKind.GitHub);

        Briefs.Validate(flight, Leg(), [Leg()], "pilot").ShouldNotContain("stories-get-by-id");
        Briefs.Review(flight, [Leg()], Plane, "pilot").ShouldNotContain("stories-get-by-id");
    }

    [Fact]
    public void AReviewerReadsTheSuiteFromCiAndRerunsOnlyTheLegsChecksThroughTheNode()
    {
        // TIA1814's reviewers ran the whole suite themselves, filled their context, and stopped without a verdict.
        var brief = Briefs.Review(Row(TrackerKind.GitHub), [Leg()], Plane, "pilot");
        brief.ShouldContain("Do not run the whole test suite");
        brief.ShouldContain("`gh pr checks`");
        brief.ShouldContain("`pilot run -- <command>`");
        brief.ShouldContain("Category=Invariant");
        brief.ShouldContain("the full suite is CI's");
    }

    [Fact]
    public void AReviewerReadsCiOverRestWhenGhPrChecksMeetsTheRateLimitAndSaysCiItCouldNotRead()
    {
        // #1464: PR #1451's red ubuntu slow shard went unseen for three review rounds while GraphQL was refused.
        var brief = Briefs.Review(Row(TrackerKind.GitHub), [Leg()], Plane, "pilot");
        brief.ShouldContain("commits/<head>/check-runs");
        brief.ShouldContain("actions/jobs/<id>/logs");
        brief.ShouldContain("rate limit");
        brief.ShouldContain("CI you could not read is said in the verdict");
    }
}
