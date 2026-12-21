using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The gate every session the node starts by itself goes through: held while the 5-hour window is spent, said once with
/// until when, fail-open without fresh figures, and a priority repo's own limit. The compactor and the watchtower, whose
/// starts it also holds, are tried here; the planner's and the reviewer's are in the leg and review tests, on real planes.
/// </summary>
public sealed class StartGateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 10, 20, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly StartGate _gate;
    private readonly FakeWorkers _workers = new();
    private readonly List<CommandRequest> _said = [];
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-tower-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;

    public StartGateTests()
    {
        _options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = new NodeState(new InMemoryJournal(), _time);
        _gate = new StartGate(_state, _time);
        // Something to watch: a flight in the air with a leg flying.
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, WorkerJob = "w0000001" });
    }

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    [Fact]
    public void ACapOnFableHoldsOnlyAStartOnFableAndTheAccountLimitHoldsEveryStart()
    {
        var outage = new TurnOutage(_state);
        _gate.Outage = outage;
        // The account's week reads 84 % at its reset, so a Fable stop in it is Fable's own cap (PIL1510).
        var week = Start.AddDays(6);
        _state.PutUsage(new UsageRow
        {
            Account = new AccountRow { Email = "b@example.org" },
            SevenDay = new UsageWindow { UsedPercent = 84, ResetsAt = week },
            ReadAt = Start.AddMinutes(-1),
        });
        _state.PutSession(new SessionRow
        {
            Id = "f1000000", SessionId = "f1000000-0000-4000-8000-000000000000", Name = "de1-f1", Kind = SessionKind.Background, Cwd = "/w",
            Role = SessionRole.Worker, Flight = "TIA9", ContextTokens = 1, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0,
            StartedAt = Start.AddHours(-1), Model = "claude-fable-5-2", Account = "b@example.org", Gone = true,
            ApiError = "usage_limit_reached", ApiErrorResetsAt = week,
        });
        outage.JudgeLimit(_state.Sessions(), Start);
        outage.Look(_state.Sessions(), Start, _state.Usage());

        _gate.HoldBecause("f", 95, 100, "worker-start", "flight/TIA9", "TIA9 waits", model: "claude-fable-5-2").ShouldNotBeNull().Resets.ShouldBe(week);
        _gate.HoldBecause("o", 95, 100, "worker-start", "flight/TIA9", "TIA9 waits", model: "opus").ShouldBeNull();
        _gate.HoldBecause("n", 95, 100, "worker-start", "flight/TIA9", "TIA9 waits").ShouldBeNull();

        outage.OpenLimit(week, "test", Start);
        _gate.HoldBecause("o2", 95, 100, "worker-start", "flight/TIA9", "TIA9 waits", model: "opus").ShouldNotBeNull();
    }

    private Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
    {
        _said.Add(command);
        return Task.FromResult(_state.Complete(command, null));
    }

    private void Usage(double fiveHour, TimeSpan? resetsIn = null, double? week = null, TimeSpan? age = null) =>
        _state.PutUsage(new UsageRow
        {
            ReadAt = _time.GetUtcNow() - (age ?? TimeSpan.Zero),
            FiveHour = new UsageWindow { UsedPercent = fiveHour, ResetsAt = _time.GetUtcNow() + (resetsIn ?? TimeSpan.FromHours(2)) },
            SevenDay = week is { } w ? new UsageWindow { UsedPercent = w, ResetsAt = _time.GetUtcNow() + TimeSpan.FromDays(3) } : null,
        });

    private CardRow[] Cards(string kind) => [.. _state.Cards().Where(c => c.Kind == kind)];

    // A reading of the 5-hour window at the clock's now, with its reset at a fixed time (a window keeps its reset as the clock moves).
    private void Reading(double fiveHour, DateTimeOffset resets) =>
        _state.PutUsage(new UsageRow
        {
            ReadAt = _time.GetUtcNow(),
            FiveHour = new UsageWindow { UsedPercent = fiveHour, ResetsAt = resets },
        });

    // 80 % then, ten minutes later, `then` %, with the window resetting 60 minutes after the second reading.
    private DateTimeOffset Climb(double then)
    {
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(70);
        Reading(80, resets);
        _time.Advance(TimeSpan.FromMinutes(10));
        Reading(then, resets);
        return resets;
    }

    [Fact]
    public void TheReadOnlyLookHoldsWhereHoldBecauseWouldAndSaysNothing()
    {
        _state.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 97, ResetsAt = Start.AddHours(2) } });

        var looked = _gate.WouldHold(90).ShouldNotBeNull();
        looked.Say.ShouldContain("97 % spent");
        Cards("worker-start").ShouldBeEmpty();

        var held = _gate.HoldBecause("k", 90, 100, "worker-start", "flight/TIA9", "TIA9 waits").ShouldNotBeNull();
        held.ShouldBe(looked);
        Cards("worker-start").Length.ShouldBe(1);
        _gate.WouldHold(90).ShouldNotBeNull();
        _gate.HoldBecause("k", 90, 100, "worker-start", "flight/TIA9", "TIA9 waits").ShouldNotBeNull();
        Cards("worker-start").Length.ShouldBe(1);
    }

    [Fact]
    public void AProjectedHoldReadReadOnlyIsStillSaidByHoldBecauseAtItsOwnRank()
    {
        var resets = Climb(86);
        _gate.WouldHold(90).ShouldNotBeNull().Projected.ShouldBeTrue();
        Cards("worker-start").ShouldBeEmpty();

        _gate.HoldBecause("k", 90, 100, "worker-start", "flight/TIA9", "TIA9 waits").ShouldNotBeNull().Projected.ShouldBeTrue();
        Cards("worker-start").ShouldHaveSingleItem();

        // Looked at read-only once it is a plain hold, the rise in rank is still HoldBecause's to say.
        Reading(97, resets);
        _gate.WouldHold(90).ShouldNotBeNull().Projected.ShouldBeFalse();
        Cards("worker-start").ShouldHaveSingleItem();
        _gate.HoldBecause("k", 90, 100, "worker-start", "flight/TIA9", "TIA9 waits").ShouldNotBeNull();
        Cards("worker-start").Length.ShouldBe(2);
    }

    [Fact]
    public void TheReadOnlyLookWithAnOutageOpenSaysItsWordsAndSpendsNoProbe()
    {
        OpenOutage();
        _time.Advance(TurnOutage.ProbeEvery + TimeSpan.FromMinutes(1));
        var looked = _gate.WouldHold(90).ShouldNotBeNull();
        looked.Say.ShouldContain("not taking turns");
        _gate.WouldHold(90).ShouldNotBeNull();
        // The probe is still there for a start that asks.
        _gate.CheckOutage("probe").ShouldBeNull();
    }

    [Fact]
    public void AWindowUnderTheLimitButClimbingPastItBeforeItsResetHoldsAStartAndSaysSo()
    {
        var resets = Climb(86);

        var held = _gate.Check(90).ShouldNotBeNull();
        held.Resets.ShouldBe(resets);
        held.Say.ShouldStartWith("the 5-hour window is 86 % spent and heading for 100 % before ");
        held.Say.ShouldContain("at 0.6 % a minute (the limit is 90 %)");
        held.Say.ShouldContain("it goes on when the pace drops, or after ");
    }

    // 44 % then, eight minutes later, 48 %: a burst of 0.5 % a minute, with the window resetting `leftAfter` after the second reading.
    private DateTimeOffset Burst(TimeSpan leftAfter)
    {
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(8) + leftAfter;
        Reading(44, resets);
        _time.Advance(TimeSpan.FromMinutes(8));
        Reading(48, resets);
        return resets;
    }

    [Fact]
    public void PastTwoAndAHalfHoursABurstOfAWindowUnderAnEvenPaceHoldsNothing()
    {
        // SE1, 2026-12-15 09:22: 48 % spent, 3 h 12 min of the window gone, the status line green; a burst read as 0.5 % a minute held every
        // start as heading for 100 %. The window's own average, 0.25 % a minute, reaches 75 % by its reset.
        Burst(TimeSpan.FromMinutes(108));

        _gate.Check(98).ShouldBeNull();
    }

    [Fact]
    public void PastTwoAndAHalfHoursABurstOfAWindowAheadOfPaceHoldsAndSaysBothRates()
    {
        // 80 % then 84 % eight minutes later, with 3 h 8 min of the window gone: 0.5 % a minute lately, and 0.45 % on average.
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(120);
        Reading(80, resets);
        _time.Advance(TimeSpan.FromMinutes(8));
        Reading(84, resets);

        var held = _gate.Check(98).ShouldNotBeNull();
        held.Projected.ShouldBeTrue();
        held.Resets.ShouldBe(resets);
        held.Say.ShouldStartWith("the 5-hour window is 84 % spent and heading for 100 % before ");
        held.Say.ShouldContain("at 0.5 % a minute, and 0.4 % a minute on average since ");
    }

    [Fact]
    public void TheAverageAloneHoldsNothing()
    {
        // 78 % then 80 % fifteen minutes later, with 3 h 10 min of the window gone: the recent rate (0.13 % a minute) reaches 95 % by the reset,
        // under the limit, while the average (0.42 % a minute) would reach 126 %. The average only vetoes a hold the recent rate makes.
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(15 + 110);
        Reading(78, resets);
        _time.Advance(TimeSpan.FromMinutes(15));
        Reading(80, resets);

        _gate.Check(98).ShouldBeNull();
    }

    [Theory]
    [InlineData(151, 98, true)]
    [InlineData(150, 98, false)]
    [InlineData(61, 70, false)]
    [InlineData(60, 70, true)]
    public void TheAverageHasItsSayFromExactlyTwoAndAHalfHoursGoneUntilExactlyAnHourIsLeft(int leftMinutes, int limit, bool holds)
    {
        // The same burst (0.5 % a minute, 48 % spent) at the edges: 149 min gone holds on the recent rate, 150 is vetoed by the average
        // (0.32 % a minute, 96 % by the reset); 61 min left is vetoed (the average reaches 60 % against a 70 % limit), 60 is the end game.
        Burst(TimeSpan.FromMinutes(leftMinutes));

        (_gate.Check(limit) is not null).ShouldBe(holds);
    }

    [Theory]
    [InlineData(50)]
    [InlineData(200)]
    public void InTheWindowsFirstTwoAndAHalfHoursAndItsLastHourTheRecentRateIsThePace(int leftMinutes)
    {
        // The same burst holds where the average is not yet steady, and in the end game, where there is no room left to take it.
        Burst(TimeSpan.FromMinutes(leftMinutes));

        var held = _gate.Check(leftMinutes > 60 ? 98 : 60).ShouldNotBeNull();
        held.Projected.ShouldBeTrue();
        held.Say.ShouldContain("at 0.5 % a minute (the limit is ");
        held.Say.ShouldNotContain("average");
    }

    private string ReadingsPath => FiveHourReadingsFile.FileIn(_data);

    // 72, 75 and 78 % five minutes apart on a node that keeps its readings in the file; the window resets an hour after the last (0.6 % a minute).
    private DateTimeOffset ClimbOnAFileNode(string? email = null, int resetsAfterMinutes = 70)
    {
        var first = new NodeState(new InMemoryJournal(), _time);
        first.KeepReadingsIn(new FiveHourReadingsFile(ReadingsPath));
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(resetsAfterMinutes);
        foreach (var used in new[] { 72.0, 75.0, 78.0 })
        {
            first.PutUsage(new UsageRow
            {
                ReadAt = _time.GetUtcNow(),
                Account = email is null ? null : new AccountRow { Email = email },
                FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = resets },
            });
            if (used < 78)
            {
                _time.Advance(TimeSpan.FromMinutes(5));
            }
        }
        return resets;
    }

    // A node started after the climb: its journal restored the held usage, and it seeds its readings from the file.
    private NodeState Restarted(UsageRow held, bool withFile = true)
    {
        var restarted = new NodeState(new InMemoryJournal(), _time);
        restarted.PutUsage(held);
        if (withFile)
        {
            restarted.KeepReadingsIn(new FiveHourReadingsFile(ReadingsPath));
        }
        return restarted;
    }

    private UsageRow Held78(DateTimeOffset resets, string? email = null) => new()
    {
        ReadAt = _time.GetUtcNow(),
        Account = email is null ? null : new AccountRow { Email = email },
        FiveHour = new UsageWindow { UsedPercent = 78, ResetsAt = resets },
    };

    [Fact]
    public void ARestartedNodeKeepsThePaceItReadBeforeTheRestart()
    {
        var resets = ClimbOnAFileNode();

        var restarted = Restarted(Held78(resets));

        restarted.FiveHourReadings().Count.ShouldBe(3);
        var held = new StartGate(restarted, _time).Check(90).ShouldNotBeNull();
        held.Projected.ShouldBeTrue();
        held.Say.ShouldContain("heading for");
    }

    [Fact]
    public void ARestartedNodeWithNoFileReadsBlind()
    {
        var resets = ClimbOnAFileNode();

        var restarted = Restarted(Held78(resets), withFile: false);

        restarted.FiveHourReadings().Count.ShouldBe(1);
        new StartGate(restarted, _time).Check(90).ShouldBeNull();
    }

    [Fact]
    public void ReadingsOfAnotherAccountAreNotSeeded()
    {
        var resets = ClimbOnAFileNode("a@example.com");

        var restarted = Restarted(Held78(resets, "B@example.com"));

        restarted.FiveHourReadings().Count.ShouldBe(1);
        new StartGate(restarted, _time).Check(90).ShouldBeNull();
        // The same account in another case keeps them.
        Restarted(Held78(resets, "A@Example.com")).FiveHourReadings().Count.ShouldBe(3);
    }

    [Fact]
    public void ReadingsOfAWindowThatHasResetAreNotSeeded()
    {
        // The window resets 12 minutes after the first read; the restart is at 13 minutes, so the rows are 3 to 13 minutes old
        // (well inside ReadingsKept) and only the passed window can drop them.
        var resets = ClimbOnAFileNode(resetsAfterMinutes: 12);
        _time.Advance(TimeSpan.FromMinutes(3));

        var restarted = new NodeState(new InMemoryJournal(), _time);
        restarted.KeepReadingsIn(new FiveHourReadingsFile(ReadingsPath));

        resets.ShouldBeLessThan(_time.GetUtcNow());
        restarted.FiveHourReadings().ShouldBeEmpty();
    }

    [Fact]
    public void ReadingsFromTheFutureAreNotSeeded()
    {
        var now = _time.GetUtcNow();
        var resets = now + TimeSpan.FromMinutes(70);
        new FiveHourReadingsFile(ReadingsPath).Save(null,
        [
            new FiveHourReading(now - TimeSpan.FromMinutes(5), 75, resets),
            new FiveHourReading(now + TimeSpan.FromMinutes(5), 78, resets),
        ]);

        var restarted = new NodeState(new InMemoryJournal(), _time);
        restarted.KeepReadingsIn(new FiveHourReadingsFile(ReadingsPath));

        restarted.FiveHourReadings().Select(r => r.UsedPercent).ShouldBe([75.0]);
    }

    [Fact]
    public void ReadingsOlderThanTheKeepAreNotSeeded()
    {
        ClimbOnAFileNode();
        _time.Advance(NodeState.ReadingsKept - TimeSpan.FromMinutes(7));

        var restarted = new NodeState(new InMemoryJournal(), _time);
        restarted.KeepReadingsIn(new FiveHourReadingsFile(ReadingsPath));

        // The first reading (72 %) is 33 minutes old by now, the second 28 and the third 23.
        restarted.FiveHourReadings().Select(r => r.UsedPercent).ShouldBe([75.0, 78.0]);
    }

    [Fact]
    public void ALowRateLetsAStartGo()
    {
        Climb(80.5);

        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void ReadingsLessThanFiveMinutesApartProjectNothing()
    {
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(70);
        Reading(80, resets);
        _time.Advance(TimeSpan.FromMinutes(4));
        Reading(88, resets);

        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void StaleFiguresProjectNothing()
    {
        Climb(86);
        _time.Advance(StartGate.FreshFor + TimeSpan.FromMinutes(1));

        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void AMovedResetIsANewWindowAndTheOldReadingsDoNotCount()
    {
        Reading(80, _time.GetUtcNow() + TimeSpan.FromMinutes(70));
        _time.Advance(TimeSpan.FromMinutes(10));
        Reading(86, _time.GetUtcNow() + TimeSpan.FromHours(5));

        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void APriorityLimitIsJudgedTheSameWayASteepClimbHoldsAndAGentleOneDoesNot()
    {
        // 80 to 86 in ten minutes with an hour left reaches 98.
        Climb(86);
        _gate.Check(98).ShouldNotBeNull();
    }

    [Fact]
    public void AGentleClimbDoesNotHoldAtThePriorityLimit()
    {
        // 80 to 82 in ten minutes with an hour left reaches 94, under 98.
        Climb(82);
        _gate.Check(98).ShouldBeNull();
    }

    [Fact]
    public void AFlatRewriteAfterAClimbBringsTheRateDownAndTheStartGoes()
    {
        var resets = Climb(86);
        _gate.Check(90).ShouldNotBeNull();

        // The same figure written again, not journalled, is still a reading: the rate over the span falls with it.
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(4));
            Reading(86, resets);
        }

        _gate.Check(90).ShouldBeNull();
    }

    // five-hour-pace off (the owner, 2026-12-21): the window's pace holds nothing, neither as a projection nor blind; the plain limit still holds.
    private StartGate PaceOff(DateTimeOffset? startedAt = null) => new(_state, _time) { Pace = () => false, StartedAt = startedAt };

    [Fact]
    public void WithThePaceOffAClimbHeadingPastTheLimitHoldsNothing()
    {
        Climb(86);

        _gate.Check(90).ShouldNotBeNull().Projected.ShouldBeTrue();
        PaceOff().Check(90).ShouldBeNull();
    }

    [Fact]
    public void WithThePaceOffANodeJustStartedNearTheLimitHoldsNothingBlind()
    {
        Reading(78, _time.GetUtcNow() + TimeSpan.FromHours(2));

        Blind().Check(90).ShouldNotBeNull().Blind.ShouldBeTrue();
        PaceOff(_time.GetUtcNow()).Check(90).ShouldBeNull();
    }

    [Fact]
    public void WithThePaceOffAWindowSpentToTheLimitStillHolds()
    {
        var resets = Climb(91);

        var held = PaceOff().Check(90).ShouldNotBeNull();
        held.Projected.ShouldBeFalse();
        held.Resets.ShouldBe(resets);
        held.Say.ShouldBe($"the 5-hour window is 91 % spent (the limit is 90 %); it goes on after {resets.ToLocalTime():HH:mm}");
    }

    [Fact]
    public void ThePaceIsReadAtEachCheckSoAChangeOfTheSettingIsInForceAtOnce()
    {
        Climb(86);
        var pace = true;
        var gate = new StartGate(_state, _time) { Pace = () => pace };

        gate.Check(90).ShouldNotBeNull();
        pace = false;
        gate.Check(90).ShouldBeNull();
        pace = true;
        gate.Check(90).ShouldNotBeNull();
    }

    [Fact]
    public void WithThePaceOffTheSnapshotSaysNoHold()
    {
        Climb(86);

        _gate.CurrentHold().ShouldNotBeNull().Projected.ShouldBe(true);
        PaceOff().CurrentHold().ShouldBeNull();
    }

    [Fact]
    public void FiveHourPaceIsOnUnlessSetOffTakesOnOrOffAndKeepsItInTheFile()
    {
        NodeSettings.Keys.ShouldContain(NodeSettings.FiveHourPaceKey);
        NodeSettings.FiveHourPaceDefault.ShouldBeTrue();
        new NodeSettings().FiveHourPace.ShouldBeNull();
        new RoleModels(new NodeSettings()).FiveHourPace.ShouldBeTrue();

        var off = NodeSettings.With(new NodeSettings(), NodeSettings.FiveHourPaceKey, ["off"]).Settings.ShouldNotBeNull();
        off.FiveHourPace.ShouldBe(false);
        new RoleModels(off).FiveHourPace.ShouldBeFalse();
        NodeSettings.With(new NodeSettings(), NodeSettings.FiveHourPaceKey, ["on"]).Settings.ShouldNotBeNull().FiveHourPace.ShouldBe(true);
        NodeSettings.With(off, NodeSettings.FiveHourPaceKey, ["default"]).Settings.ShouldNotBeNull().FiveHourPace.ShouldBeNull();
        NodeSettings.With(new NodeSettings(), NodeSettings.FiveHourPaceKey, ["maybe"]).Error.ShouldBe("five-hour-pace takes on or off");

        Directory.CreateDirectory(_data);
        var file = Path.Combine(_data, "settings.json");
        off.Write(file);
        NodeSettings.Read(file).FiveHourPace.ShouldBe(false);
    }

    // A gate whose node started now: it has no pace of the window until its readings span RateNeedsSpan.
    private StartGate Blind() => new(_state, _time) { StartedAt = _time.GetUtcNow() };

    [Fact]
    public void ANodeJustStartedWithOneReadingNearTheLimitHoldsUntilItsBlindTimeEnds()
    {
        var gate = Blind();
        Reading(78, _time.GetUtcNow() + TimeSpan.FromHours(2));

        var held = gate.Check(90).ShouldNotBeNull();

        held.Projected.ShouldBeTrue();
        held.Resets.ShouldBe(Start + StartGate.BlindFor);
        held.Say.ShouldContain("the node started at");
        held.Say.ShouldContain("no pace");
    }

    [Fact]
    public void AWindowMoreThanTheMarginUnderTheLimitHoldsNothingBlind()
    {
        var gate = Blind();
        Reading(60, _time.GetUtcNow() + TimeSpan.FromHours(2));

        gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void ReadingsThatSpanFiveMinutesWithALowRiseLiftTheBlindHold()
    {
        var gate = Blind();
        var resets = _time.GetUtcNow() + TimeSpan.FromHours(2);
        Reading(78, resets);
        gate.Check(90).ShouldNotBeNull();

        _time.Advance(StartGate.RateNeedsSpan + TimeSpan.FromSeconds(30));
        Reading(79, resets);

        gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void ReadingsThatSpanFiveMinutesWithAFastRiseHoldAsAProjectionNotAsTheBlindHold()
    {
        var gate = Blind();
        var resets = _time.GetUtcNow() + TimeSpan.FromHours(2);
        Reading(78, resets);
        _time.Advance(StartGate.RateNeedsSpan + TimeSpan.FromSeconds(30));
        Reading(84, resets);

        var held = gate.Check(90).ShouldNotBeNull();

        held.Say.ShouldContain("heading for");
        held.Say.ShouldNotContain("no pace");
    }

    [Fact]
    public void PastTheBlindTimeASingleReadingHoldsNothingButThePlainLimit()
    {
        var gate = Blind();
        _time.Advance(StartGate.BlindFor + TimeSpan.FromSeconds(1));
        Reading(78, _time.GetUtcNow() + TimeSpan.FromHours(2));

        gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void AWindowExactlyTheMarginUnderTheLimitHoldsBlind()
    {
        var gate = Blind();
        Reading(90 - StartGate.BlindMargin, _time.GetUtcNow() + TimeSpan.FromHours(2));

        gate.Check(90).ShouldNotBeNull().Say.ShouldContain("no pace");
    }

    [Fact]
    public void StaleFiguresHoldNothingBlindEvenInsideTheBlindTime()
    {
        // The node "started" 25 minutes after the reading, so the blind time is still running when the figures are 31 minutes old.
        var gate = new StartGate(_state, _time) { StartedAt = _time.GetUtcNow() + TimeSpan.FromMinutes(25) };
        Reading(78, _time.GetUtcNow() + TimeSpan.FromHours(3));
        _time.Advance(StartGate.FreshFor + TimeSpan.FromMinutes(1));

        gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void AGateWithNoStartedAtHoldsNothingOnTheSameSingleReading()
    {
        Reading(78, _time.GetUtcNow() + TimeSpan.FromHours(2));

        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void AtTheLimitThePlainHoldWinsOverTheBlindOne()
    {
        var gate = Blind();
        Reading(91, _time.GetUtcNow() + TimeSpan.FromHours(2));

        var held = gate.Check(90).ShouldNotBeNull();

        held.Projected.ShouldBeFalse();
        held.Say.ShouldContain("is 91 % spent (the limit is 90 %)");
    }

    [Fact]
    public void TheBlindHoldRaisesOneHandledCardAndIsAnsweredAsAtTheLatest()
    {
        var gate = Blind();
        Reading(78, _time.GetUtcNow() + TimeSpan.FromHours(2));

        var held = gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();
        gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();

        Cards("kind").ShouldHaveSingleItem().Title.ShouldContain("no pace");
        gate.HeldAnswer(held).ShouldStartWith("held, at the latest until ");
    }

    [Fact]
    public void ServerReadsWhoseResetJittersRaiseOneHandledCardAndKeepTheHoldsUntilSteady()
    {
        // A climbing window read three times, as the server answers it: the same reset, a fraction of a second apart.
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(70);
        var jitter = new[] { ".016", ".424914", ".008767" };
        var untils = new List<DateTimeOffset?>();
        // A pace needs five minutes of readings: one first, then the three jittered ones.
        _state.HoldSource = _gate.CurrentHold;
        Reading(77, resets);
        _time.Advance(TimeSpan.FromMinutes(6));
        for (var i = 0; i < 3; i++)
        {
            var stamp = resets.ToString("yyyy-MM-dd'T'HH:mm:00", System.Globalization.CultureInfo.InvariantCulture) + jitter[i] + "+00:00";
            var row = UsageApi.Parse($$$"""{"five_hour":{"utilization":{{{80 + i * 3}}},"resets_at":"{{{stamp}}}"}}""", _time.GetUtcNow()).ShouldNotBeNull();
            _state.PutUsage(row, authoritative: true);
            _gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();
            untils.Add(_state.Usage().ShouldNotBeNull().Hold?.Until);
            _time.Advance(TimeSpan.FromMinutes(2));
        }

        Cards("kind").ShouldHaveSingleItem();
        untils[0].ShouldNotBeNull();
        untils.Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public void AHoldOnTheProjectionRaisesItsCardWithTheHeadingTextOncePerWindow()
    {
        var resets = Climb(86);

        _gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();
        _gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();

        var card = Cards("kind").ShouldHaveSingleItem();
        card.Title.ShouldStartWith("TIA9 waits to start its reviewer: the 5-hour window is 86 % spent and heading for");
        resets.ShouldBeGreaterThan(_time.GetUtcNow());
    }

    [Fact]
    public void AProjectionHoldThatReachesTheLimitInTheSameWindowRaisesTheCardAgainWithTheLimitText()
    {
        var resets = Climb(86);
        _gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull().Projected.ShouldBeTrue();

        // The same window, now at the limit: the plain hold carries the same reset, and its card must not keep reading "heading for".
        _time.Advance(TimeSpan.FromMinutes(2));
        Reading(91, resets);
        _gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull().Projected.ShouldBeFalse();
        _gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();

        var cards = Cards("kind");
        cards.Length.ShouldBe(2);
        cards.ShouldContain(c => c.Title.Contains("heading for"));
        cards.ShouldContain(c => c.Title.StartsWith("TIA9 waits to start its reviewer: the 5-hour window is 91 % spent (the limit is 90 %)", StringComparison.Ordinal));
    }

    private bool Held(string key = "k") =>
        _gate.HoldBecause(key, 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer") is not null;

    [Fact]
    public void AProjectionHoldThatFlickersOffAndOnWithinOneResetRaisesOneCard()
    {
        var resets = Climb(86);
        Held().ShouldBeTrue();

        // The pace drops under the limit for a sweep (the no-hold branch used to forget the line), then climbs again in the same window.
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(TimeSpan.FromMinutes(4));
            Reading(86, resets);
        }
        Held().ShouldBeFalse();
        _time.Advance(TimeSpan.FromMinutes(4));
        Reading(88, resets);
        Held().ShouldBeTrue();

        Cards("kind").ShouldHaveSingleItem();
    }

    [Fact]
    public void AStartHeldLetGoAndHeldAgainInTheSameWindowRaisesOneCard()
    {
        Usage(95, resetsIn: TimeSpan.FromHours(2));
        Held().ShouldBeTrue();

        // A later guard (admission's cap) let it go for a sweep: no hold is found, and the gate holds it again afterwards.
        _gate.HoldBecause("k", 99, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldBeNull();
        Held().ShouldBeTrue();

        Cards("kind").ShouldHaveSingleItem();
    }

    [Fact]
    public void AStartHeldTakenAndHeldAgainInTheSameWindowRaisesTwoCards()
    {
        Usage(95, resetsIn: TimeSpan.FromHours(2));
        Held().ShouldBeTrue();

        // The start went ahead (the window let it go, a later round asks again): the next hold is a new wait.
        _gate.Taken("k");
        Held().ShouldBeTrue();
        Held().ShouldBeTrue();

        Cards("kind").Length.ShouldBe(2);
    }

    [Fact]
    public void ATakenStartHeldAgainAfterANodeRestartInTheSameWindowIsSaidOnceMoreFromTheCardsNotTwice()
    {
        var journal = new InMemoryJournal();
        var first = new NodeState(journal, _time);
        var resets = _time.GetUtcNow() + TimeSpan.FromHours(2);
        first.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = resets } });
        var gate = new StartGate(first, _time);
        gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();
        gate.Taken("k");

        // The take is on the card, which the journal keeps: a restarted node says the new wait once, and only once.
        var restarted = new NodeState(journal, _time);
        restarted.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = resets } });
        var again = new StartGate(restarted, _time);
        again.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();
        again.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();

        restarted.CardsOf("kind", "flight/TIA9").Length.ShouldBe(2);
    }

    [Fact]
    public void AStartTakenAfterARestartEndsTheLineSaidBeforeIt()
    {
        var journal = new InMemoryJournal();
        var first = new NodeState(journal, _time);
        var resets = _time.GetUtcNow() + TimeSpan.FromHours(2);
        first.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = resets } });
        new StartGate(first, _time).HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();

        // Restarted: the start is taken without the gate holding it first, then held again in the same window.
        var restarted = new NodeState(journal, _time);
        restarted.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = resets } });
        var gate = new StartGate(restarted, _time);
        gate.Taken("k");
        gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull();

        restarted.CardsOf("kind", "flight/TIA9").Length.ShouldBe(2);
    }

    [Fact]
    public void AProjectionLineSaidBeforeARestartIsNotSaidAgainByTheBlindHoldAfterIt()
    {
        var journal = new InMemoryJournal();
        var first = new NodeState(journal, _time);
        var resets = _time.GetUtcNow() + TimeSpan.FromHours(2);
        first.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 80, ResetsAt = resets } });
        first.RaiseCard(CardBin.Handled, "kind", "flight/TIA9", "TIA9 waits to start its reviewer: projection", cause: $"k:{resets.ToUnixTimeSeconds()}:1");

        // After the restart the gate is blind (rank 0), below the projection line already said: nothing new.
        var restarted = new NodeState(journal, _time);
        restarted.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 80, ResetsAt = resets } });
        new StartGate(restarted, _time) { StartedAt = _time.GetUtcNow() }
            .HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull().Blind.ShouldBeTrue();

        restarted.CardsOf("kind", "flight/TIA9").ShouldHaveSingleItem();
    }

    [Fact]
    public void AStartTheGateLetsThroughButALaterGuardHoldsIsNotTakenSoItsLineStands()
    {
        var outage = OpenOutage();
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("start parser").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("plan flight").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(4));
        Ask("start parser").ShouldBeFalse();
        Ask("plan flight").ShouldBeTrue();

        // Admission holds the parser probe, so the caller never calls Taken; the next period's probe is the plan, and the parser is held
        // again with nothing new said (it was not taken, so its line stands).
        _time.Advance(TimeSpan.FromMinutes(5));
        Ask("start parser").ShouldBeTrue();
        Ask("plan flight").ShouldBeFalse();

        outage.IsOpen.ShouldBeTrue();
        Cards("next-step").Count(c => c.Title.StartsWith("TIA9 waits to start parser")).ShouldBe(1);
    }

    [Fact]
    public void TakenEndsOnlyItsOwnKeysLine()
    {
        Usage(95, resetsIn: TimeSpan.FromHours(2));
        Held("a").ShouldBeTrue();
        Held("b").ShouldBeTrue();
        _gate.Taken("a");
        Held("a").ShouldBeTrue();
        Held("b").ShouldBeTrue();

        Cards("kind").Length.ShouldBe(3);
    }

    [Fact]
    public void ARestartInsideTheSameResetRaisesNoSecondCardTheBlindHoldIncluded()
    {
        var journal = new InMemoryJournal();
        var first = new NodeState(journal, _time);
        var resets = _time.GetUtcNow() + TimeSpan.FromHours(2);
        var reading = new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 80, ResetsAt = resets } };
        first.PutUsage(reading);
        var gate = new StartGate(first, _time) { StartedAt = _time.GetUtcNow() };
        gate.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull().Blind.ShouldBeTrue();
        first.CardsOf("kind", "flight/TIA9").ShouldHaveSingleItem();

        // The node restarts: the journal restores the card and the usage, and the new gate is blind again.
        _time.Advance(TimeSpan.FromMinutes(1));
        var restarted = new NodeState(journal, _time);
        restarted.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 80, ResetsAt = resets } });
        var again = new StartGate(restarted, _time) { StartedAt = _time.GetUtcNow() };
        again.HoldBecause("k", 90, 99, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldNotBeNull().Blind.ShouldBeTrue();

        restarted.CardsOf("kind", "flight/TIA9").ShouldHaveSingleItem();
    }

    [Fact]
    public void ProjectionThenPlainThenProjectionAgainInOneWindowRaisesTwoCardsNotThree()
    {
        var resets = Climb(86);
        Held().ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(2));
        Reading(91, resets);
        Held().ShouldBeTrue();

        // Back under the limit but still climbing fast: a projection again, lower than the plain line already said.
        _time.Advance(TimeSpan.FromMinutes(2));
        _state.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 86, ResetsAt = resets } }, authoritative: true);
        _gate.Check(90).ShouldNotBeNull().Projected.ShouldBeTrue();
        Held().ShouldBeTrue();

        Cards("kind").Length.ShouldBe(2);
    }

    [Fact]
    public void OneWholePercentStepNearTheTopIsNoPaceAndTheStartGoes()
    {
        // 85 to 86 over five minutes with 100 minutes to the reset would read 0.2 % a minute and project 106 %: one rounding step, not a pace.
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(105);
        Reading(85, resets);
        _time.Advance(TimeSpan.FromMinutes(5));
        Reading(86, resets);

        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void AProjectionHoldAnswersAtTheLatestUntilItsResetAndThePlainHoldAnswersUntil()
    {
        Climb(86);
        var projected = _gate.Check(90).ShouldNotBeNull();
        _gate.HeldAnswer(projected).ShouldStartWith("held, at the latest until ");
        _gate.HeldAnswer(projected).ShouldContain("heading for");

        Usage(95);
        var plain = _gate.Check(90).ShouldNotBeNull();
        plain.Projected.ShouldBeFalse();
        _gate.HeldAnswer(plain).ShouldStartWith("held until ");
    }

    [Fact]
    public void TheStatusHoldLineReadsAtTheLatestForAProjectionHoldAndUntilForThePlainOne()
    {
        Climb(86);
        var projected = _gate.CurrentHold().ShouldNotBeNull();
        projected.Projected.ShouldBe(true);
        projected.Line(_time.GetUtcNow(), TimeZoneInfo.Utc).ShouldStartWith("held, at the latest until ");

        Usage(95);
        var plain = _gate.CurrentHold().ShouldNotBeNull();
        plain.Projected.ShouldBeNull();
        plain.Line(_time.GetUtcNow(), TimeZoneInfo.Utc).ShouldStartWith("held until ");
    }

    [Fact]
    public void ASpentWindowHoldsAStartAndSaysUntilWhenButNoFiguresOrStaleOnesHoldNothing()
    {
        _gate.Check(90).ShouldBeNull();

        Usage(89, resetsIn: TimeSpan.FromHours(2));
        _gate.Check(90).ShouldBeNull();

        Usage(95, resetsIn: TimeSpan.FromHours(2));
        var held = _gate.Check(90).ShouldNotBeNull();
        held.Resets.ShouldBe(_time.GetUtcNow().AddHours(2));
        held.Say.ShouldStartWith("the 5-hour window is 95 % spent (the limit is 90 %); it goes on after ");
        _gate.Check(98).ShouldBeNull();

        // The figures are old: nothing says the window is still spent, so the start goes ahead.
        _time.Advance(StartGate.FreshFor + TimeSpan.FromMinutes(1));
        _gate.Check(90).ShouldBeNull();
    }

    [Fact]
    public void AHeldStartSaysSoOncePerWindowAndOnceItHasResetItIsLetGo()
    {
        Usage(95, resetsIn: TimeSpan.FromHours(2));

        _gate.Hold("k", 90, 90, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldBeTrue();
        _gate.Hold("k", 90, 90, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldBeTrue();
        var card = Cards("kind").ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.Handled);
        card.Title.ShouldStartWith("TIA9 waits to start its reviewer: the 5-hour window is 95 % spent");

        _time.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        Usage(3, resetsIn: TimeSpan.FromHours(5));
        _gate.Hold("k", 90, 90, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldBeFalse();

        // Spent again in the next window: said again, as a new wait.
        Usage(96, resetsIn: TimeSpan.FromHours(5));
        _gate.Hold("k", 90, 90, "kind", "flight/TIA9", "TIA9 waits to start its reviewer").ShouldBeTrue();
        Cards("kind").Length.ShouldBe(2);
    }

    [Fact]
    public void TheWeekRingsOncePerWindowAndHoldsNothing()
    {
        Usage(10, week: 99);
        // A second flight in the air and one landed: each flying flight is offered a hold, the landed one is not.
        _state.PutFlight(_state.Flights().Single() with { Code = "TIA8", Branch = "flight/tia8" });
        _state.PutFlight(_state.Flights().First() with { Code = "TIA7", Branch = "flight/tia7", State = FlightState.Landed });

        _gate.Hold("k", 90, 90, "kind", "flight/TIA9", "x").ShouldBeFalse();
        _gate.Hold("k", 90, 90, "kind", "flight/TIA9", "x").ShouldBeFalse();

        var ring = Cards(StartGate.WeekKind).ShouldHaveSingleItem();
        (ring.Bin, ring.Title).ShouldBe((CardBin.ForYou, $"The 7-day window is 99 % spent; it resets {_time.GetUtcNow().AddDays(3).ToLocalTime():ddd HH:mm}"));
        // The golden card (#797, c3530): what happened, what to do in the first line, and buttons that do it: hold a flying flight (the
        // owner's hold) or take no new flights (maintenance). It offered no button before, then only a dismiss.
        ring.Summary.ShouldBe("Nothing stops by itself: hold the flights you can spare, or take no new ones, if the week should last.");
        ring.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe(
            [("Hold TIA8", Verbs.Ground, "flight/TIA8"), ("Hold TIA9", Verbs.Ground, "flight/TIA9"), ("Take no new flights", Verbs.Set, Verbs.NodeTarget)]);
        ring.Choices[0].Args.ShouldBe(["the 7-day window is 99 % spent"]);
        ring.Choices[2].Args.ShouldBe([NodeSettings.MaintenanceKey, "on"]);
        CardsPanelFixture.ShouldMatch("c3530", ring, title: false, ("TIA8", "PIL716"), ("TIA9", "PIL795"));

        // Under its limit, it rings nothing.
        _gate.RingWeek(100);
        Cards(StartGate.WeekKind).Length.ShouldBe(1);
    }

    [Fact]
    public void ALandedFlightsHoldButtonLeavesTheWeekCardAndTheOthersStay()
    {
        Usage(10, week: 99);
        _state.PutFlight(_state.Flights().Single() with { Code = "TIA8", Branch = "flight/tia8" });
        _gate.RingWeek(90);

        // TIA8 lands after the card was raised: its button goes, the other flight's and the node-wide one stay.
        _state.DropHoldChoiceOfLanded("TIA8");
        Cards(StartGate.WeekKind).ShouldHaveSingleItem().Choices.Select(c => c.Label).ShouldBe(["Hold TIA9", "Take no new flights"]);

        // Nothing left to drop for it: no change, and a flight with no button is a no-op.
        _state.DropHoldChoiceOfLanded("TIA8");
        _state.DropHoldChoiceOfLanded("TIA1");
        Cards(StartGate.WeekKind).ShouldHaveSingleItem().Choices.Select(c => c.Label).ShouldBe(["Hold TIA9", "Take no new flights"]);

        _state.DropHoldChoiceOfLanded("TIA9");
        Cards(StartGate.WeekKind).ShouldHaveSingleItem().Choices.Select(c => c.Label).ShouldBe(["Take no new flights"]);
    }

    [Fact]
    public void TheWeekLimitIsASettingThatTakesPercentAndDefaultsToNinety()
    {
        new RoleModels(null).WeekLimit.ShouldBe(90);
        var models = new RoleModels(NodeSettings.With(new NodeSettings(), "week-limit", ["75"]).Settings);
        models.WeekLimit.ShouldBe(75);
        NodeSettings.With(new NodeSettings(), "week-limit", ["101"]).Error.ShouldBe("week-limit takes the 7-day window's share in percent, above 0 and up to 100");
        NodeSettings.With(new NodeSettings { WeekLimit = 75 }, "week-limit", ["default"]).Settings.ShouldNotBeNull().WeekLimit.ShouldBeNull();
    }

    [Fact]
    public async Task ACompactionHeldByTheWindowSaysUntilWhenAndGoesByItselfOnceItHasReset()
    {
        var compactor = new Compactor(_state, new Watchtower(_state, _workers, Run, _options, _time), Run, _time) { Models = new RoleModels(null) };
        Session("w0000001", "du1-tia9-parser", flight: "TIA9", leg: "parser");
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = "/r/w", Owner = "w0000001", State = JobState.Running, LogPath = "/tmp/j1.log", Timeout = TimeSpan.FromHours(2), StartedAt = Start,
        });
        _time.Advance(TimeSpan.FromMinutes(50));
        Usage(95, resetsIn: TimeSpan.FromHours(1));

        await compactor.LookAsync(Ct);
        await compactor.LookAsync(Ct);

        _said.ShouldBeEmpty();
        var wait = Cards(Compactor.Kind).ShouldHaveSingleItem();
        wait.Title.ShouldStartWith("Compaction of du1-tia9-parser waits (idle 50 min with 180k of context, before its prompt cache went cold): the 5-hour window is 95 % spent");

        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        Usage(2, resetsIn: TimeSpan.FromHours(5));
        await compactor.LookAsync(Ct);

        _said.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.Compact);
        Cards(Compactor.Kind).Select(c => c.Title).ShouldContain(t => t.StartsWith("Compacted du1-tia9-parser", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACompactionOfAPriorityReposFlightGoesOnPastTheStartLimitAndOneWithNoFiguresGoesToo()
    {
        var settings = NodeSettings.With(new NodeSettings(), "priority-repos", ["tianwen"]).Settings;
        var compactor = new Compactor(_state, new Watchtower(_state, _workers, Run, _options, _time), Run, _time) { Models = new RoleModels(settings) };
        Session("w0000001", "du1-tia9-parser", flight: "TIA9", leg: "parser");
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = "dotnet test", Cwd = "/r/w", Owner = "w0000001", State = JobState.Running, LogPath = "/tmp/j1.log", Timeout = TimeSpan.FromHours(2), StartedAt = Start,
        });
        _time.Advance(TimeSpan.FromMinutes(50));

        // 95 % is past the start limit (90) and under the priority limit (98).
        Usage(95, resetsIn: TimeSpan.FromHours(1));
        await compactor.LookAsync(Ct);
        _said.ShouldHaveSingleItem();

        // A session of no flight takes the plain limit.
        Session("w0000002", "du1-solo", flight: null, leg: null);
        _state.PutJob(new JobRow
        {
            Id = "j2", Command = "make", Cwd = "/r/w", Owner = "w0000002", State = JobState.Running, LogPath = "/tmp/j2.log", Timeout = TimeSpan.FromHours(2), StartedAt = Start,
        });
        await compactor.LookAsync(Ct);
        _said.Count.ShouldBe(1);
        Cards(Compactor.Kind).ShouldContain(c => c.Title.StartsWith("Compaction of du1-solo waits", StringComparison.Ordinal));

        // No figures at all: it goes ahead.
        var open = new NodeState(new InMemoryJournal(), _time);
        _gate.Check(0.1).ShouldNotBeNull();
        new StartGate(open, _time).Check(0.1).ShouldBeNull();
    }

    [Fact]
    public async Task TheWatchtowerKeptByTheNodeWaitsForTheWindowAndStartsOnceItHasResetButARestartAskedForGoesAhead()
    {
        var tower = new Watchtower(_state, _workers, Run, _options, _time) { Pilot = "pilot" };
        Usage(95, resetsIn: TimeSpan.FromHours(1));

        await tower.LookAsync(Ct);
        await tower.LookAsync(Ct);

        _workers.Started.ShouldBeEmpty();
        var wait = Cards(Watchtower.Waits).ShouldHaveSingleItem();
        (wait.Bin, wait.Subject).ShouldBe((CardBin.Handled, Verbs.WatchtowerTarget));
        wait.Title.ShouldStartWith("The watchtower waits to start: the 5-hour window is 95 % spent");

        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(1));
        Usage(2, resetsIn: TimeSpan.FromHours(5));
        await tower.LookAsync(Ct);
        _workers.Started.ShouldHaveSingleItem();

        // A person's restart is theirs: it goes ahead over a spent window.
        Usage(99, resetsIn: TimeSpan.FromHours(5));
        // The first start's session is listed by now, so this is a restart and not a join of a start in flight.
        _time.Advance(tower.ShowUpGrace + TimeSpan.FromSeconds(1));
        (await tower.RestartAsync("by hand", Ct)).ShouldBeNull();
        _workers.Started.Count.ShouldBe(2);
    }

    // PIL791: an open outage holds every start but one probe per TurnOutage.ProbeEvery.
    private TurnOutage OpenOutage()
    {
        var outage = new TurnOutage(_state);
        _gate.Outage = outage;
        outage.AccountChanged(_time.GetUtcNow());
        return outage;
    }

    private bool Ask(string key) => _gate.Hold(key, 90, 90, "next-step", "flight/TIA9", $"TIA9 waits to {key}");

    [Fact]
    public void AStartAskedDuringAnOutageIsHeldWithOneCardAndGoesOnceTheOutageHasEnded()
    {
        var outage = OpenOutage();
        _time.Advance(TimeSpan.FromMinutes(1));

        Ask("start parser").ShouldBeTrue();
        Ask("start parser").ShouldBeTrue();
        Ask("plan flight").ShouldBeTrue();

        // One Handled card per waiting start, each saying it waits for sessions to take turns again; the outage's own ring is another kind.
        var waits = Cards("next-step");
        waits.Length.ShouldBe(2);
        waits.ShouldAllBe(c => c.Bin == CardBin.Handled);
        waits.Select(c => c.Title).ShouldBe([
            $"TIA9 waits to start parser: sessions are not taking turns since {Start.ToLocalTime():HH:mm}, so it waits until they take turns again",
            $"TIA9 waits to plan flight: sessions are not taking turns since {Start.ToLocalTime():HH:mm}, so it waits until they take turns again",
        ], ignoreOrder: true);

        // A session takes a turn: the outage ends and the starts that waited go.
        outage.Look([Turned("w0000001", _time.GetUtcNow())], _time.GetUtcNow());
        outage.IsOpen.ShouldBeFalse();
        Ask("start parser").ShouldBeFalse();
        Ask("plan flight").ShouldBeFalse();
        Cards("next-step").Length.ShouldBe(2);

        // Another outage is another wait, said again.
        _time.Advance(TimeSpan.FromHours(1));
        outage.AccountChanged(_time.GetUtcNow());
        Ask("start parser").ShouldBeTrue();
        Cards("next-step").Length.ShouldBe(3);
    }

    [Fact]
    public void OneStartPassesAsAProbeEveryFiveMinutesTheOldestOneFirst()
    {
        var outage = OpenOutage();

        // The outage's opening counts as the last probe: nothing passes before the period is over.
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("start parser").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("plan flight").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(2));
        Ask("start parser").ShouldBeTrue();
        Ask("plan flight").ShouldBeTrue();

        // Five minutes after the opening: the oldest asking start passes, the other does not.
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("plan flight").ShouldBeTrue();
        Ask("start parser").ShouldBeFalse();
        // The probe asks the gate again at its next step (the sweep's, then the command's own): still let through, and nothing said again.
        Ask("start parser").ShouldBeFalse();
        Cards("next-step").Count(c => c.Title.StartsWith("TIA9 waits to start parser")).ShouldBe(1);
        // The probe's start went ahead: the caller says so, and a later hold of it is a new wait.
        _gate.Taken("start parser");

        // Within the period nothing else passes.
        _time.Advance(TimeSpan.FromMinutes(3));
        Ask("plan flight").ShouldBeTrue();

        // The next period: the one that waited longest, the plan, is the probe; the start that went first is held again behind it, and says so again.
        _time.Advance(TimeSpan.FromMinutes(2));
        Ask("start parser").ShouldBeTrue();
        Ask("plan flight").ShouldBeFalse();
        Cards("next-step").Count(c => c.Title.StartsWith("TIA9 waits to start parser")).ShouldBe(2);
        Cards("next-step").Count(c => c.Title.StartsWith("TIA9 waits to plan flight")).ShouldBe(1);
        outage.IsOpen.ShouldBeTrue();
    }

    [Fact]
    public void AStartThatStoppedAskingIsNotWaitedForByTheProbe()
    {
        OpenOutage();
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("start parser").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(1));
        Ask("plan flight").ShouldBeTrue();

        // The older one is not asked for again (its leg went another way): once its last ask is older than a period, the other is the probe.
        _time.Advance(TimeSpan.FromMinutes(5));
        Ask("plan flight").ShouldBeFalse();
    }

    [Fact]
    public void AStartTheWindowHoldsDoesNotUseUpTheProbe()
    {
        OpenOutage();
        _time.Advance(TimeSpan.FromMinutes(6));
        Usage(95, resetsIn: TimeSpan.FromMinutes(30));

        // Held for the window, which says until when; the outage's probe is still there when the window has reset.
        Ask("start parser").ShouldBeTrue();
        Cards("next-step").ShouldHaveSingleItem().Title.ShouldContain("the 5-hour window is 95 % spent");

        _time.Advance(TimeSpan.FromMinutes(31));
        Usage(3, resetsIn: TimeSpan.FromHours(5));
        Ask("start parser").ShouldBeFalse();
    }

    private SessionRow Turned(string id, DateTimeOffset at) => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia9-" + id, Kind = SessionKind.Background, Cwd = "/r/w", Role = SessionRole.Worker,
        Flight = "TIA9", Leg = "parser", ContextTokens = 20_000, ContextWindow = 1_000_000, State = SessionState.Working, SpendWeighted = 0, LastResponseAt = at, StartedAt = Start,
    };

    private void Session(string id, string name, string? flight, string? leg) =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = "/r/w", Role = SessionRole.Worker,
            Flight = flight, Leg = leg, ContextTokens = 180_000, ContextWindow = 1_000_000, State = SessionState.Idle, SpendWeighted = 0, LastResponseAt = Start, StartedAt = Start,
        });
}
