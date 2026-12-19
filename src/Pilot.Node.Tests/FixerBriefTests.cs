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

        var brief = Briefs.FixPr(WithFindings(finding), "feature", null, threads: [thread]);

        brief.ShouldContain("- src/A.cs:12 rename it\n  - reply by ada: no, keep the name\n  - this thread is resolved by ada");
        brief.ShouldContain("A reply listed under a finding is the author's word on that point");
        brief.ShouldContain("ends\nas \"not work\" with the reply as the reason");
        brief.ShouldNotContain("\u2014");
        brief.ShouldNotContain(" -- ");
    }

    [Fact]
    public void AFindingWithNoReplyAndAnOpenThreadShowsNothingExtra()
    {
        var finding = Finding("rename it");
        var plain = Briefs.FixPr(WithFindings(finding), "feature", null);

        Briefs.FixPr(WithFindings(finding), "feature", null, threads: [new FindingThread(finding, [], false, null, null)]).ShouldBe(plain);
        Briefs.FixPr(WithFindings(finding), "feature", null, threads: []).ShouldBe(plain);
        plain.ShouldNotContain("reply by");
        plain.ShouldNotContain("the author's word on that point");
    }
}
