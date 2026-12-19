using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The recheck of a PR's label (PrRecheck) runs a network setup failure again once and sends nothing back (pilot #1992).</summary>
public sealed class NetworkRerunRecheckTests : PrRecheckTestsBase
{
    private const long Run = 50377446855;

    private static string NetworkLog() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", "failed-run-log-checkout-network.log"));

    private async Task RedAsync(string log)
    {
        await PassedFlightAsync();
        _github.Checks = ChoiceStatus.Failing;
        _github.FailedChecks[7] = [new FailedCheck("changes", $"https://github.com/acme/widget/actions/runs/{Run}/job/7", Run, 7)];
        _github.RunLogs[Run] = log;
    }

    [Fact]
    public async Task ARecheckRunsTheRunAgainOnceAndSendsNothingBack()
    {
        await RedAsync(NetworkLog());

        await LookAsync();
        await LookAsync();

        _github.RunReruns.ShouldBe([Run]);
        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        _state.Cards().ShouldNotContain(c => c.Kind == "pr-checks-failed" || c.Kind == "checks-rerun" || c.Kind == "failure-investigation");
        _state.Cards().Count(c => c.Kind == LegCommander.NetworkRerunKind && c.Bin == CardBin.Handled).ShouldBe(1);
        Handled().ShouldContain(h => h.Contains("network error"));
    }

    [Fact]
    public async Task ALookWhileTheSecondAttemptRunsDoesNothingMore()
    {
        await RedAsync(NetworkLog());
        await LookAsync();
        _github.RunStates[Run] = new RunState(2, false, DateTimeOffset.UtcNow);

        await LookAsync();

        _github.RunReruns.Count.ShouldBe(1);
        _state.Cards().ShouldNotContain(c => c.Kind == "pr-checks-failed");
    }

    [Fact]
    public async Task TheSameFailureOnTheSecondAttemptGoesRoundAndRerunsNothingMore()
    {
        await RedAsync(NetworkLog());
        await LookAsync();
        _github.RunStates[Run] = new RunState(2, true, DateTimeOffset.UtcNow);

        await LookAsync();

        _github.RunReruns.Count.ShouldBe(1);
        _state.Cards().Count(c => c.Kind == LegCommander.NetworkRerunKind).ShouldBe(1);
        // Today's path: sent back as changes, or its failed checks run again by the usual rule.
        (_state.Flights().Single().Review.ShouldNotBeNull().State == ReviewState.Changes
            || _state.Cards().Any(c => c.Kind is "pr-checks-failed" or "checks-rerun")).ShouldBeTrue();
    }

    [Theory]
    [InlineData("changes\tTest\t2026-12-18T20:01:37.0000000Z Failed Foo.Tests.BarTests.Baz [FAIL]")]
    [InlineData("changes\tBuild\t2026-12-18T20:01:37.0000000Z src/Foo.cs(3,9): error CS1002: ; expected")]
    public async Task AFailedTestOrACompilerErrorGoesRoundAtOnceWithNoRerun(string log)
    {
        await RedAsync(log);

        await LookAsync();

        _github.RunReruns.ShouldBeEmpty();
        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
    }
}
