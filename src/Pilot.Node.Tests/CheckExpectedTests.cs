using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1429: GitHub's "Required status check X is expected" is its own kind. While a fresh read shows the checks running the merge arms
/// and nothing rings; with every check finished it is a passing refusal, rung only at the PassingTriesBeforeRing-th try.
/// </summary>
public sealed class CheckExpectedTests : ReviewTestsBase
{
    private const string Expected = "GraphQL: Required status check gate is expected. (enqueuePullRequest)";

    private PrChecks Checks(TimeProvider clock) => new(_state, _github, clock, _flights, _legs);

    private CardRow[] Refused() => [.. _state.Cards().Where(c => c.Kind == PrChecks.NodeMergeRefused)];

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeRefusedForAnExpectedCheckWhileTheFreshReadIsPendingArmsAndMergesOnceTheyPass()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, _) = await Passed("61");
        _github.MergeAnswers = Expected;
        // The checks start running after the first read: the fresh read made once GitHub refuses finds them pending.
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.MergeAsync))
            {
                _github.Checks = ChoiceStatus.Pending;
            }
            return Task.CompletedTask;
        };
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);

        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        Refused().ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty();
        _state.Decisions(flight.Code, DecisionKinds.Merge).ShouldHaveSingleItem().Choice.ShouldBe("Arm the merge");

        _github.OnCall = null;
        _github.MergeAnswers = null;
        _github.Checks = ChoiceStatus.Passing;
        await checks.LookAsync(Ct);

        _github.Merged.ShouldHaveSingleItem();
        Refused().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnExpectedCheckWithEveryCheckFinishedRingsOnlyAtTheThirdTryQuotingGitHub()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("62");
        _github.MergeAnswers = Expected;
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        Refused().ShouldBeEmpty();

        clock.Advance(PrChecks.PassingBackoff[0] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        Refused().ShouldBeEmpty();

        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);

        var card = Refused().ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldContain("Required status check gate is expected");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnExpectedCheckWithNoChecksAtAllIsNotArmedForGoodAndRingsAtTheThirdTry()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (_, _) = await Passed("63");
        _github.MergeAnswers = Expected;
        // The checks list is empty from the first merge on: the fresh read after the refusal is null, which is no check, not a running one.
        _github.OnCall = call =>
        {
            if (call == nameof(IGitHub.MergeAsync))
            {
                _github.Checks = null;
            }
            return Task.CompletedTask;
        };
        var clock = new ShiftedClock();
        var checks = Checks(clock);

        await checks.LookAsync(Ct);
        Refused().ShouldBeEmpty();

        clock.Advance(PrChecks.PassingBackoff[0] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);
        Refused().ShouldBeEmpty();

        clock.Advance(PrChecks.PassingBackoff[1] + TimeSpan.FromSeconds(1));
        await checks.LookAsync(Ct);

        Refused().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Ring);
    }
}
