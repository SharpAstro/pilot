using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer's brief builds and tests through <c>pilot run</c>, keeps a file edit out of any command that builds or tests, and checks its PR comment
/// against the pushed head before it calls a test written or a point made (pilot #1926).
/// </summary>
public sealed class FixerBriefTests
{
    private static PrReviewRow Review(string repo) => new()
    {
        Repo = repo, Number = 1, Head = "abcdef0123456789", Base = "main", FixWorktree = "/r/fix", Url = $"https://github.com/{repo}/pull/1",
        ClonePath = "/r", Worktree = "/r/.claude/worktrees/review-pilot-1", Reviewer = "r", State = PrReviewState.Closed, StartedAt = DateTimeOffset.UnixEpoch,
    };

    public static TheoryData<string> Repos => new() { "SharpAstro/pilot", "someone/else" };

    [Theory]
    [MemberData(nameof(Repos))]
    public void TheBriefBuildsThroughPilotRunAndKeepsAnEditOutOfABuild(string repo)
    {
        var brief = Briefs.FixPr(Review(repo), "feature", null);

        brief.ShouldContain("pilot run --");
        brief.ShouldContain("A file edit is a command of its own, never in one with a build or a test");
        brief.ShouldContain("an edit in the same command is lost");
        if (repo.StartsWith("SharpAstro/", StringComparison.Ordinal))
        {
            brief.ShouldContain("`pilot run -- dotnet build -c Release`");
            brief.ShouldContain("`pilot run -- dotnet test -c Release --filter ...`");
        }
    }

    [Theory]
    [MemberData(nameof(Repos))]
    public void NoLineTellsTheFixerToRunDotnetBuildOrTestOtherThanThroughPilotRun(string repo)
    {
        var lines = Briefs.FixPr(Review(repo), "feature", null).Split('\n').Where(l => l.Contains("dotnet build") || l.Contains("dotnet test"));

        foreach (var line in lines)
        {
            (line.Contains("pilot run -- dotnet") || line.Contains("refused")).ShouldBeTrue(line);
        }
    }

    [Theory]
    [MemberData(nameof(Repos))]
    public void TheBriefChecksTheCommentAgainstThePushedHead(string repo)
    {
        var brief = Briefs.FixPr(Review(repo), "feature", null);

        brief.ShouldContain("`git grep -n <name> HEAD`");
        brief.ShouldContain($"`git diff --stat {CommitRefs.Short(Review(repo).Head)} HEAD`");
        brief.ShouldContain("or the comment does not call it made");
    }

    [Theory]
    [MemberData(nameof(Repos))]
    public void TheBriefSaysAJobRunsInTheWorktreeAndACwdIsTakenFromThere(string repo)
    {
        var brief = Briefs.FixPr(Review(repo), "feature", null);

        brief.ShouldContain("A `pilot run` job runs in your worktree, and a `--cwd` is taken from there");
        brief.ShouldContain("A full path outside your worktree is refused.");
    }

    [Theory]
    [MemberData(nameof(Repos))]
    public void TheBriefSaysHowToEndOnPurposeAndKeepsTheCommentForWhatStops(string repo)
    {
        var brief = Briefs.FixPr(Review(repo), "feature", null);

        brief.ShouldContain($"pilot review end-fix {repo}#1 ");
        brief.ShouldContain("--superseded");
        brief.ShouldContain("Something that stops you (a failing build, a refused push) is not that: put it in your PR comment");
    }

    [Fact]
    public void TheBriefHasNoEmDash()
    {
        var brief = Briefs.FixPr(Review("SharpAstro/pilot"), "feature", null);

        brief.ShouldNotContain("\u2014");
    }

    private static PrReviewRow WithFindings(params PrFinding[] findings) => Review("SharpAstro/pilot") with { Verdict = "changes", Findings = [.. findings] };

    private static PrFinding Finding(string body) => new() { Path = "src/A.cs", Line = 12, Body = body, Inline = true };

    [Fact]
    public void AFindingsRepliesAndResolutionAreShownUnderItWithTheRule()
    {
        var finding = Finding("rename it");
        var thread = new FindingThread(finding, [new ThreadReply("comment:5", "ada", "no, keep the name", DateTimeOffset.UnixEpoch)], true, "ada", "resolved:T1");

        var brief = Briefs.FixPr(WithFindings(finding), "feature", null, threads: [thread]).ReplaceLineEndings("\n");

        brief.ShouldContain("- src/A.cs:12 rename it\n  - reply by ada: no, keep the name\n  - this thread is resolved by ada");
        brief.ShouldContain("A reply listed under a finding is by the author or somebody else with a say in the repo");
        brief.ShouldContain("ends\nas \"not work\" with the reply as the reason");
        brief.ShouldNotContain("\u2014");
    }

    [Fact]
    public void AFindingWithNoReplyAndAnOpenThreadShowsNothingExtra()
    {
        var finding = Finding("rename it");
        var plain = Briefs.FixPr(WithFindings(finding), "feature", null);

        Briefs.FixPr(WithFindings(finding), "feature", null, threads: [new FindingThread(finding, [], false, null, null)]).ShouldBe(plain);
        Briefs.FixPr(WithFindings(finding), "feature", null, threads: []).ShouldBe(plain);
        plain.ShouldNotContain("reply by");
        plain.ShouldNotContain("somebody else with a say in the repo");
    }

    [Theory]
    [InlineData("changes")]
    [InlineData("pass")]
    public void AQuestionFindingIsListedApartWithItsReplyAndNotAsAPointToMake(string verdict)
    {
        var question = Finding("question: is the null case reachable?");
        var plain = Finding("rename it");
        var thread = new FindingThread(question, [new ThreadReply("comment:6", "ada", "no, the caller guards it", DateTimeOffset.UnixEpoch)], true, "ada", "resolved:T2");

        var brief = Briefs.FixPr(WithFindings(plain, question) with { Verdict = verdict }, "feature", null, threads: [thread]).ReplaceLineEndings("\n");

        var findings = brief.IndexOf("Its findings, each a place and what is wrong:", StringComparison.Ordinal);
        var heading = brief.IndexOf("Questions the review asked (not points to make):", StringComparison.Ordinal);
        findings.ShouldBeGreaterThanOrEqualTo(0);
        heading.ShouldBeGreaterThan(findings);
        brief.Substring(findings, heading - findings).ShouldNotContain("question: is the null case");
        brief.Substring(findings, heading - findings).ShouldContain("- src/A.cs:12 rename it");
        brief.Substring(heading).ShouldContain("- src/A.cs:12 question: is the null case reachable?\n  - reply by ada: no, the caller guards it\n  - this thread is resolved by ada");
        brief.Split("question: is the null case").Length.ShouldBe(2);
        brief.ShouldContain("A question is answered, not made.");
        brief.ShouldContain("ends \"not work\" with the answer");
        brief.ShouldContain("left for the author");
        brief.ShouldContain("Make no change on a question's own words");
        brief.ShouldNotContain("\u2014");
    }

    [Fact]
    public void AMultiLineQuestionFindingAlsoRecordedInARoundIsListedOnce()
    {
        var question = Finding("question: is the null case reachable?\nIt is guarded in B.cs.");
        var review = WithFindings(Finding("rename it"), question) with
        {
            Verdict = "comment",
            Rounds = [new ReviewRound { Round = 1, Verdict = ReviewState.Passed, Findings = "Fine.\n\n## Not blocking\n- src/A.cs:12 question: is the null case reachable?\n- src/A.cs:12 rename it\n" }],
        };

        var brief = Briefs.FixPr(review, "feature", null).ReplaceLineEndings("\n");

        brief.Split("question: is the null case").Length.ShouldBe(2);
    }

    [Fact]
    public void AReviewWithNoQuestionShowsNoQuestionsHeading()
    {
        var brief = Briefs.FixPr(WithFindings(Finding("rename it")), "feature", null);

        brief.ShouldNotContain("Questions the review asked");
    }
}
