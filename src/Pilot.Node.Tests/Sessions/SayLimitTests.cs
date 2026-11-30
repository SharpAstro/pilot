using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>While the account is on a usage or spend limit the node's own says wait for the reset and the brain is not asked (PIL1035). Fakes and a manual clock only.</summary>
public sealed class SayLimitTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string LimitText = "the intercom did not deliver it: You've hit your individual spend limit. Your 5-hour limit resets 8:50pm (Australia/Sydney)";

    private readonly ManualTime _time = new(new DateTimeOffset(2026, 11, 14, 3, 0, 0, TimeSpan.Zero));
    private readonly TempProfile _profile = new();
    private readonly FakeClaudeAgents _agents = new();
    private readonly NodeState _state;
    private readonly TurnOutage _outage;
    private readonly FakeSessionDelivery _delivery;
    private readonly SynchronizedLog _log = new SynchronizedLog();
    private readonly SessionMessenger _messenger;
    private readonly SessionTracker _tracker;
    private readonly SessionLedger _ledger;

    public SayLimitTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _outage = new TurnOutage(_state);
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);
        _delivery = new FakeSessionDelivery(_agents);
        _ledger = new SessionLedger(null, _time);
        _messenger = new SessionMessenger(_state, _tracker, _delivery, _log, ledger: _ledger) { Outage = _outage, Clock = _time };
    }

    public void Dispose() => _profile.Dispose();

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    private static CommandRequest Say(string who, params string[] text) =>
        new() { Verb = Verbs.Say, Target = Verbs.SessionTarget("b2c3d4e5"), Args = text, Who = who };

    private async Task BusySessionAsync()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);
    }

    private DateTimeOffset OpenLimit()
    {
        var until = AccountLimit.ParseText(LimitText, _time.GetUtcNow()).ShouldNotBeNull();
        _outage.OpenLimit(until, "test", _time.GetUtcNow());
        return until;
    }

    private void PassReset(DateTimeOffset until)
    {
        _time.Advance(until - _time.GetUtcNow() + TimeSpan.FromMinutes(1));
        _outage.Look(_state.Sessions(), _time.GetUtcNow());
    }

    [Fact]
    public async Task ANodeSayRefusedWithTheLimitTextOpensTheLimitUntilItsReset()
    {
        await BusySessionAsync();
        _delivery.RelayFailure = new SessionDeliveryException(LimitText["the intercom did not deliver it: ".Length..]);

        var result = await _messenger.SayAsync(Say(LegWatch.Who, "wake up"), Ct);

        result.Ok.ShouldBeFalse();
        var expected = AccountLimit.ParseText(LimitText, _time.GetUtcNow()).ShouldNotBeNull();
        _outage.LimitUntil.ShouldBe(expected);
    }

    [Fact]
    public async Task NodeSaysAreHeldWhileTheLimitIsOnThenDeliveredOnceEachInOrderAfterTheReset()
    {
        await BusySessionAsync();
        var until = OpenLimit();

        var first = await _messenger.SayAsync(Say(LegWatch.Who, "first"), Ct);
        var second = await _messenger.SayAsync(Say(LegWatch.Who, "second"), Ct);
        var again = await _messenger.SayAsync(Say(LegWatch.Who, "first"), Ct);

        _delivery.Relays.ShouldBeEmpty();
        first.Waiting.ShouldNotBeNull().ShouldContain($"{until.ToLocalTime():HH:mm}");
        second.Waiting.ShouldNotBeNull();
        again.Waiting.ShouldNotBeNull();

        PassReset(until);
        await _messenger.HeldDelivery;

        _delivery.Relays.Select(r => r.Text).ToArray().Length.ShouldBe(2);
        _delivery.Relays[0].Text.ShouldContain("first");
        _delivery.Relays[1].Text.ShouldContain("second");
        _outage.IsOpen.ShouldBeFalse();
    }

    [Fact]
    public async Task AnOwnersSayIsDeliveredDuringTheLimit()
    {
        await BusySessionAsync();
        OpenLimit();

        var result = await _messenger.SayAsync(Say("gui", "do this"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        _delivery.Relays.ShouldHaveSingleItem().Text.ShouldContain("do this");
    }

    [Fact]
    public async Task AnAskOfTheBrainDuringTheLimitFailsAtOnceNamingTheLimitAndTouchesNoStream()
    {
        var until = OpenLimit();
        var touched = false;
        var brain = new BrainClient(() => { touched = true; return null; }, _time) { Outage = _outage };

        var ex = await Should.ThrowAsync<BrainDownException>(() => brain.AskAsync("summary", "what is up", TimeSpan.FromSeconds(30), Ct));

        ex.Message.ShouldContain("usage limit");
        ex.Message.ShouldContain($"{until.ToLocalTime():HH:mm}");
        touched.ShouldBeFalse();
    }

    // A Fable cap (PIL1510): a stopped Fable session whose weekly reset the account's fresh figures read at 84 %, so it is the family's cap.
    private DateTimeOffset OpenFableCap()
    {
        var now = _time.GetUtcNow();
        var week = now.AddDays(6).AddHours(11);
        _state.PutUsage(new UsageRow
        {
            Account = new AccountRow { Email = "b@example.org" },
            FiveHour = new UsageWindow { UsedPercent = 30, ResetsAt = now.AddHours(3) },
            SevenDay = new UsageWindow { UsedPercent = 84, ResetsAt = week },
            ReadAt = now.AddMinutes(-1),
        });
        _state.PutSession(new SessionRow
        {
            Id = "c3000000", SessionId = "c3000000-0000-4000-8000-000000000000", Name = "de1-c3000000", Kind = SessionKind.Background, Cwd = "/work/tw",
            Role = SessionRole.Worker, Flight = "TIA3", ContextTokens = 1_000, ContextWindow = 200_000, State = SessionState.Idle, SpendWeighted = 0,
            StartedAt = now.AddHours(-1), Model = "claude-fable-5-2", Account = "b@example.org", Gone = true,
            ApiError = "usage_limit_reached", ApiErrorResetsAt = week,
        });
        var sessions = _state.Sessions();
        _outage.JudgeLimit(sessions, now);
        _outage.Look(sessions, now, _state.Usage());
        _outage.CapOf("Fable", now).ShouldNotBeNull();
        return week;
    }

    private void RunOn(string model) =>
        _state.PutSession(_state.Sessions().Single(s => s.Id.StartsWith("b2c3d4e5", StringComparison.Ordinal)) with { Model = model });

    [Fact]
    public async Task ANodeSayToASessionOnFableIsHeldWhileItsCapLastsAndDeliveredWhenItEnds()
    {
        await BusySessionAsync();
        RunOn("claude-fable-5-2");
        var week = OpenFableCap();

        var held = await _messenger.SayAsync(Say(LegWatch.Who, "wake up"), Ct);

        _delivery.Relays.ShouldBeEmpty();
        held.Waiting.ShouldNotBeNull().ShouldContain("Fable is on its cap");
        held.Waiting.ShouldContain(LocalMoment.Of(week, _time.GetUtcNow()));

        PassReset(week);
        await _messenger.HeldDelivery;

        _delivery.Relays.ShouldHaveSingleItem().Text.ShouldContain("wake up");
    }

    [Fact]
    public async Task ANodeSayToASessionOnOpusIsDeliveredWhileFablesCapLasts()
    {
        await BusySessionAsync();
        RunOn("claude-opus-5-5");
        OpenFableCap();

        var result = await _messenger.SayAsync(Say(LegWatch.Who, "wake up"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        _delivery.Relays.ShouldHaveSingleItem().Text.ShouldContain("wake up");
    }

    [Fact]
    public async Task TheBrainIsAskedUnlessItRunsOnTheCappedFamily()
    {
        OpenFableCap();
        var asked = false;
        var onSonnet = new BrainClient(() => { asked = true; return null; }, _time) { Outage = _outage, Model = () => "sonnet" };
        var onFable = new BrainClient(() => { asked = true; return null; }, _time) { Outage = _outage, Model = () => "claude-fable-5-2" };

        var ex = await Should.ThrowAsync<BrainDownException>(() => onFable.AskAsync("summary", "x", TimeSpan.FromSeconds(30), Ct));
        ex.Message.ShouldContain("Fable");
        asked.ShouldBeFalse();

        // The other family is let through to the stream (here none is up, so it is that, not the cap, that refuses).
        var other = await Should.ThrowAsync<BrainDownException>(() => onSonnet.AskAsync("summary", "x", TimeSpan.FromSeconds(30), Ct));
        other.Message.ShouldNotContain("cap");
    }

    private async Task IdleReviewerAsync()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-rev", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-rev", "done", cwd: Cwd));
        await _tracker.PollAsync(Ct);
        _ledger.Started("b2c3d4e5", "pil5-say-rev", SessionRoles.Resolve("pil5-say-rev", background: true), SessionStartReasons.FlightReview, "opus");
    }

    private async Task HeldThenStoppedAsync(string reason, string by)
    {
        await IdleReviewerAsync();
        var until = OpenLimit();
        var held = await _messenger.SayAsync(Say(LegWatch.Who, "Finish now"), Ct);
        held.Waiting.ShouldNotBeNull();
        _time.Advance(TimeSpan.FromSeconds(14));
        _ledger.Stopped([AgentRows.SessionB, "b2c3d4e5"], reason, by);

        PassReset(until);
        await _messenger.HeldDelivery;
    }

    [Fact]
    public async Task ASayHeldToASessionThenStoppedOnMergeIsDroppedAtTheReset()
    {
        await HeldThenStoppedAsync(SessionEndReasons.Merged, LegWatch.Who);

        _delivery.Resumes.ShouldBeEmpty();
        _delivery.Relays.ShouldBeEmpty();
        var dropped = _log.ToString().Split((char)10).Where(l => l.Contains("way=none dropped:", StringComparison.Ordinal)).ToArray();
        dropped.ShouldHaveSingleItem().ShouldContain("stopped on merge");
        dropped[0].ShouldContain("session/b2c3d4e5");
    }

    [Fact]
    public async Task ASayHeldToASessionAPersonStoppedSinceIsDroppedAtTheReset()
    {
        await HeldThenStoppedAsync($"{SessionEndReasons.Person}: done with it", "person");

        _delivery.Resumes.ShouldBeEmpty();
        _delivery.Relays.ShouldBeEmpty();
        var dropped = _log.ToString().Split((char)10).Where(l => l.Contains("way=none dropped:", StringComparison.Ordinal)).ToArray();
        var line = dropped.ShouldHaveSingleItem();
        line.ShouldContain("session/b2c3d4e5");
        line.ShouldContain("stopped by a person: done with it");
        line.ShouldContain("since the say was held");
    }

    [Fact]
    public async Task ASayHeldToAnIdleSessionNobodyStoppedIsStillResumedAtTheReset()
    {
        await IdleReviewerAsync();
        var until = OpenLimit();
        (await _messenger.SayAsync(Say(LegWatch.Who, "keep going"), Ct)).Waiting.ShouldNotBeNull();

        PassReset(until);
        await _messenger.HeldDelivery;

        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldContain("keep going");
        _log.ToString().ShouldNotContain("dropped:");
    }

    [Fact]
    public async Task TheNodeDoesNotResumeAWoundDownSessionButAnOwnersSayStillDoes()
    {
        await IdleReviewerAsync();
        _ledger.Stopped([AgentRows.SessionB, "b2c3d4e5"], SessionEndReasons.Merged, LegWatch.Who);

        var node = await _messenger.SayAsync(Say(LegWatch.Who, "wake up"), Ct);

        node.Ok.ShouldBeFalse();
        node.Error.ShouldNotBeNull().ShouldContain("the node does not wake a wound-down session");
        _delivery.Resumes.ShouldBeEmpty();

        var owner = await _messenger.SayAsync(Say("gui", "are you there"), Ct);

        owner.Ok.ShouldBeTrue(owner.Error);
        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldContain("are you there");
    }

    [Fact]
    public async Task TheNodeDoesNotResumeASessionOfALandedFlightButAnOwnersSayStillDoes()
    {
        _state.PutFlight(new FlightRow
        {
            Code = "PIL5", Repo = "pilot", RepoPath = "/r", Issue = 5, Title = "t", Branch = "flight/pil5", Worktree = "/nowhere/pil5", Base = "main",
            State = FlightState.Landed, CreatedAt = _time.GetUtcNow(), LandedAt = _time.GetUtcNow(), ReviewRounds = [],
        });
        // The flight reviewer's name carries the flight, so the session keeps it once the flight landed.
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-pil5-review", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-pil5-review", "done", cwd: Cwd));
        await _tracker.PollAsync(Ct);
        _state.Sessions().Single(s => s.Id == "b2c3d4e5").Flight.ShouldBe("PIL5");

        var node = await _messenger.SayAsync(Say(LegWatch.Who, "wake up"), Ct);

        node.Ok.ShouldBeFalse();
        node.Error.ShouldNotBeNull().ShouldContain("PIL5 has landed");
        _delivery.Resumes.ShouldBeEmpty();

        var owner = await _messenger.SayAsync(Say("gui", "are you there"), Ct);

        owner.Ok.ShouldBeTrue(owner.Error);
        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldContain("are you there");
    }

    [Fact]
    public async Task TheNodeDoesNotCompactAWoundDownSession()
    {
        await IdleReviewerAsync();
        _ledger.Stopped([AgentRows.SessionB, "b2c3d4e5"], SessionEndReasons.Merged, LegWatch.Who);

        var result = await _messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = Verbs.SessionTarget("b2c3d4e5"), Args = [], Who = LegWatch.Who }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("the node does not wake a wound-down session");
        _delivery.Resumes.ShouldBeEmpty();
    }
}
