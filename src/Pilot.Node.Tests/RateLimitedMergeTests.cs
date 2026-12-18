using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1390: a GitHub rate limit on the merge path (the PR read, the merge's own answer) is not a person's refusal after one try. The
/// node's merge, and an armed one, wait until the limit resets (<see cref="GhBudget.UnknownReset"/> when GitHub gives none), ask
/// again, and ring only at the <see cref="PrChecks.PassingTriesBeforeRing"/>th failure.
/// </summary>
public sealed class RateLimitedMergeTests : ReviewTestsBase
{
    private const string Limit = "GraphQL: API rate limit already exceeded for user ID 1.";

    // Its own budget on the test's clock, so another test's reads of the node's shared one never free it (#1550).
    private PrChecks Checks(TimeProvider clock) => new(_state, _github, clock, _flights, _legs) { GhBudget = new GhBudget(clock) };

    private CardRow[] Refused() => [.. _state.Cards().Where(c => c.Kind == PrChecks.NodeMergeRefused)];

    private void NoRefusalRaised()
    {
        Refused().ShouldBeEmpty();
        _state.Cards().Any(c => c.Kind is LegCommander.MergeFailed or PrChecks.MergeDropped).ShouldBeFalse();
    }

    // Every ask of the merge answer (gh pr merge) is rate limited, through the landing the node's merge uses.
    private Func<int> MergeAnswerRateLimited(TimeProvider clock, TimeSpan? resetIn)
    {
        var thrown = 0;
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.MergeAsync))
            {
                thrown++;
                throw new RateLimitedException($"gh could not merge #1: {Limit}", resetIn is { } span ? clock.GetUtcNow() + span : null);
            }
            return Task.CompletedTask;
        };
        return () => thrown;
    }

    // Every ask of the merge's PR read is rate limited; <paramref name="resetIn"/> is how long after the ask the limit resets, null when gh gives none.
    private Func<int> RateLimited(TimeProvider clock, TimeSpan? resetIn)
    {
        var thrown = 0;
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.PullRequestAsync) && _state.Merges().Any(m => m.Open))
            {
                thrown++;
                throw new RateLimitedException($"gh could not read flight/x's PR: {Limit}", resetIn is { } span ? clock.GetUtcNow() + span : null);
            }
            return Task.CompletedTask;
        };
        return () => thrown;
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodesMergeWaitsUntilTheResetAsksAgainAndRingsAfterTheLastTry()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("90");
        var clock = new ShiftedClock();
        var thrown = RateLimited(clock, TimeSpan.FromMinutes(30));
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        // The backoff of an ordinary passing refusal has run out, the limit has not: not asked.
        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromMinutes(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        clock.Advance(TimeSpan.FromMinutes(30));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(PrChecks.PassingTriesBeforeRing);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("rate limit");
        card.Detail.ShouldContain($"asked GitHub to merge {PrChecks.PassingTriesBeforeRing} times");

        clock.Advance(TimeSpan.FromHours(3));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(PrChecks.PassingTriesBeforeRing);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AResetGitHubDoesNotGiveWaitsTheUnknownResetAndTheDecisionSaysItWasTheRateLimit()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("91");
        var clock = new ShiftedClock();
        var thrown = RateLimited(clock, null);
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();
        _state.Decisions().Last(d => d.Subject == Verbs.FlightTarget(flight.Code) && d.Kind == DecisionKinds.Merge).Reason.ShouldContain("GitHub's rate limit");

        clock.Advance(GhBudget.UnknownReset - TimeSpan.FromMinutes(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARateLimitOnTheMergeAnswerWaitsUntilTheResetAndRingsAfterTheLastTry()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("93");
        var clock = new ShiftedClock();
        var thrown = MergeAnswerRateLimited(clock, TimeSpan.FromMinutes(30));
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromMinutes(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        clock.Advance(TimeSpan.FromMinutes(30));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(PrChecks.PassingTriesBeforeRing);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("rate limit");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARateLimitOnTheMergeAnswerWithNoResetWaitsTheUnknownReset()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("94");
        var clock = new ShiftedClock();
        var thrown = MergeAnswerRateLimited(clock, null);
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        clock.Advance(GhBudget.UnknownReset - TimeSpan.FromMinutes(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        clock.Advance(TimeSpan.FromMinutes(2));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnArmedMergeWaitsUntilTheResetAsksAgainAndRingsAfterTheLastTry()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("92");
        _state.PutFlight(F(flight.Code) with { MergeWhenGreen = [_github.Pr.ShouldNotBeNull().Head, "squash", "", LegCommander.ArmedByRules] });
        var clock = new ShiftedClock();
        var thrown = RateLimited(clock, TimeSpan.FromMinutes(30));
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);
        NoRefusalRaised();

        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromMinutes(1));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        clock.Advance(TimeSpan.FromMinutes(30));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();

        clock.Advance(TimeSpan.FromMinutes(31));
        await checks.LookAsync(Ct);
        // The armed merge is let go at its last try and rings; the node's own merge of the passed flight (no longer armed) may ask once in
        // the same look, as it does for any passing refusal, so the count is at least the tries.
        thrown().ShouldBeGreaterThanOrEqualTo(PrChecks.PassingTriesBeforeRing);

        var cards = Refused();
        cards.ShouldNotBeEmpty();
        cards.ShouldAllBe(c => c.Detail != null && c.Detail.Contains("rate limit"));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnArmedMergeIsAskedAgainOnceGitHubLetsTheNodeBackInNotAtALaterReset()
    {
        // TIA2579's #2605 (2026-12-01): refused with a reset an hour off, while the node's own hold ended in minutes and the PR sat green.
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("93");
        _state.PutFlight(F(flight.Code) with { MergeWhenGreen = [_github.Pr.ShouldNotBeNull().Head, "squash", "", LegCommander.ArmedByRules] });
        var clock = new ShiftedClock();
        var thrown = RateLimited(clock, TimeSpan.FromMinutes(60));
        var checks = Checks(clock);
        checks.GhBudget.Refused(clock.GetUtcNow().AddMinutes(5));

        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        // Still held: not asked again.
        clock.Advance(TimeSpan.FromMinutes(3));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(1);

        // The hold over and GitHub says points are left: asked again at the next look, 50 minutes before the reset it named, with no card.
        clock.Advance(TimeSpan.FromMinutes(3));
        checks.GhBudget.Observe(4685, 5000, clock.GetUtcNow().AddMinutes(54));
        await checks.LookAsync(Ct);
        thrown().ShouldBe(2);
        NoRefusalRaised();
    }

    // A merge laid on its base (a rebase that conflicts, as BranchShapeTests.ARebaseThatConflictsIsLaidAsOneCommit) whose answer is the rate
    // limit: no queue refusal of the laid head, so no 'ready to merge' card is raised at it; the refusal is the passing rate limit.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeJustLaidAndMetByTheRateLimitRaisesNoReadyCardAndIsRefusedAsTheLimit()
    {
        RealGit(); // the lay is built by rebase, merge-tree and commit-tree: git's own
        _github.MergeQueueMethod = "REBASE";
        _github.Queues = true;
        var (flight, _) = await Passed("91");
        File.WriteAllText(Path.Combine(Repo, "f.txt"), "x\n");
        Git(Repo, "add", "f.txt");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "f");
        File.WriteAllText(Path.Combine(Repo, "f.txt"), "side\n");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "side");
        Git(Repo, "push", "-q", "origin", "main");
        var plane = flight.Worktree;
        Git(plane, "fetch", "-q", "origin");
        File.WriteAllText(Path.Combine(plane, "f.txt"), "mine1\n");
        Git(plane, "add", ".");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "mine 1");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "-s", "ours", "-m", "keep ours", "origin/main");
        File.WriteAllText(Path.Combine(plane, "f.txt"), "mine2\n");
        Git(plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-a", "-m", "mine 2");
        Git(plane, "push", "-q", "origin", flight.Branch);
        var old = Git(plane, "rev-parse", "HEAD");
        _state.UpdateFlight(flight.Code, f => f.Review is { } r ? f with { Review = r with { ReviewedHead = old } } : f);
        _github.MergeScript.Enqueue(Limit);

        var merge = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "node", _github.Pr.ShouldNotBeNull().Head);

        Git(plane, "rev-parse", "HEAD").ShouldNotBe(old);
        merge.Ok.ShouldBeFalse();
        merge.Way.ShouldBe(RefusalWays.RateLimited);
        merge.Refusal.ShouldBe(MergeRefusals.RateLimited);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == LegCommander.PrReady && c.Detail != null && c.Detail.Contains("laid on"));
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
    }

    /// <summary>The GhCli's reader: gh's rate-limit text on the PR read or the merge becomes a <see cref="RateLimitedException"/> with its reset.</summary>
    public sealed class GhCliReads
    {
        private static readonly DateTimeOffset Reset = DateTimeOffset.FromUnixTimeSeconds(1_900_000_000);

        private static GhCli Gh(string said, List<IReadOnlyList<string>> calls) => new()
        {
            Runner = (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(GhBudget.IsProbe(args) ? RefusedProbe.Answer() : args.Contains("rate_limit") ? RefusedProbe.CoreAnswer(RefusedProbe.Reset + 1000) : (1, "", said));
            },
            Delay = (_, _) => Task.CompletedTask,
        };

        [Fact]
        public async Task TheRateLimitTextOnTheBranchReadIsRateLimitedWithItsReset()
        {
            var ex = await Should.ThrowAsync<RateLimitedException>(() => Gh("GraphQL: API rate limit already exceeded", []).PullRequestAsync("repo", "flight/x", CancellationToken.None));
            ex.ResetAt.ShouldBe(Reset);
            ex.Message.ShouldBe("gh could not read flight/x's PR: GraphQL: API rate limit already exceeded");
            ex.Refusal.ShouldBe(MergeRefusals.RateLimited);
            ex.Refusal.ShouldNotBeNull().Class.ShouldBe(MergeRefusalClass.Passing);
        }

        [Fact]
        public async Task ASecondaryLimitHasNoReset()
        {
            var ex = await Should.ThrowAsync<RateLimitedException>(() => Gh("You have exceeded a secondary rate limit", []).PullRequestOfAsync("o/r", 5, CancellationToken.None));
            ex.ResetAt.ShouldBeNull();
            ex.Message.ShouldStartWith("gh could not read o/r#5: ");
        }

        [Fact]
        public async Task AnotherFailureStaysAPlainFlightException()
        {
            var ex = await Should.ThrowAsync<FlightException>(() => Gh("HTTP 404: Not Found", []).PullRequestAsync("repo", "flight/x", CancellationToken.None));
            ex.ShouldNotBeOfType<RateLimitedException>();
            ex.Refusal.ShouldBeNull();
        }

        [Fact]
        public async Task AMergeAnsweredWithTheRateLimitIsRateLimitedAndIsNotAskedAgainAtOnce()
        {
            var calls = new List<IReadOnlyList<string>>();
            var ex = await Should.ThrowAsync<RateLimitedException>(() => Gh(Limit, calls).MergeAsync("repo", 7, "abc", "squash", CancellationToken.None));
            ex.ResetAt.ShouldBe(Reset);
            // With every route answering the limit the base reads as queue-less (#1464), so the merge is one REST PUT, asked once, and never `gh pr merge`.
            calls.Count(c => c is ["api", "-X", "PUT", ..]).ShouldBe(1);
            calls.Any(c => c is ["pr", "merge", ..]).ShouldBeFalse();
        }
    }
}
