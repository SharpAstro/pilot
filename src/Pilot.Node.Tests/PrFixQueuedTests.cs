using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A PR in GitHub's merge queue takes no push (GH006), so the node's fixer paths read the queue and never try one (pilot #1488; pilot#1487, where a
/// fixer's push was refused, the hold rang, a second fixer started at the same head and rang again three seconds before the merge). All of it runs on
/// the in-memory git and the fake GitHub: the fake answers the queue read, so no process starts and nothing waits on a clock.
/// </summary>
public sealed class PrFixQueuedTests : PrFixTestsBase
{
    private void Queued() => _github.Queue = GhAnswers.MergeQueue("queued", _github.Prs["acme/widget#7"].Head, position: 1);

    private void NotQueued() => _github.Queue = GhAnswers.MergeQueue("idle", _github.Prs["acme/widget#7"].Head);

    private void Commit(string message) =>
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "--allow-empty", "-m", message);

    /// <summary>
    /// The git calls the node makes from now on that push, so a test says nothing was pushed. <paramref name="onPush"/> runs at each push, so a test
    /// can have GitHub queue the PR between the node's read and its push.
    /// </summary>
    private System.Collections.Concurrent.ConcurrentQueue<string> Pushes(string? refuse = null, Action? onPush = null)
    {
        var pushes = new System.Collections.Concurrent.ConcurrentQueue<string>();
        _testGit.Intercept = (args, _) =>
        {
            if (args is ["push", ..])
            {
                pushes.Enqueue(string.Join(' ', args));
                onPush?.Invoke();
                return refuse is null ? null : new GitRun(1, "", refuse);
            }
            return null;
        };
        return pushes;
    }

    /// <summary>The ids of the fixers the node resumes from now on.</summary>
    private List<string> Resumes()
    {
        var resumed = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { resumed.Add(id); return Task.FromResult<string?>(null); };
        return resumed;
    }

    /// <summary>A changes verdict started a fixer; it committed once in its worktree and its session ended, the PR's head unmoved.</summary>
    private async Task<string> EndedFixerWithACommitAsync()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Fixers.ShouldHaveSingleItem();
        Commit("the queued fix");
        _state.PutSession(FixerSession(SessionState.Ended));
        // The fake git answers no `--short` form; the first seven characters are the short id the card names.
        return PrOrigins.Git(FixWorktree, "rev-parse", "HEAD").Trim()[..7];
    }

    private IEnumerable<CardRow> Cards(string kind) => _state.Cards().Where(c => c.Kind == kind);

    [Fact]
    public async Task AFixerIsNotStartedOnAQueuedPrAndNoFixFailedCardRingsUntilItLeavesTheQueue()
    {
        Queued();

        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var refused = await Run(Verbs.FixPr, "acme/widget#7", "controller");

        refused.Error.ShouldNotBeNull().ShouldContain("merge queue");
        refused.Error.ShouldContain("no push");
        Fixers.ShouldBeEmpty();
        Row.Fixer.ShouldBeNull();
        Cards(PrReviews.FixFailedKind).ShouldBeEmpty();

        NotQueued();
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APrQueuedWhileItsFixersWorktreeIsMadeGetsNoFixerAndTheWorktreeGoes()
    {
        // tianwen#2788: the node read the PR as not queued, a session queued it by hand during the checkout, and it merged while its fixer worked.
        NotQueued();
        var made = 0;
        _testGit.Intercept = (args, _) =>
        {
            if (args is ["worktree", "add", ..] && args.Any(a => a.Contains("fix-widget-7")))
            {
                made++;
                Queued();
            }
            return null;
        };

        await Review("acme/widget#7", "changes", "README.md:1 wrong");

        made.ShouldBe(1, "the PR was queued after the first read of the queue");
        Fixers.ShouldBeEmpty();
        (Row.Fixer, Row.FixerJob).ShouldBe((null, null));
        Directory.Exists(FixWorktree).ShouldBeFalse();
        Cards(PrReviews.FixFailedKind).ShouldBeEmpty();
        _testGit.Intercept = null;

        NotQueued();
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnEndedFixerOfAQueuedPrIsNotResumedAndLeavesOneHandledLineNamingItsCommit()
    {
        var sha = await EndedFixerWithACommitAsync();
        var resumed = Resumes();
        var pushes = Pushes();
        Queued();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        resumed.ShouldBeEmpty();
        pushes.ShouldBeEmpty();
        Cards(PrReviews.FixEndedKind).ShouldBeEmpty();
        var line = Cards(PrReviews.FixQueuedKind).ShouldHaveSingleItem();
        line.Bin.ShouldBe(CardBin.Handled);
        line.Detail.ShouldNotBeNull().ShouldContain(sha);
        line.Detail.ShouldContain("the queued fix");
        line.Detail.ShouldContain("follow-up PR");
        Row.Fixer.ShouldBeNull();
        Directory.Exists(FixWorktree).ShouldBeTrue();
        Row.FixLeftWorktree.ShouldBe(FixWorktree);
    }

    [Fact]
    public async Task AFixerOfAQueuedPrThatLeftOnlyAnUncommittedFileRingsThePersonAndPromisesNoFollowUp()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Fixers.ShouldHaveSingleItem();
        File.WriteAllText(Path.Combine(FixWorktree, "scratch.txt"), "not committed");
        _state.PutSession(FixerSession(SessionState.Ended));
        var resumed = Resumes();
        var pushes = Pushes();
        Queued();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        resumed.ShouldBeEmpty();
        pushes.ShouldBeEmpty();
        Cards(PrReviews.FixQueuedKind).ShouldBeEmpty();
        var ring = Cards(PrReviews.FixerWorkHeldKind).ShouldHaveSingleItem();
        ring.Bin.ShouldBe(CardBin.ForYou);
        ring.Detail.ShouldNotBeNull().ShouldContain("scratch.txt");
        ring.Detail.ShouldContain(FixWorktree);
        ring.Detail.ShouldNotContain("goes to a follow-up PR");
        ring.Detail.ShouldContain("removed when");
        Directory.Exists(FixWorktree).ShouldBeTrue();
    }

    [Fact]
    public async Task AFixerOfAQueuedPrThatLeftACommitAndAnUncommittedFileSaysOnlyTheCommitGoesToTheFollowUp()
    {
        await EndedFixerWithACommitAsync();
        File.WriteAllText(Path.Combine(FixWorktree, "scratch.txt"), "not committed");
        Queued();

        await _reviews.SweepAsync(Ct);

        var ring = Cards(PrReviews.FixerWorkHeldKind).ShouldHaveSingleItem();
        ring.Detail.ShouldNotBeNull().ShouldContain("Its commits go to a follow-up PR");
        ring.Detail.ShouldContain("files that are not committed do not");
        ring.Detail.ShouldContain("removed when");
    }

    [Fact]
    public async Task OnceTheFakeReadsThePrOutOfTheQueueTheEndedPathRunsAgain()
    {
        await EndedFixerWithACommitAsync();
        var resumed = Resumes();
        Queued();
        await _reviews.SweepAsync(Ct);
        resumed.ShouldBeEmpty();

        // Out of the queue (still open): a fixer started on the kept worktree ends again, and is resumed once before any card, as ever.
        NotQueued();
        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        var job = Row.FixerJob.ShouldNotBeNull();
        _state.PutSession(FixerSession(SessionState.Ended));
        await _reviews.SweepAsync(Ct);

        resumed.ShouldBe([job]);
    }

    [Fact]
    public async Task TheHoldPushesNothingFromTheFixWorktreeOfAQueuedPrAndRingsNoHeldCard()
    {
        await EndedFixerWithACommitAsync();
        Queued();
        await _reviews.SweepAsync(Ct);
        var pushes = Pushes();
        var read = _github.Prs["acme/widget#7"];

        var held = await _reviews.FixerHoldAsync(Row, read, Ct);

        held.ShouldNotBeNull().ShouldContain("merge queue");
        pushes.ShouldBeEmpty();
        Cards(PrReviews.FixerWorkHeldKind).ShouldBeEmpty();
    }

    [Fact]
    public async Task APushGitHubRefusedAsProtectedWhileTheReadSaidNotQueuedIsTheQueueAndRingsNoHeldCard()
    {
        await EndedFixerWithACommitAsync();
        Queued();
        await _reviews.SweepAsync(Ct);
        // GitHub queued the PR between the read and the push: the read said not queued, the push says GH006, and the fresh read after it finds it queued.
        NotQueued();
        var pushes = Pushes("remote: error: GH006: Protected branch update failed for refs/heads/feature/seven.", Queued);
        var read = _github.Prs["acme/widget#7"];

        var held = await _reviews.FixerHoldAsync(Row, read, Ct);

        pushes.ShouldHaveSingleItem();
        held.ShouldNotBeNull().ShouldContain("merge queue");
        Cards(PrReviews.FixerWorkHeldKind).ShouldBeEmpty();
    }

    [Fact]
    public async Task APushRefusedAsProtectedWhileThePrIsNotQueuedRingsOneHeldCardAndSaysNothingOfTheQueue()
    {
        await EndedFixerWithACommitAsync();
        Queued();
        await _reviews.SweepAsync(Ct);
        // A ruleset on the head branch refuses the push with GH006 too: the PR is not queued before the push or after it.
        NotQueued();
        var pushes = Pushes("remote: error: GH006: Protected branch update failed for refs/heads/feature/seven.");
        var read = _github.Prs["acme/widget#7"];

        var held = await _reviews.FixerHoldAsync(Row, read, Ct);

        pushes.ShouldHaveSingleItem();
        held.ShouldNotBeNull().ShouldNotContain("merge queue");
        var card = Cards(PrReviews.FixerWorkHeldKind).ShouldHaveSingleItem();
        card.Detail.ShouldNotBeNull().ShouldContain("GH006");
        card.Detail.ShouldNotContain("merge queue");
    }

    [Fact]
    public async Task PushFixRefusedAsProtectedWhileThePrIsNotQueuedNamesTheRefusalNotTheQueue()
    {
        await EndedFixerWithACommitAsync();
        Queued();
        await _reviews.SweepAsync(Ct);
        NotQueued();
        var pushes = Pushes("remote: error: GH006: Protected branch update failed for refs/heads/feature/seven.");

        var refused = await Run(Verbs.PushFix, "acme/widget#7", "person");

        pushes.ShouldHaveSingleItem();
        refused.Error.ShouldNotBeNull().ShouldContain("GH006");
        refused.Error.ShouldNotContain("merge queue");
    }

    [Fact]
    public async Task PushFixIsRefusedOnAQueuedPrAndPushesNothing()
    {
        await EndedFixerWithACommitAsync();
        Queued();
        await _reviews.SweepAsync(Ct);
        var pushes = Pushes();

        var refused = await Run(Verbs.PushFix, "acme/widget#7", "person");

        refused.Error.ShouldNotBeNull().ShouldContain("merge queue");
        pushes.ShouldBeEmpty();
    }
}
