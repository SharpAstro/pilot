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
    private protected override bool ShowsThePush => true;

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
    public async Task AMatrixRunStillGoingWhoseLogGhRefusesIsNotDecidedAndNothingGoesRound()
    {
        // One leg died in checkout while the other still runs: gh pr checks says failing, gh refuses the log of the run, and a rerun is refused too.
        var checks = await Red("84", NetworkLog());
        RunIs(1, completed: false);

        await checks.LookAsync(Ct);

        _github.RunReruns.Count.ShouldBe(0, "a run still going cannot be run again");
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

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnAnArmedMergeTheRunIsRunAgainOnceTheMergeStaysArmedAndNothingGoesRound()
    {
        var (flight, pr, checks) = await ArmedPassedFlight("85");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3, "changes", Changes().Link);
        _github.FailedChecks[pr.Number] = [Changes()];
        _github.RunLogs[NetRun] = NetworkLog();

        await checks.LookAsync(Ct);
        // GitHub now runs attempt 2.
        RunIs(2, completed: false);
        await checks.LookAsync(Ct);

        _github.RunReruns.ShouldBe([NetRun]);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull("the merge stays armed");
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        NotSentRound();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnAnArmedMergeTheSameFailureOnTheSecondAttemptGoesRoundAsToday()
    {
        var (flight, pr, checks) = await ArmedPassedFlight("86");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3, "changes", Changes().Link);
        _github.FailedChecks[pr.Number] = [Changes()];
        _github.RunLogs[NetRun] = NetworkLog();
        await checks.LookAsync(Ct);
        RunIs(2, completed: true);

        await checks.LookAsync(Ct);

        _github.RunReruns.Count.ShouldBe(1);
        (F(flight.Code).MergeWhenGreen is null || WentRound()).ShouldBeTrue("a second red at the head is no network wait: the merge is dropped or the leg sent round");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task OnTheReadyCardTheRunIsRunAgainOnceAndTheFlightIsNotSentBack()
    {
        var checks = await Red("87", NetworkLog());

        await checks.LookAsync(Ct);
        // GitHub now runs attempt 2.
        RunIs(2, completed: false);
        await checks.LookAsync(Ct);

        _github.RunReruns.ShouldBe([NetRun]);
        _state.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        NotSentRound();
    }

    private const long BuildRun = 50377446856;

    private static FailedCheck Build() => new("build (linux)", $"https://github.com/x/pilot/actions/runs/{BuildRun}/job/8", BuildRun, 8);

    private const string BrokenBuildLog = "build (linux)\tBuild\t2026-12-18T20:01:37.0000000Z src/Foo.cs(3,9): error CS1002: ; expected";

    // A flight still in review, its PR red with the given checks and run logs.
    private async Task<FlightRow> InReview(string suffix, FailedCheck[] failed, params (long Run, string Log)[] logs)
    {
        var flight = await NewFlight(suffix, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        var number = F(flight.Code).PullRequest.ShouldNotBeNull();
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3, failed[0].Name, failed[0].Link);
        _github.FailedChecks[number] = failed;
        foreach (var (run, log) in logs)
        {
            _github.RunLogs[run] = log;
        }
        return flight;
    }

    [Fact]
    public async Task AReviewersPassIsTakenOnANetworkSetupFailureAndItsRunIsRunAgainOnce()
    {
        var flight = await InReview("88", [Changes()], (NetRun, NetworkLog()));

        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.")).Error.ShouldBeNull();

        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        _github.RunReruns.ShouldBe([NetRun]);
    }

    [Fact]
    public async Task AReviewersPassIsRefusedWhenAFailedBuildJobStandsBesideTheNetworkFailure()
    {
        var flight = await InReview("89", [Changes(), Build()], (NetRun, NetworkLog()), (BuildRun, BrokenBuildLog));

        var refused = await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.");

        refused.Error.ShouldNotBeNull().ShouldContain("a pass waits for green CI");
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        _github.RunReruns.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewersPassIsRefusedOnAFailureInARunStillGoingWhoseLogGhRefuses()
    {
        // A matrix run with one leg failed and others still running: gh refuses the log, so the failure is not read and may be a real one.
        var flight = await InReview("90", [Changes()], (NetRun, NetworkLog()));
        RunIs(1, completed: false);

        var refused = await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "Checked.");

        refused.Error.ShouldNotBeNull().ShouldContain("a pass waits for green CI");
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        _github.RunReruns.ShouldBeEmpty();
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
