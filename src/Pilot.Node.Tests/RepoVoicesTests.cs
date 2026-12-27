using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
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
        // Each is told to read as JSON, in which a text stays in its own string, and never a view that prints the texts out between lines of its own.
        foreach (var brief in new[] { Briefs.Plan(github, [], "pilot"), Briefs.Review(github, [], plane, "pilot"), Briefs.ReviewPr(review, plane, null, "pilot") })
        {
            brief.ShouldNotContain("--comments");
        }
        Briefs.Plan(github, [], "pilot").ShouldContain(RepoVoices.ReadIssue(1));
        Briefs.ReviewPr(review, plane, null, "pilot").ShouldContain(RepoVoices.ReadPr("acme/widget", 7));
        Briefs.Review(github, [], plane, "pilot").ShouldContain(RepoVoices.ReadIssue(1));
        Briefs.Review(github with { PullRequest = 9 }, [], plane, "pilot").ShouldContain(RepoVoices.ReadPr(null, 9));
        // A story in a tracker that only the team writes to needs no such rule.
        Briefs.Plan(github with { Tracker = TrackerKind.Shortcut }, [], "pilot").ShouldNotContain(RepoVoices.Rule);
    }

    // What a branch says to the sessions in it is part of what a reviewer judges: the rules it follows are the base's.
    [Fact]
    public void AReviewerFollowsTheRulesOfTheBase()
    {
        var flight = new FlightRow
        {
            Code = "PIL1", Repo = "pilot", RepoPath = "/r", Issue = 1, State = FlightState.Flying, Branch = "flight/pil1", Base = "origin/main", Worktree = "/r/w", CreatedAt = DateTimeOffset.UnixEpoch,
        };
        var review = new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Head = "abcdef0123456789", Base = "stable", Url = "https://github.com/acme/widget/pull/7",
            ClonePath = "/r", Worktree = "/r/w", Reviewer = "r", State = PrReviewState.Reviewing, StartedAt = DateTimeOffset.UnixEpoch,
        };

        var leg = new LegRow { Flight = "PIL1", Name = "parser", Order = 2, Goal = "g", DoneWhen = "d", State = LegState.Planned };
        const string tip = "0123456789abcdef0123456789abcdef01234567";

        foreach (var (brief, at) in new[]
        {
            // The commit that GitHub says the base is at, and where it did not say, the base's name in full.
            (Briefs.Review(flight, [], new Briefs.PlaneState("", "") { Base = tip }, "pilot"), tip), (Briefs.ReviewPr(review, new Briefs.PlaneState("", "") { Base = tip }, null, "pilot"), tip),
            (Briefs.Review(flight, [], new Briefs.PlaneState("", ""), "pilot"), "refs/remotes/origin/main"), (Briefs.Validate(flight, leg, [leg], "pilot"), "refs/remotes/origin/main"),
            (Briefs.ReviewPr(review, new Briefs.PlaneState("", ""), null, "pilot"), "refs/remotes/origin/stable"),
        })
        {
            brief.ShouldContain($"git show {at}:CLAUDE.md");
            // It is started without the files that Claude Code loads by itself, the person's own above the repo among them.
            brief.ShouldContain("`CLAUDE.md` in a folder above `/r`");
        }
    }

    [Theory]
    [InlineData(SessionStartReasons.FlightReview, true)]
    [InlineData(SessionStartReasons.PrReview, true)]
    [InlineData(SessionStartReasons.LegValidator, true)]
    [InlineData(SessionStartReasons.LegLaunch, false)]
    [InlineData(SessionStartReasons.PrFix, false)]
    [InlineData(null, false)]
    public void ASessionThatJudgesABranchLoadsThePersonsSettingsAlone(string? reason, bool alone)
    {
        var arguments = ClaudeWorkerLauncher.SessionArguments(new WorkerStart("du1-x", "/r", "plane", "brief", null, null, Reason: reason)).ToList();

        var at = arguments.IndexOf("--setting-sources");
        (at >= 0 ? arguments[at + 1] : null).ShouldBe(alone ? "user" : null);
    }

    [Fact]
    public async Task TheFirstIssueOfATitleThatSomebodyWithASayOpenedIsTakenAndTheAnswerIsKeptForAWhile()
    {
        var github = new FakeGitHub();
        github.IssueWriters[1] = "NONE";
        github.IssueWriters[2] = null;
        IssueInfo[] issues = [.. Enumerable.Range(1, 4).Select(n => new IssueInfo { Number = n, Title = "X fails" })];

        (await RepoVoices.FirstOpenedAsync(github, "/r", issues, TestContext.Current.CancellationToken)).ShouldNotBeNull().Number.ShouldBe(3);
        (await RepoVoices.FirstOpenedAsync(github, "/r", issues[..2], TestContext.Current.CancellationToken)).ShouldBeNull();

        var time = new ManualTime(DateTimeOffset.UtcNow);
        var openers = new IssueOpeners(github, time);
        github.IssueWritersAsked = 0;
        (await openers.HaveASayAsync("/r", 1, TestContext.Current.CancellationToken)).ShouldBeFalse();
        github.IssueWriters[1] = "COLLABORATOR";
        (await openers.HaveASayAsync("/r", 1, TestContext.Current.CancellationToken)).ShouldBeFalse();
        github.IssueWritersAsked.ShouldBe(1);
        time.Advance(IssueOpeners.Kept);
        (await openers.HaveASayAsync("/r", 1, TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    // A call that judges or words something from what an issue says has the tools it names, and those only read.
    [Fact]
    public void AOneShotRunsNothing()
    {
        OneShotCall.Args("sonnet").ShouldBe(["-p", "--model", "sonnet", "--tools", "", "--strict-mcp-config", "--no-session-persistence", "--restricted"]);
        OneShotCall.Args("sonnet", OneShotCall.Reading, "/ideas").ShouldBe(["-p", "--model", "sonnet", "--tools", "Read,Glob,Grep", "--strict-mcp-config", "--no-session-persistence", "--restricted", "--add-dir", "/ideas"]);

        string[] open = ["- issue #12: Shadows of the rings", "- PR #13: The ring mesh"];
        foreach (var prompt in new[] { ClaudeIdeaTidier.Prompt(new IdeaText("Rings", "on the planet"), open: open), ClaudeIssueSplitter.Prompt(new IdeaText("Rings", "on the planet"), 2, open: open) })
        {
            prompt.ShouldContain(open[0]);
            prompt.ShouldContain(open[1]);
            prompt.ShouldNotContain("gh issue list");
        }
    }
}
