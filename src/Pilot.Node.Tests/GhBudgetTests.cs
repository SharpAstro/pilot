using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// GitHub's GraphQL budget as the node keeps it (#1403): a refusal holds every call that spends points until the reset, a low budget slows
/// the periodic readers, the counter names who asked, and the minute sweep does not read a waiting flight's issue every minute. In memory.
/// </summary>
public sealed class GhBudgetTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static readonly DateTimeOffset T0 = new(2026, 11, 27, 20, 46, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("pr view 5", true)]
    [InlineData("issue list --json number", true)]
    [InlineData("api graphql -f query=x", true)]
    [InlineData("api rate_limit", false)]
    [InlineData("api repos/o/r/milestones", false)]
    public void OnlyACallThatSpendsGraphQlPointsIsHeld(string args, bool spends) => GhBudget.Spends(args.Split(' ')).ShouldBe(spends);

    [Fact]
    public void ARefusalHoldsEveryPointSpendingCallUntilTheResetAndNoLonger()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Holds(["pr", "view", "1"]).ShouldBeNull();

        budget.Saw(["pr", "view", "1"], 1, "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeTrue();
        budget.Observe(0, 5000, T0.AddMinutes(20));

        budget.HeldUntil().ShouldBe(T0.AddMinutes(20));
        budget.Holds(["issue", "view", "7"]).ShouldNotBeNull().ShouldContain("rate limit");
        budget.Holds(GhBudget.ProbeArgs).ShouldBeNull("the probe says when it resets and a refused call costs no point");

        clock.Now = T0.AddMinutes(21);
        budget.Holds(["issue", "view", "7"]).ShouldBeNull();
    }

    [Fact]
    public void PointsReadAfterARefusalFreeTheBudgetFromThenAndATimedOutHoldOrAFirstReadDoesNot()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Observe(4000, 5000, T0.AddMinutes(30));
        budget.FreedSince(T0.AddMinutes(-1)).ShouldBeFalse("a first read of points left frees nothing: nothing held");

        budget.Refused(T0.AddMinutes(5));
        clock.Now = T0.AddMinutes(6);
        budget.HeldUntil().ShouldBeNull();
        budget.FreedSince(T0).ShouldBeFalse("a hold that ran out by its time, with nothing read since, says nothing of GitHub");

        budget.Observe(4685, 5000, T0.AddMinutes(60));
        budget.FreedSince(T0).ShouldBeTrue();
        budget.FreedSince(T0.AddMinutes(6)).ShouldBeFalse("freed at the read, not after it");

        budget.Refused(T0.AddMinutes(20));
        budget.FreedSince(T0).ShouldBeFalse("held again");
    }

    [Fact]
    public void ARefusalWithNoKnownResetHoldsForTheUnknownResetAndAFailureThatIsNotOneHoldsNothing()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);

        budget.Saw(["pr", "view", "1"], 1, "no pull requests found for branch").ShouldBeFalse();
        budget.HeldUntil().ShouldBeNull();
        budget.Saw(["api", "repos/o/r"], 1, "API rate limit exceeded").ShouldBeFalse("a REST refusal is the core budget's, not GraphQL's");
        budget.HeldUntil().ShouldBeNull();

        budget.Saw(["api", "graphql"], 1, "You have exceeded a secondary rate limit").ShouldBeTrue();
        budget.HeldUntil().ShouldBe(T0 + GhBudget.UnknownReset);
    }

    [Fact]
    public void ASecondaryHoldOutlivesAReadOfPointsLeftAndEndsAfterItsOwnPauseNotTheHour()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Observe(4500, 5000, T0.AddMinutes(40));

        budget.Saw(["api", "graphql"], 1, "You have exceeded a secondary rate limit").ShouldBeTrue();
        // What RunAsync does next: GitHub's points are untouched by a secondary limit, and saying so ends nothing.
        budget.Observe(4000, 5000, T0.AddMinutes(40));

        budget.HeldUntil().ShouldBe(T0 + GhBudget.UnknownReset, "a secondary limit is a short pause, not the hour");
        budget.Holds(["pr", "view", "1"]).ShouldNotBeNull().ShouldContain("secondary");

        clock.Now = T0 + GhBudget.UnknownReset + TimeSpan.FromSeconds(1);
        budget.HeldUntil().ShouldBeNull();
        budget.Observe(3990, 5000, T0.AddMinutes(40));
        budget.HeldUntil().ShouldBeNull();
    }

    [Fact]
    public void ASecondaryRefusalNeverShortensAPrimaryHoldToTheHourlyReset()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Observe(0, 5000, T0.AddMinutes(40));

        // A call already in flight when the points ran out gets the secondary answer.
        budget.Saw(["api", "graphql"], 1, "You have exceeded a secondary rate limit").ShouldBeTrue();

        budget.HeldUntil().ShouldBe(T0.AddMinutes(40));
    }

    [Fact]
    public void APrimaryHoldEndsWhenGitHubSaysPointsAreBack()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        budget.Saw(["pr", "view", "1"], 1, "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeTrue();
        budget.HeldUntil().ShouldNotBeNull();

        // Past the pause a refusal with points left holds for (UnknownReset), GitHub's word that the points are back lifts it.
        clock.Now = T0 + GhBudget.UnknownReset + TimeSpan.FromSeconds(1);
        budget.Observe(5000, 5000, T0.AddMinutes(60));
        budget.HeldUntil().ShouldBeNull();
    }

    [Fact]
    public void ALowBudgetStretchesThePeriodicReadersAndAFullOneDoesNot()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        var minute = TimeSpan.FromMinutes(3);
        budget.Stretch(minute).ShouldBe(minute, "nothing said yet is not low");

        budget.Observe(3000, 5000, T0.AddMinutes(30));
        budget.Stretch(minute).ShouldBe(minute);

        budget.Observe(1000, 5000, T0.AddMinutes(30));
        budget.Low.ShouldBeTrue();
        budget.Stretch(minute).ShouldBe(minute * GhBudget.LowFactor);
        budget.Line().ShouldNotBeNull().ShouldContain("1000/5000");

        // Past the reset the points are back, whatever was last said.
        clock.Now = T0.AddMinutes(31);
        budget.Stretch(minute).ShouldBe(minute);
    }

    [Fact]
    public void TheStretchIsTieredX2Below30PercentX4Below10PercentAndX4WhileExhaustedAndHeld()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        var wait = TimeSpan.FromMinutes(2);

        budget.Observe(1600, 5000, T0.AddMinutes(30));
        budget.Stretch(wait).ShouldBe(wait, "32% left is not low");
        budget.Observe(1400, 5000, T0.AddMinutes(30));
        budget.Stretch(wait).ShouldBe(wait * 2, "28% left");
        budget.Observe(600, 5000, T0.AddMinutes(30));
        budget.Stretch(wait).ShouldBe(wait * 2, "12% left");
        budget.Observe(400, 5000, T0.AddMinutes(30));
        budget.Stretch(wait).ShouldBe(wait * 4, "8% left");
        budget.Observe(0, 5000, T0.AddMinutes(30));
        budget.HeldUntil().ShouldNotBeNull();
        budget.Stretch(wait).ShouldBe(wait * 4, "exhausted: held");
        // The probe that says when the points come back is never held, even then.
        budget.Holds(GhBudget.ProbeArgs).ShouldBeNull();
        budget.Holds(["pr", "list"]).ShouldNotBeNull();
    }

    [Fact]
    public void ThePrPollWaitsStretchThroughTheBudgetAndWhatTheNodeDidItselfDoesNot()
    {
        var clock = new Clock(T0);
        var budget = new GhBudget(clock);
        var schedule = new PrPollSchedule(clock, budget);
        const string Repo = "/r/pilot";

        schedule.Read(Repo, ["flight/a"], []);
        schedule.NextRead(Repo, "flight/a").ShouldBe(T0 + PrPollSchedule.StuckWait, "a full budget polls at the usual pace");

        budget.Observe(1000, 5000, T0.AddMinutes(30));
        schedule.Read(Repo, ["flight/a"], []);
        schedule.NextRead(Repo, "flight/a").ShouldBe(T0 + PrPollSchedule.StuckWait * 2, "20% left");

        budget.Observe(100, 5000, T0.AddMinutes(30));
        schedule.Read(Repo, ["flight/a"], []);
        schedule.NextRead(Repo, "flight/a").ShouldBe(T0 + PrPollSchedule.StuckWait * 4, "2% left");

        // A push or a queued merge is a person waiting: due within 30 s however little is left.
        schedule.MarkDue(Repo, "flight/a");
        schedule.NextRead(Repo, "flight/a").ShouldBe(T0 + PrPollSchedule.JustChanged);
    }

    [Fact]
    public void ACallTheHoldRefusedIsCountedBesideTheCallsAndOnTheWindowLine()
    {
        var clock = new Clock(T0);
        var counter = new GhCallCounter(clock);
        counter.Record(["pr", "view", "1"], "GhCli.A");
        counter.RecordRefused(["pr", "view", "2"], "GhCli.A");
        counter.RecordRefused(["pr", "view", "3"], "GhCli.B");

        clock.Now = T0.AddMinutes(16);
        var window = counter.Of(T0).ShouldNotBeNull();
        window.Calls.ShouldBe(1, "a refused call is never started, so never a call");
        window.Refused.ShouldBe(2);
        window.LogLine().ShouldContain("2 refused while GitHub held");

        var lines = new List<string>();
        counter.Roll(lines.Add).ShouldBeTrue();
        lines.Single().ShouldContain("2 refused");
    }

    [Fact]
    public void ACallInsideAScopeIsCountedUnderItsOuterNameAndOneOutsideIsNot()
    {
        var counter = new GhCallCounter(new Clock(T0));
        using (GhCallCounter.Scope("LegCommander.Prime"))
        {
            counter.Record(["api", "graphql"], "GhCli.ReadPriorityShapeAsync");
        }
        counter.Record(["api", "graphql"], "GhCli.ReadPriorityShapeAsync");

        var window = counter.Of(T0).ShouldNotBeNull();
        window.Kinds.Single().Callers.Select(c => c.Caller).ShouldBe(["GhCli.ReadPriorityShapeAsync", "LegCommander.Prime > GhCli.ReadPriorityShapeAsync"], ignoreOrder: true);
    }
}
