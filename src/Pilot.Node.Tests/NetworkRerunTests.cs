using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A PR whose only red is a transient network error in a setup step is run again once per head and not sent round, investigated or rung
/// (pilot #1992); the same failure again at that head, or any other failure, goes round as before.
/// </summary>
public sealed class NetworkRerunTests : ReviewTestsBase
{
    private const long NetRun = 50377446855;

    private static string NetworkLog() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", "failed-run-log-checkout-network.log"));

    private static FailedCheck Changes() => new("changes", $"https://github.com/x/pilot/actions/runs/{NetRun}/job/7", NetRun, 7);

    private void RunIs(int attempt, bool completed) => _github.RunStates[NetRun] = new RunState(attempt, completed, _clock.GetUtcNow());

    private async Task<PrChecks> Red(string suffix, string log)
    {
        var (_, number) = await Passed(suffix);
        _github.Checks = ChoiceStatus.Failing;
        _github.FailedChecks[number] = [Changes()];
        _github.RunLogs[NetRun] = log;
        return new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
    }

    private string[] Kinds() => [.. _state.Cards().Select(c => c.Kind)];

    // Today's path: the review sent back as changes, or a round, rerun or investigation card.
    private bool WentRound() =>
        _state.Flights().Single().Review?.State == ReviewState.Changes
        || Kinds().Any(k => k is "pr-checks-failed" or "checks-rerun" or "failure-investigation");

    private void NotSentRound()
    {
        Kinds().ShouldNotContain("pr-checks-failed");
        Kinds().ShouldNotContain("checks-rerun");
        Kinds().ShouldNotContain("failure-investigation");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheFirstRedRunsTheRunAgainOnceAndSendsNothingRound()
    {
        var checks = await Red("80", NetworkLog());

        await checks.LookAsync(Ct);

        _github.RunReruns.ShouldBe([NetRun]);
        NotSentRound();
        var card = _state.Cards().Where(c => c.Kind == LegCommander.NetworkRerunKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Handled);
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain(NetRun.ToString(System.Globalization.CultureInfo.InvariantCulture));
        detail.ShouldContain("changes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALookWhileTheSecondAttemptRunsDoesNothingMore()
    {
        var checks = await Red("81", NetworkLog());
        await checks.LookAsync(Ct);
        RunIs(2, completed: false);

        await checks.LookAsync(Ct);

        _github.RunReruns.Count.ShouldBe(1);
        NotSentRound();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSameFailureOnTheSecondAttemptGoesRoundAsToday()
    {
        var checks = await Red("82", NetworkLog());
        await checks.LookAsync(Ct);
        RunIs(2, completed: true);

        await checks.LookAsync(Ct);

        _github.RunReruns.Count.ShouldBe(1);
        WentRound().ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARestartedCommanderOnTheSecondAttemptGoesRoundAndRerunsNothing()
    {
        var checks = await Red("83", NetworkLog());
        await checks.LookAsync(Ct);
        RunIs(2, completed: true);
        var restarted = new LegCommander(_state, _workers, new FakeChecks(), _github, _git, new Planes(_git), _flights,
            new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), _clock);

        await new PrChecks(_state, _github, TimeProvider.System, _flights, restarted).LookAsync(Ct);

        _github.RunReruns.Count.ShouldBe(1);
        WentRound().ShouldBeTrue();
    }

    [Theory]
    [InlineData("changes\tTest\t2026-12-18T20:01:37.0000000Z Failed Foo.Tests.BarTests.Baz [FAIL]")]
    [InlineData("changes\tBuild\t2026-12-18T20:01:37.0000000Z src/Foo.cs(3,9): error CS1002: ; expected")]
    [Trait("Category", "Slow")]
    public async Task AFailedTestOrACompilerErrorGoesRoundAtOnceWithNoRerun(string log)
    {
        var checks = await Red("84", log);

        await checks.LookAsync(Ct);

        _github.RunReruns.ShouldBeEmpty();
        Kinds().ShouldNotContain(LegCommander.NetworkRerunKind);
    }
}
