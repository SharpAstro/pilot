using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Before an idle fixer whose push moved the head is ended and its push reviewed, the node reads the code names its PR comment gives in backticks and
/// looks for them in the pushed head; a name in neither the pushed nor the reviewed head is one the comment claims and the push lacks, and the fixer is
/// resumed once over it instead of a review round finding it (pilot #1926: tianwen #2807, #2810 test names, #2829 StalledDwell). Git is the model.
/// </summary>
public sealed class FixerClaimsTests : PrFixTestsBase
{
    private const string Claimed = "TheFrameIsGivenUpAfterTheStall";

    private SessionRow IdleSession() => FixerSession(SessionState.Idle) with { LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(-10) };

    private void Comment(string body, TimeSpan from) => _github.PrConversation.Enqueue((7, new PrComment("ada", body, DateTimeOffset.UtcNow + from)));

    private List<(string Id, string Text)> Resumes()
    {
        var said = new List<(string Id, string Text)>();
        _reviews.ResumeFixer = (id, text, _) => { said.Add((id, text)); return Task.FromResult<string?>(null); };
        return said;
    }

    /// <summary>A fixer on a changes review, idle, that pushed <paramref name="what"/> and commented <paramref name="comment"/>; returns the reviewed head and the pushed one.</summary>
    private async Task<(string Reviewed, string Pushed)> IdleFixerThatPushed(string what, string comment, TimeSpan commentAt)
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var reviewed = Row.Head;
        _state.PutSession(IdleSession());
        var pushed = FixerPushes(what);
        Comment(comment, commentAt);
        return (reviewed, pushed);
    }

    [Fact]
    public void TheParserKeepsCodeNamesAndLeavesOutWordsCommandsAndPaths()
    {
        var text = $"Made `StalledDwell`, `{Claimed}`, `Gui.Tests.FixerClaimsTests.AnIdleFixerIsResumed()` and `StalledDwell` again, "
            + "not `null`, `HEAD`, `git grep`, `src/Foo.cs`, `Dictionary`, `Pilot` or `pilot run -- dotnet test`.";

        PrReviews.ClaimedNames(text).ShouldBe(["StalledDwell", Claimed, "AnIdleFixerIsResumed"]);
    }

    [Fact]
    public void TheParserTakesAtMostTwentyNames()
    {
        var text = string.Join(" ", Enumerable.Range(0, 30).Select(i => $"`SomeName{(char)('A' + i % 26)}{i}Here`"));

        PrReviews.ClaimedNames(text).Count.ShouldBe(PrReviews.MaxClaimedNames);
    }

    [Fact]
    public async Task AFixerWhoseCommentNamesATestItsPushLacksIsResumedOnceWithTheNameAndNoReviewStarts()
    {
        var said = Resumes();
        var (reviewed, pushed) = await IdleFixerThatPushed("the fix", $"Added `{Claimed}` and it passes.", TimeSpan.FromMinutes(1));
        var job = Row.FixerJob.ShouldNotBeNull();
        var startedBefore = _workers.Started.Count;

        await _reviews.SweepAsync(Ct);

        var one = said.ShouldHaveSingleItem();
        one.Id.ShouldBe(job);
        one.Text.ShouldContain(Claimed);
        one.Text.ShouldContain(CommitRefs.Short(pushed));
        Row.Head.ShouldBe(reviewed);
        Row.Fixer.ShouldNotBeNull();
        _workers.Started.Skip(startedBefore).ShouldNotContain(s => s.Name.Contains("-review"));

        // The next idle look ends it and the review of the push starts as it does without a claim.
        await _reviews.SweepAsync(Ct);

        said.Count.ShouldBe(1);
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task TheLookIsMarkedOnTheRowSoARestartDoesNotResumeTheFixerAgain()
    {
        var said = Resumes();
        var (_, pushed) = await IdleFixerThatPushed("the fix", $"Added `{Claimed}` and it passes.", TimeSpan.FromMinutes(1));
        var job = Row.FixerJob.ShouldNotBeNull();

        await _reviews.SweepAsync(Ct);

        said.Count.ShouldBe(1);
        Row.FixerClaimsLookedJob.ShouldBe(job);

        // A node that came up after a restart has only the row: with the mark on it, the look is made no more.
        var again = Resumes();
        await _reviews.SweepAsync(Ct);

        again.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
    }

    [Fact]
    public async Task TheNodesOwnDesignDecisionCommentIsNotTheFixersClaim()
    {
        var said = Resumes();
        var body = $"{DesignDecisionMirror.BodyStart}\n\n**Question:** keep `{Claimed}`?";
        var (_, pushed) = await IdleFixerThatPushed("the fix", body, TimeSpan.FromMinutes(1));

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task ACommentWhoseNamesAreAllInThePushedHeadStartsTheReviewAtOnce()
    {
        var said = Resumes();
        var (_, pushed) = await IdleFixerThatPushed($"adds {Claimed}", $"Added `{Claimed}` and it passes.", TimeSpan.FromMinutes(1));

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task ANameInTheReviewedHeadButNotThePushedOneIsNoResume()
    {
        var said = Resumes();
        var (reviewed, pushed) = await IdleFixerThatPushed("the fix", $"Renamed `{Claimed}`.", TimeSpan.FromMinutes(1));
        // The name was in the reviewed head and the push removed or renamed it.
        _testGit.Intercept = (args, _) => args is ["grep", .., var rev] && rev == reviewed ? new GitRun(0, $"{rev}:a.cs\n", "") : null;

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task ACommentMadeBeforeTheReviewWasPostedIsNotRead()
    {
        var said = Resumes();
        var (_, pushed) = await IdleFixerThatPushed("the fix", $"Added `{Claimed}` and it passes.", TimeSpan.FromHours(-2));

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }

    [Fact]
    public async Task AConflictFixerIsNotLookedAt()
    {
        var said = Resumes();
        var (_, pushed) = await IdleFixerThatPushed("the fix", $"Added `{Claimed}` and it passes.", TimeSpan.FromMinutes(1));
        _state.PutPrReview(Row with { FixingConflict = true });

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
    }

    [Fact]
    public async Task AGitGrepFailureStartsTheReview()
    {
        var said = Resumes();
        var (_, pushed) = await IdleFixerThatPushed("the fix", $"Added `{Claimed}` and it passes.", TimeSpan.FromMinutes(1));
        _testGit.Intercept = (args, _) => args is ["grep", ..] ? new GitRun(128, "", "fatal: bad object") : null;

        await _reviews.SweepAsync(Ct);

        said.ShouldBeEmpty();
        Row.Head.ShouldBe(pushed);
        Row.State.ShouldBe(PrReviewState.Reviewing);
    }
}
