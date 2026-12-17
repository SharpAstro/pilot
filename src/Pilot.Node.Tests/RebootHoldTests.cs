using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A reboot request that stands (#916) holds everything new on the node: each start kind is refused with the request's words and spends no
/// attempt, round or card, no session that is not live is woken, a queued job stays queued, the node's own outward steps wait, a session that came
/// up after the request is told once, a node made again on the same data folder carries the request on, and cancel lets each held start go.
/// In memory: fake launcher, fake clock, fake jobs; nothing here starts a process or waits on the wall clock.
/// </summary>
public sealed partial class RebootHoldTests : LegCommanderTestsBase
{
    private static readonly DateTimeOffset At = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _clockAt = new(At);
    private readonly RebootHold _hold = new();
    private string _folder => Path.Combine(_root, "reboot");
    private readonly List<(string Id, string Text)> _told = [];
    private readonly List<bool> _maintenance = [];

    public RebootHoldTests() => _legs.Gate = new StartGate(_state, _clockAt) { Reboot = _hold };

    private RebootPrep Prep(RebootHold? hold = null) => new(_state, _clockAt, _folder, hold ?? _hold)
    {
        Say = (id, text, _) => { _told.Add((id, text)); return Task.FromResult(true); },
        End = (_, _, _) => Task.CompletedTask,
        SetMaintenance = _maintenance.Add,
    };

    private void Session(string id, string name, SessionState state = SessionState.Working, string? flight = "TIA1") =>
        _state.PutSession(new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = ".", Role = SessionRole.Worker, Flight = flight,
            ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = At.AddHours(-1), StartReason = SessionStartReasons.LegLaunch,
        });

    public static TheoryData<string> StartReasons()
    {
        var data = new TheoryData<string>();
        foreach (var field in typeof(SessionStartReasons).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)))
        {
            // A start that went before the ledger, and the catch-all, are no start the node makes.
            if (field.GetRawConstantValue() is string reason && reason is not (SessionStartReasons.BeforeLedger or SessionStartReasons.Other))
            {
                data.Add(reason);
            }
        }
        return data;
    }

    [GeneratedRegex(@"\d{1,2}:\d{2}")]
    private static partial Regex ClockTime();

    // The launcher every start of the node goes through: with a request standing it starts nothing, whatever kind asked (a worker, a go-around,
    // a validator, a ticker, a planner, a reviewer of either kind, a fixer, an investigator, a designer, the watchtower, a compaction).
    [Theory]
    [MemberData(nameof(StartReasons))]
    public async Task TheLauncherStartsNothingOfAnyKindWhileARequestStandsAndStartsItOnceCancelled(string reason)
    {
        var inner = new FakeWorkers();
        var launcher = new LoggingWorkerLauncher(inner, TextWriter.Null, new ClaudeJobState(Path.Combine(_folder, "jobs")), _clockAt) { Reboot = _hold };
        var prep = Prep();
        await prep.RequestAsync("seb", "kernel", Ct);

        var refused = await Should.ThrowAsync<FlightException>(() => launcher.StartAsync(new WorkerStart("se1-x", "/r", null, "brief", null, null, Reason: reason), Ct));

        refused.Message.ShouldBe(RebootHold.Words);
        ClockTime().IsMatch(refused.Message).ShouldBeFalse();
        inner.Started.ShouldBeEmpty();

        prep.Cancel("seb");

        (await launcher.StartAsync(new WorkerStart("se1-x", "/r", null, "brief", null, null, Reason: reason), Ct)).ShouldNotBeNullOrEmpty();
        inner.Started.Count.ShouldBe(1);
    }

    // The gate says it once per request, in words with no clock time, whichever key asks and however often the sweep does.
    [Fact]
    public async Task TheGateHoldsEveryKeyAndSaysItOncePerRequestWithNoClockTimeAndLetsGoOnCancel()
    {
        var gate = new StartGate(_state, _clockAt) { Reboot = _hold };
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        string[] keys = ["start-leg flight/TIA1/parser", "plan-flight flight/TIA1", "start-review flight/TIA1", "investigate x", "compact w1", "watchtower"];

        for (var sweep = 0; sweep < 3; sweep++)
        {
            foreach (var key in keys)
            {
                var held = gate.HoldBecause(key, 90, 90, "next-step", "flight/TIA1", "TIA1 waits", model: null).ShouldNotBeNull();
                held.Reboot.ShouldBeTrue();
                gate.HeldAnswer(held).ShouldContain("pilot node reboot cancel or done");
                ClockTime().IsMatch(gate.HeldAnswer(held)).ShouldBeFalse();
            }
        }

        _state.Cards().Count(c => c.Kind == "next-step").ShouldBe(keys.Length);
        gate.CheckLimit().ShouldNotBeNull();

        prep.Cancel("seb");

        foreach (var key in keys)
        {
            gate.HoldBecause(key, 90, 90, "next-step", "flight/TIA1", "TIA1 waits").ShouldBeNull();
        }
    }

    // A leg's worker, a go-around, a planner, a flight reviewer, a PR opening and a merge by the node.
    [Theory]
    [InlineData(Verbs.StartLeg, "flight/TIA1/parser")]
    [InlineData(Verbs.GoAround, "flight/TIA1/parser")]
    [InlineData(Verbs.PlanFlight, "flight/TIA1")]
    [InlineData(Verbs.OpenPr, "flight/TIA1")]
    [InlineData(Verbs.Merge, "flight/TIA1")]
    public async Task EachLegCommanderStartAndTheNodesOwnOutwardStepIsRefusedWithTheWordsAndSpendsNothing(string verb, string target)
    {
        await FlightWithTwoLegs();
        var before = L("parser");
        await Prep().RequestAsync("seb", "", Ct);

        var result = await Leg(verb, target, "a reason");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(RebootHold.Words);
        _workers.Started.ShouldBeEmpty();
        L("parser").GoArounds.ShouldBe(before.GoArounds);
        L("parser").State.ShouldBe(before.State);
    }

    // The person's own merge only asks GitHub: it is not held by the request.
    [Fact]
    public async Task AMergeThePersonPressesIsNotRefusedByTheRequest()
    {
        await FlightWithTwoLegs();
        await Prep().RequestAsync("seb", "", Ct);

        var result = await _legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = "flight/TIA1", Args = ["abcdefg"], Who = "gui" }, Ct);

        (result.Error ?? "").ShouldNotContain(RebootHold.Words);
    }

    [Fact]
    public async Task ACancelLetsAHeldLegStartGo()
    {
        await FlightWithTwoLegs();
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeFalse();

        prep.Cancel("seb");

        ((await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Error ?? "").ShouldNotContain(RebootHold.Words);
    }

    // A job or check handed over while a request stands is accepted and stays queued, its Step saying why; it starts once the request ends.
    [Fact]
    public async Task AQueuedJobAndACheckWaitWithTheReasonAndStartOnceTheRequestEnds()
    {
        var fake = new FakeJobLauncher(_clockAt);
        var jobs = new JobRunner(_state, new NodeOptions(Path.Combine(_root, "n.sock"), Path.Combine(_root, "data")), _clockAt)
        {
            Launcher = fake, Reboot = _hold, Say = (command, _) => Task.FromResult(_state.Complete(command, null)),
        };
        _state.PutSession(new SessionRow
        {
            Id = "a1b2c3d4", SessionId = "a1b2c3d4-0000-4000-8000-000000000000", Name = "se1-tia1-parser", Kind = SessionKind.Background, Cwd = _root,
            Role = SessionRole.Worker, Flight = "TIA1", Leg = "parser", ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0, StartedAt = At,
        });
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);

        var run = jobs.Run(new CommandRequest { Verb = Verbs.Run, Target = "session/a1b2c3d4", Args = [Verbs.AloneArg, _root, "0", "echo 'hi'; exit 0"], Who = "se1-tia1-parser" }).Made.ShouldNotBeNull();
        jobs.Dispatch(new JobRunner.HandedOver(_state.Jobs().Single(j => j.Id == run)));

        _state.Jobs().Single(j => j.Id == run).State.ShouldBe(JobState.Queued);
        _state.Jobs().Single(j => j.Id == run).Step.ShouldNotBeNull().ShouldContain(RebootHold.Words);
        fake.Starts.ShouldBeEmpty();

        prep.Cancel("seb");
        jobs.Dispatch(JobRunner.LookAgain.Instance);

        fake.Starts.Count.ShouldBe(1);
    }

    // A say by the node to a session that is not live does not resume it; the person's own say is not held by the request.
    [Fact]
    public async Task ASayByTheNodeToASessionThatIsNotLiveDoesNotResumeItWhileARequestStands()
    {
        using var profile = new TempProfile();
        var agents = new FakeClaudeAgents();
        var tracker = new SessionTracker(_state, agents, profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        var delivery = new FakeSessionDelivery(agents);
        var messenger = new SessionMessenger(_state, tracker, delivery, TextWriter.Synchronized(new StringWriter())) { Reboot = _hold };
        _state.PutSession(new SessionRow
        {
            Id = AgentRows.SessionA[..8], SessionId = AgentRows.SessionA, Name = "se1-tia1-parser", Kind = SessionKind.Background, Cwd = profile.Folder, Role = SessionRole.Worker,
            Flight = "TIA1", ContextTokens = 0, ContextWindow = 0, SpendWeighted = 0, State = SessionState.Ended, StartedAt = At.AddHours(-1),
        });
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);

        var result = await messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(AgentRows.SessionA[..8]), Args = ["wake up"], Who = LegWatch.Who }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(RebootHold.Words);
        delivery.Calls.ShouldBeEmpty();

        prep.Cancel("seb");
        var after = await messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(AgentRows.SessionA[..8]), Args = ["wake up"], Who = LegWatch.Who }, Ct);

        (after.Error ?? "").ShouldNotContain(RebootHold.Words);
    }

    // A session whose start was out when the request came shows up live later: told once, and on the list.
    [Fact]
    public async Task ASessionThatWentLiveAfterTheRequestIsToldOnceAndARequestWithNobodyLiveIsReadyAtOnce()
    {
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        prep.Ready.ShouldBeTrue();

        Session("w9", "se1-tia1-late");
        await prep.TickAsync(Ct);
        await prep.TickAsync(Ct);

        _told.Select(t => t.Id).ShouldBe(["w9"]);
        prep.Sessions.Select(s => s.SessionId).ShouldBe(["w9"]);
        prep.Ready.ShouldBeFalse();
    }

    // A node made again on the same data folder carries the request on: held, maintenance on, nobody told twice, a saved one still saved.
    [Fact]
    public async Task ANodeMadeAgainOnTheSameFolderCarriesTheRequestOnAndTellsNobodyTwice()
    {
        Session("w1", "se1-tia1-one");
        Session("w2", "se1-tia1-two", flight: null);
        var first = Prep();
        await first.RequestAsync("seb", "kernel", Ct);
        var file = first.Sessions.Single(s => s.SessionId == "w1").File;
        await File.WriteAllTextAsync(file, "saved", Ct);
        // Its turn is over, so its file counts.
        _state.PutSession(_state.Sessions().Single(s => s.Id == "w1") with { State = SessionState.Idle });
        await first.TickAsync(Ct);
        _told.Count.ShouldBe(2);
        File.Exists(first.RequestFile).ShouldBeTrue();

        var again = new RebootHold();
        var second = Prep(again);
        _maintenance.Clear();
        second.Resume();
        await second.TickAsync(Ct);

        again.Stands.ShouldBeTrue();
        second.Requested.ShouldBeTrue();
        _maintenance.ShouldBe([true]);
        _told.Count.ShouldBe(2);
        second.Sessions.Single(s => s.SessionId == "w1").Outcome.ShouldBe("saved");
        second.Sessions.Single(s => s.SessionId == "w2").Outcome.ShouldBeNull();

        second.Cancel("seb");

        again.Stands.ShouldBeFalse();
        File.Exists(second.RequestFile).ShouldBeFalse();
        Prep(new RebootHold()).Requested.ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnreadableRecordIsSaidOnOneCardAndEndsNothingByItself()
    {
        Directory.CreateDirectory(_folder);
        await File.WriteAllTextAsync(Path.Combine(_folder, "request.json"), "{ not json", Ct);
        var held = new RebootHold();
        var prep = Prep(held);

        prep.Resume();
        prep.Resume();

        _state.Cards().Count(c => c.Kind == RebootPrep.Kind && c.Title.Contains("could not be read")).ShouldBe(1);
        _maintenance.ShouldBeEmpty();
        held.Stands.ShouldBeFalse();
    }

    [Fact]
    public async Task MaintenanceThatWasOnBeforeTheRequestStaysOnAfterACancel()
    {
        var prep = Prep();
        prep.MaintenanceOn = () => true;
        await prep.RequestAsync("seb", "", Ct);
        _maintenance.Clear();

        prep.Cancel("seb");

        _maintenance.ShouldBeEmpty();
    }
}
