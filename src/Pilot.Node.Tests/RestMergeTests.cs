using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1464: a PR whose base has no merge queue merges over REST (<c>PUT pulls/{n}/merge</c> with the reviewed head as <c>sha</c>), a queue is
/// joined by GraphQL as before, and a flight landed in GitHub's pause closes its issue over REST: the GraphQL bucket stays empty for hours
/// while REST has room. The GhCli cases run on a scripted gh; the node cases on the in-memory node with a gh whose GraphQL always answers the limit.
/// </summary>
public sealed class RestMergeTests
{
    private const string Limit = "GraphQL: API rate limit already exceeded for user ID 1.";

    private const string Head = "25a3feffa49762fd6ccf9fba770b2cdabe6de79c";

    private const string NoQueue = """{"data":{"repository":{"pullRequest":{"id":"PR_1","baseRefName":"main","isMergeQueueEnabled":false}}}}""";

    private const string Queue = """{"data":{"repository":{"pullRequest":{"id":"PR_1","baseRefName":"main","isMergeQueueEnabled":true}}}}""";

    private const string QueueRule = """[{"type":"merge_queue","parameters":{"merge_method":"SQUASH"}}]""";

    private sealed class Script
    {
        /// <summary>The next GraphQL answer; empty answers the rate limit.</summary>
        public Queue<string> GraphQl { get; } = new();

        /// <summary>The PUT answers in order; a call past the end merges.</summary>
        public Queue<(int Exit, string Out, string Err)> Puts { get; } = new();

        public string Pull { get; set; } = GhRecordingTests.Recording("rest-pull-request", "open");

        public string Rules { get; set; } = "[]";

        /// <summary>When set, the rules read over REST answers this refusal instead of <see cref="Rules"/>.</summary>
        public string? RulesRefused { get; set; }

        public List<IReadOnlyList<string>> Calls { get; } = [];

        public GhCli Gh() => new()
        {
            Runner = (args, _, _) =>
            {
                Calls.Add(args);
                return Task.FromResult(Answer(args));
            },
            Delay = (_, _) => Task.CompletedTask,
        };

        private (int, string, string) Answer(IReadOnlyList<string> args)
        {
            switch (args)
            {
                case ["api", "graphql", ..] when GhBudget.IsProbe(args):
                    return RefusedProbe.Answer();
                case ["api", "graphql", ..] when args.Any(a => a.StartsWith("query=query", StringComparison.Ordinal)):
                    return GraphQl.TryDequeue(out var queue) ? (0, queue, "") : (1, "", Limit);
                case ["api", "graphql", ..]:
                    return (0, "{}", "");
                case ["api", "rate_limit", ..]:
                    return RefusedProbe.CoreAnswer();
                case ["api", "-X", "PUT", ..]:
                    return Puts.TryDequeue(out var put) ? put : (0, "{\"merged\":true}", "");
                case ["api", var path, ..] when path.Contains("/rules/branches/", StringComparison.Ordinal):
                    return RulesRefused is { } refused ? (1, "", refused) : (0, Rules, "");
                case ["api", var path, ..] when path.Contains("/pulls/", StringComparison.Ordinal):
                    return (0, Pull, "");
                case ["api", "-X", "POST", ..] or ["api", "-X", "PATCH", ..]:
                    return (0, "{}", "");
            }
            return (1, "", Limit);
        }

        public IEnumerable<IReadOnlyList<string>> PutCalls => Calls.Where(c => c is ["api", "-X", "PUT", ..]);

        public bool Read(string part) => Calls.Any(c => c is ["api", var path, ..] && path.Contains(part, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AQueueLessBaseMergesWithExactlyOnePutAndNoPrMerge()
    {
        var script = new Script();
        script.GraphQl.Enqueue(NoQueue);
        (await script.Gh().MergeAsync("repo", 7, Head, "rebase", CancellationToken.None)).ShouldBeFalse();

        var put = script.PutCalls.ShouldHaveSingleItem();
        put.ShouldBe(["api", "-X", "PUT", "repos/{owner}/{repo}/pulls/7/merge", "-f", "merge_method=rebase", "-f", $"sha={Head}"]);
        script.Calls.ShouldNotContain(c => c.Count > 0 && c[0] == "pr");
    }

    [Fact]
    public async Task AQueueBaseStillEnqueuesByGraphQlAndPutsNothing()
    {
        var script = new Script();
        script.GraphQl.Enqueue(Queue);
        (await script.Gh().MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeTrue();

        script.PutCalls.ShouldBeEmpty();
        script.Calls.ShouldContain(c => c.Any(a => a.StartsWith("query=mutation", StringComparison.Ordinal) && a.Contains("enqueuePullRequest", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task WithGraphQlRefusedTheLastQueueAnswerForThatRepoAndBaseDecides()
    {
        var script = new Script();
        var gh = script.Gh();
        script.GraphQl.Enqueue(Queue);
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeTrue();

        // GraphQL refuses now: the kept answer says queue, so the enqueue (no REST form) fails as the rate limit it is, and nothing is put.
        var limited = await Should.ThrowAsync<RateLimitedException>(() => gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None));
        limited.ResetAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000));
        script.PutCalls.ShouldBeEmpty();
        script.Read("/rules/branches/").ShouldBeFalse();

        // Another repo's base is not that answer: it reads its own rules.
        script.Rules = "[]";
        (await gh.MergeAsync("other", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
        script.Read("/rules/branches/main").ShouldBeTrue();
    }

    [Fact]
    public async Task WithGraphQlRefusedAKeptNoQueueMergesOverRestWithoutReadingTheRules()
    {
        var script = new Script();
        var gh = script.Gh();
        script.GraphQl.Enqueue(NoQueue);
        await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None);

        script.Rules = QueueRule;
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
        script.PutCalls.Count().ShouldBe(2);
        script.Read("/rules/branches/").ShouldBeFalse();
    }

    [Fact]
    public async Task WithGraphQlRefusedAndNothingKeptTheBasesRulesOverRestDecide()
    {
        var script = new Script();
        var gh = script.Gh();
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
        script.Read("/pulls/7").ShouldBeTrue();
        script.Read("/rules/branches/main").ShouldBeTrue();
        script.PutCalls.ShouldHaveSingleItem();

        // A merge_queue rule is a queue: GraphQL is out and the enqueue has no REST form.
        script.Rules = QueueRule;
        await Should.ThrowAsync<RateLimitedException>(() => script.Gh().MergeAsync("repo", 7, Head, "squash", CancellationToken.None));
        script.PutCalls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task WithGraphQlRefusedTheQueueReadOfAKeptQueueBaseFailsAsTheLimit()
    {
        var script = new Script();
        var gh = script.Gh();
        script.GraphQl.Enqueue(Queue);
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeTrue();

        var limited = await Should.ThrowAsync<RateLimitedException>(() => gh.MergeQueueOrLimitAsync("repo", 7, CancellationToken.None));
        limited.ResetAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000));
        script.Read("/rules/branches/").ShouldBeFalse();
    }

    [Fact]
    public async Task WithGraphQlRefusedTheQueueReadOfABaseWithNoMergeQueueRuleIsNoQueue()
    {
        var script = new Script();
        (await script.Gh().MergeQueueOrLimitAsync("repo", 7, CancellationToken.None)).ShouldBeNull();
        script.Read("/pulls/7").ShouldBeTrue();
        script.Read("/rules/branches/main").ShouldBeTrue();

        // A merge_queue rule is a queue: it waits for the reset.
        script.Rules = QueueRule;
        await Should.ThrowAsync<RateLimitedException>(() => script.Gh().MergeQueueOrLimitAsync("repo", 7, CancellationToken.None));
    }

    [Fact]
    public async Task WithGraphQlAndTheRulesReadRefusedTheQueueReadFailsAsTheLimit()
    {
        var script = new Script { RulesRefused = Limit };
        await Should.ThrowAsync<RateLimitedException>(() => script.Gh().MergeQueueOrLimitAsync("repo", 7, CancellationToken.None));
        script.Read("/rules/branches/main").ShouldBeTrue();
    }

    [Fact]
    public async Task AMergeAttemptWithGraphQlRefusedReadsThePrAndTheRulesOnceNotTwice()
    {
        var script = new Script();
        var gh = script.Gh();
        // The review asks the queue first, then merges: both ask whether the base has a queue.
        (await gh.MergeQueueOrLimitAsync("repo", 7, CancellationToken.None)).ShouldBeNull();
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();

        script.Calls.Count(c => c is ["api", var path, ..] && path.EndsWith("/pulls/7", StringComparison.Ordinal)).ShouldBe(1);
        script.Calls.Count(c => c is ["api", var path, ..] && path.Contains("/rules/branches/", StringComparison.Ordinal)).ShouldBe(1);
        script.PutCalls.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TheKeptPrBaseLivesForOneAttemptSoARetargetedBaseIsReadAfresh()
    {
        var script = new Script();
        var gh = script.Gh();
        (await gh.MergeQueueOrLimitAsync("repo", 7, CancellationToken.None)).ShouldBeNull();
        gh.KeptPrBases.ShouldBe(1);
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
        gh.KeptPrBases.ShouldBe(0);

        // The PR is retargeted on GitHub before the next attempt: it reads the PR again and the new base's rules, never the kept main.
        script.Pull = script.Pull.Replace("\"base\":{\"ref\":\"main\"", "\"base\":{\"ref\":\"release\"", StringComparison.Ordinal);
        (await gh.MergeQueueOrLimitAsync("repo", 7, CancellationToken.None)).ShouldBeNull();
        (await gh.MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
        script.Calls.Count(c => c is ["api", var path, ..] && path.EndsWith("/pulls/7", StringComparison.Ordinal)).ShouldBe(2);
        script.Read("/rules/branches/release").ShouldBeTrue();
        gh.KeptPrBases.ShouldBe(0);

        // An attempt that ends in the queue read (a queue base waits for the reset) forgets its base too.
        script.Pull = script.Pull.Replace("\"base\":{\"ref\":\"release\"", "\"base\":{\"ref\":\"queued\"", StringComparison.Ordinal);
        script.Rules = QueueRule;
        await Should.ThrowAsync<RateLimitedException>(() => gh.MergeQueueOrLimitAsync("repo", 7, CancellationToken.None));
        gh.KeptPrBases.ShouldBe(0);
    }

    [Fact]
    public async Task QueueReadsWithNoMergeAfterThemKeepNoMoreThanTheBoundOfPrBases()
    {
        var script = new Script();
        var gh = script.Gh();
        for (var number = 1; number <= GhCli.PrBasesBound + 10; number++)
        {
            (await gh.MergeQueueOrLimitAsync("repo", number, CancellationToken.None)).ShouldBeNull();
        }
        gh.KeptPrBases.ShouldBeLessThanOrEqualTo(GhCli.PrBasesBound);
    }

    [Theory]
    [InlineData("gh: Head branch was modified. Review and try the merge again. (HTTP 409)", MergeAnswerKind.HeadMoved)]
    [InlineData("gh: Pull Request is not mergeable (HTTP 405)", MergeAnswerKind.Conflicts)]
    [InlineData("gh: This branch can't be rebased (HTTP 405)", MergeAnswerKind.NotRebaseable)]
    [InlineData("gh: Base branch was modified. Review and try the merge again. (HTTP 409)", MergeAnswerKind.Behind)]
    public async Task RestsRefusalsSortInTheOneTable(string said, MergeAnswerKind kind)
    {
        var script = new Script();
        script.GraphQl.Enqueue(NoQueue);
        script.Puts.Enqueue((1, "", said));
        var refused = await Should.ThrowAsync<MergeRefusedException>(() => script.Gh().MergeAsync("repo", 7, Head, "squash", CancellationToken.None));
        refused.Kind.ShouldBe(kind);
        refused.Said.ShouldBe(said);
    }

    [Fact]
    public async Task AFiveHundredAndTwoIsTransientAndAskedAgain()
    {
        var script = new Script();
        script.GraphQl.Enqueue(NoQueue);
        script.Puts.Enqueue((1, "", "gh: Server Error (HTTP 502)"));
        script.Puts.Enqueue((0, "{\"merged\":true}", ""));
        (await script.Gh().MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
        script.PutCalls.Count().ShouldBe(2);
    }

    [Fact]
    public async Task ARestRateLimitIsARateLimitedExceptionWithItsReset()
    {
        var script = new Script();
        script.GraphQl.Enqueue(NoQueue);
        script.Puts.Enqueue((1, "", "gh: API rate limit exceeded for user ID 1. (HTTP 403)"));
        var limited = await Should.ThrowAsync<RateLimitedException>(() => script.Gh().MergeAsync("repo", 7, Head, "squash", CancellationToken.None));
        limited.ResetAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1_900_000_000));
    }

    [Fact]
    public async Task ARefusalOfAPrThatReadsMergedIsDone()
    {
        var script = new Script { Pull = GhRecordingTests.Recording("rest-pull-request", "merged") };
        script.GraphQl.Enqueue(NoQueue);
        script.Puts.Enqueue((1, "", "gh: Pull Request is not mergeable (HTTP 405)"));
        (await script.Gh().MergeAsync("repo", 7, Head, "squash", CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task AnIssueClosedWhileGraphQlIsRefusedIsClosedOverRest()
    {
        var script = new Script();
        await script.Gh().CloseIssueAsync("repo", 12, "Landed in #7.", CancellationToken.None);

        script.Calls.Any(c => c is ["api", "-X", "POST", "repos/{owner}/{repo}/issues/12/comments", "-f", "body=Landed in #7."]).ShouldBeTrue();
        script.Calls.Any(c => c is ["api", "-X", "PATCH", "repos/{owner}/{repo}/issues/12", "-f", "state=closed", "-f", "state_reason=completed"]).ShouldBeTrue();
    }

    [Fact]
    public async Task AnyOtherCloseFailureIsSaidAsBefore()
    {
        var gh = new GhCli { Runner = (_, _, _) => Task.FromResult((1, "", "GraphQL: Could not resolve to an issue")) };
        var failed = await Should.ThrowAsync<FlightException>(() => gh.CloseIssueAsync("repo", 12, "x", CancellationToken.None));
        failed.ShouldNotBeOfType<RateLimitedException>();
        failed.Message.ShouldContain("Could not resolve");
    }

    /// <summary>A reviewed hand PR on a queue-less base, merged by the node with every GraphQL call refused.</summary>
    [Trait("Category", "Slow")]
    public sealed class HandPr : PrReviewTestsBase
    {
        [Fact]
        public async Task AReviewedGreenHandPrMergesOverRestWithAHandledLineAndNoRefusalCard()
        {
            _reviews.Models = new RoleModels(new NodeSettings { MergeMethod = "squash" });
            _github.RefuseGraphQl();
            await ReviewedWidget("comment", queue: false);

            _github.Merged.ShouldBe([(7, _widgetHead, "squash")]);
            _github.GhCalls.Count(c => c is ["api", "-X", "PUT", ..]).ShouldBe(1);
            _state.Cards().ShouldContain(c => c.Kind == PrReviews.QueuedKind && c.Bin == CardBin.Handled && c.Title.Contains("Merged acme/widget#7"));
            _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.MergeKind);
        }
    }

    /// <summary>A passed flight on a queue-less base, merged by the node's look with every GraphQL call refused.</summary>
    public sealed class Flight : ReviewTestsBase
    {
        [Fact]
        [Trait("Category", "Slow")] // lands a flight: the plane's own worktree and branch work
        public async Task APassedGreenFlightMergesOverRestAndLandsWithNoRefusalCardAndTheIssueClosedOverRest()
        {
            NodeAdvances();
            _github.Checks = ChoiceStatus.Passing;
            var (flight, number) = await Passed("90");
            _github.RefuseGraphQl();
            var checks = new PrChecks(_state, _github, _clock, _flights, _legs);

            await checks.LookAsync(Ct);

            _github.Merged.ShouldHaveSingleItem().Number.ShouldBe(number);
            _github.GhCalls.ShouldNotContain(c => c.Count > 0 && c[0] == "pr" && c.Count > 1 && c[1] == "merge");
            _github.GhCalls.Count(c => c is ["api", "-X", "PUT", ..]).ShouldBe(1);
            var decision = _state.Decisions().Last(d => d.Subject == Verbs.FlightTarget(flight.Code) && d.Kind == DecisionKinds.Merge);
            decision.Reason.ShouldNotBeNullOrEmpty();
            decision.Choice.ShouldBe("Merge");
            _state.Flights().Single(f => f.Code == flight.Code).State.ShouldBe(FlightState.Landed);
            // The issue is closed over REST too, with the landing comment, since the issue calls of gh answer the limit.
            _github.ClosedOverRest.ShouldContain(c => c.Number == flight.Issue && c.Comment.Length > 0);
            _state.Cards().Where(c => c.Kind == PrChecks.NodeMergeRefused).ShouldBeEmpty();
            _state.Cards().Any(c => c.Kind is LegCommander.MergeFailed or PrChecks.MergeDropped or "issue-left-open").ShouldBeFalse();
        }
    }
}
