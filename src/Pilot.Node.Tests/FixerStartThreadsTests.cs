using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A PR's fixer is briefed on the replies and resolution of each finding's review thread, read from GitHub as it starts (pilot #1970).</summary>
public sealed class FixerStartThreadsTests : PrFixTestsBase
{
    [Fact]
    public async Task AFixerStartedOnAChangesReviewGetsTheThreadsReplyAndResolvedStateInItsBrief()
    {
        _github.Threads["acme/widget#7"] = [Thread(FakeGitHub.ThisReview)];
        var row = await Review("acme/widget#7", "changes", "README.md:1 wrong");

        var brief = Fixers.ShouldHaveSingleItem().Brief;
        _github.ThreadReads.ShouldBeGreaterThan(0);
        row.PostedId.ShouldNotBeNull();
        brief.ShouldContain("reply by grace: leave it as it is");
        brief.ShouldContain("this thread is resolved by grace");
        brief.ShouldContain("A reply listed under a finding is the author's word on that point");
    }

    [Fact]
    public async Task AThreadReadThatFailsStillStartsTheFixerWithNoThreads()
    {
        _github.Threads["acme/widget#7"] = [Thread(FakeGitHub.ThisReview)];
        _github.ThreadReadFails = true;

        await Review("acme/widget#7", "changes", "README.md:1 wrong");

        var brief = Fixers.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("README.md:1 wrong");
        brief.ShouldNotContain("reply by");
        brief.ShouldNotContain("the author's word on that point");
    }

    private static ReviewThread Thread(long? review) => new("T1", "README.md", 1, 1, true, "grace",
    [
        new ReviewThreadComment(1, "pilot", "wrong", DateTimeOffset.UnixEpoch, review),
        new ReviewThreadComment(2, "grace", "leave it as it is", DateTimeOffset.UnixEpoch.AddHours(1), review),
    ]);
}
