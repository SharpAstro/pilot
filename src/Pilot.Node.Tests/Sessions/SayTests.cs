using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// A messenger log that concurrent says can write to and a test can read. <c>TextWriter.Synchronized</c> serialises the writes but
/// its <c>ToString</c> is the type name, and a plain <c>StringWriter</c> throws "Destination is too short" under concurrent writes.
/// </summary>
internal sealed class SynchronizedLog : TextWriter
{
    private readonly StringWriter _inner = new StringWriter();
    private readonly TextWriter _sync;

    public SynchronizedLog() => _sync = TextWriter.Synchronized(_inner);

    public override System.Text.Encoding Encoding => _inner.Encoding;

    public override void Write(char value) => _sync.Write(value);

    public override void Write(string? value) => _sync.Write(value);

    public override void WriteLine(string? value) => _sync.WriteLine(value);

    public override Task WriteAsync(string? value) => _sync.WriteAsync(value);

    public override Task WriteLineAsync(string? value) => _sync.WriteLineAsync(value);

    /// <summary>The text written so far.</summary>
    public override string ToString()
    {
        lock (_sync)
        {
            return _inner.ToString();
        }
    }
}

/// <summary>
/// The <c>claude</c> calls behind <c>say</c>, recorded and never run. A test says what the listing shows after a stop and
/// after a resume, as Claude Code would.
/// </summary>
internal sealed class FakeSessionDelivery(FakeClaudeAgents agents) : ISessionDelivery
{
    /// <summary>The session id a resume continues under, unless a test says otherwise.</summary>
    public const string Copy = "d4e5f6a7-0000-4000-8000-000000000004";

    private readonly List<string> _calls = [];

    /// <summary>Every call, in order: <c>stop &lt;session&gt;</c>, <c>resume &lt;session&gt;</c>, <c>relay &lt;name&gt;</c>.</summary>
    public IReadOnlyList<string> Calls
    {
        get
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }
    }

    private readonly List<ResumeRequest> _resumes = [];
    private readonly List<RelayRequest> _relays = [];

    /// <summary>Every resume asked for, as a snapshot taken under the lock the writes hold (a list read while another thread adds throws).</summary>
    public IReadOnlyList<ResumeRequest> Resumes
    {
        get
        {
            lock (_calls)
            {
                return [.. _resumes];
            }
        }
    }

    /// <summary>The session id a resume continues under: <see cref="Copy"/>, or the resumed one's own for a resume in place.</summary>
    public string? ResumesAs { get; set; }

    /// <summary>Every relay asked for, as a snapshot under the same lock as the writes.</summary>
    public IReadOnlyList<RelayRequest> Relays
    {
        get
        {
            lock (_calls)
            {
                return [.. _relays];
            }
        }
    }

    /// <summary>The listing once the stopped session's process has gone.</summary>
    public string? ListingAfterStop { get; set; }

    /// <summary>A stop that does not take: what the delivery throws (the process still runs after the wait).</summary>
    public SessionDeliveryException? StopFailure { get; set; }

    /// <summary>The listing once the copy runs.</summary>
    public string? ListingAfterResume { get; set; }

    /// <summary>The route a relay reports: what the real one names in the log.</summary>
    public string RelayRoute { get; set; } = "direct";

    /// <summary>What the relay answers, or the failure it throws.</summary>
    public SessionDeliveryException? RelayFailure { get; set; }

    /// <summary>Run during the stop, before it returns: a node stop landing in the middle of a say's stop.</summary>
    public Func<Task>? DuringStop { get; set; }

    /// <summary>True once any token handed to a delivery call was already cancelled when the call ran or ended.</summary>
    public bool AnyTokenCancelled { get; private set; }

    public async Task StopAsync(string sessionId, CancellationToken cancellationToken)
    {
        Record($"stop {sessionId}");
        if (DuringStop is { } duringStop)
        {
            await duringStop();
        }
        Watch(cancellationToken);
        if (StopFailure is { } failure)
        {
            throw failure;
        }
        if (ListingAfterStop is { } listing)
        {
            agents.Json = listing;
        }
    }

    private void Watch(CancellationToken token)
    {
        if (token.IsCancellationRequested)
        {
            AnyTokenCancelled = true;
        }
    }

    /// <summary>A resume the delivery refuses: what it throws, after recording the call.</summary>
    public SessionDeliveryException? ResumeFailure { get; set; }

    /// <summary>Run once the copy is listed and before the resume returns: a poll that lands mid-resume.</summary>
    public Func<Task>? DuringResume { get; set; }

    public async Task<string> ResumeAsync(ResumeRequest request, CancellationToken cancellationToken)
    {
        Record($"resume {request.SessionId}");
        Watch(cancellationToken);
        lock (_calls)
        {
            _resumes.Add(request);
        }
        if (ResumeFailure is { } refused)
        {
            throw refused;
        }
        if (ListingAfterResume is { } listing)
        {
            agents.Json = listing;
        }
        if (DuringResume is { } during)
        {
            await during();
        }
        Watch(cancellationToken);
        return ResumesAs ?? Copy;
    }

    /// <summary>Run inside a relay, in the flow of the command that sent it: a test starts a process there, as the real delivery does.</summary>
    public Func<Task>? DuringRelay { get; set; }

    public async Task<string> RelayAsync(RelayRequest request, CancellationToken cancellationToken)
    {
        Record($"relay {request.Name}");
        lock (_calls)
        {
            _relays.Add(request);
        }
        if (DuringRelay is { } during)
        {
            await during();
        }
        return RelayFailure is { } failure ? throw failure : RelayRoute;
    }

    private void Record(string call)
    {
        lock (_calls)
        {
            _calls.Add(call);
        }
    }
}

/// <summary>The choice of way, the re-keying and the log, on a node state and tracker of the test's own.</summary>
public sealed class SayTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly CollectingSink _sink = new CollectingSink();
    private readonly SessionTracker _tracker;
    private readonly FakeSessionDelivery _delivery;
    private readonly SynchronizedLog _log = new SynchronizedLog();
    private readonly SessionMessenger _messenger;

    public SayTests()
    {
        _state.Subscribe(since: null, stream: null, _sink).ShouldNotBeNull();
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        _delivery = new FakeSessionDelivery(_agents);
        _messenger = new SessionMessenger(_state, _tracker, _delivery, _log);
    }

    public void Dispose() => _profile.Dispose();

    /// <summary>The temp profile's folder as a JSON string's content: a folder that exists, for a resume to run in.</summary>
    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    // An ended session is listed only within the tracker's retention of its start, on the system clock these tests
    // run on: the fixture's fixed start aged out a day after it was written.
    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private static CommandRequest Say(string id, params string[] text) => new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = text, Who = "tests" };

    private IReadOnlyList<NodeEvent> Deltas => [.. _sink.Events.Where(e => e is not SnapshotEvent)];

    [Fact]
    public async Task AnIdleBackgroundSessionIsStoppedAndResumedWithTheTextAsAUserTurn()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "the marker"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Resumed);
        result.SessionId.ShouldBe(FakeSessionDelivery.Copy);
        _delivery.Calls.ShouldBe([$"stop {AgentRows.SessionB}", $"resume {AgentRows.SessionB}"]);
        _delivery.Resumes.ShouldHaveSingleItem().ShouldBe(new ResumeRequest(AgentRows.SessionB, "pil5-say-bg", _profile.Folder, "the marker"));
        Deltas.OfType<CommandResultEvent>().ShouldHaveSingleItem().Result.ShouldBe(result);
    }

    [Fact]
    public async Task AnIdleWatchtowerWithALiveProcessIsRelayedToWithNoStopAndNoResume()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", pid: 4343, status: "idle", cwd: Cwd));
        await _tracker.PollAsync(Ct);
        _state.Sessions().Single().Role.ShouldBe(SessionRole.Watchtower);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "a chat message"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Relayed);
        _delivery.Calls.ShouldBe(["relay de1-watchtower"]);
        _delivery.Relays.Single().DirectOnly.ShouldBeTrue();
    }

    [Fact]
    public async Task AnIdleWatchtowerWithNoLiveEndpointIsResumedWhenTheDirectRelayFails()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", cwd: Cwd, startedAt: Recent));
        _delivery.RelayFailure = new SessionDeliveryException("no live process has its session record");
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "a chat message"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Resumed);
        _delivery.Calls.ShouldBe(["relay de1-watchtower", $"stop {AgentRows.SessionB}", $"resume {AgentRows.SessionB}"]);
    }

    // PIL625: the owner's say from a UI must be a user turn; the intercom tags every message as a peer's, so it resumes (no gui fast path).
    [Theory]
    [InlineData("gui")]
    [InlineData("sebastiangodelet@seb-surface/gui")]
    public async Task AnOwnersSayToAnIdleLiveWatchtowerIsResumedAsAUserTurnWithNoRelay(string who)
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "hello there") with { Who = who }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Resumed);
        _delivery.Relays.ShouldBeEmpty();
        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldBe("hello there");
        _log.ToString().ShouldContain($"say: who={who} from=owner target=");
    }

    [Theory]
    [InlineData("node", "node")]
    [InlineData("sebastiangodelet@seb-surface/du1-watchtower", "session")]
    public async Task ANodeOrPeerWatchtowerSayToAnIdleLiveWatchtowerIsStillRelayed(string who, string kind)
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", pid: 4343, status: "idle", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "hello there") with { Who = who }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Relayed);
        _delivery.Resumes.ShouldBeEmpty();
        _log.ToString().ShouldContain($"who={who} from={kind} target=");
    }

    [Fact]
    public async Task TheNodesOwnSayIsMarkedAsTheNodesWhereAPersonsIsSentAsItIs()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);

        (await _messenger.SayAsync(Say("b2c3d4e5", "a card opened") with { Who = "node" }, Ct)).Ok.ShouldBeTrue();
        _delivery.Resumes.Single().Text.ShouldBe("[node] a card opened");
    }

    /// <summary>What another session says, and a program that nobody was seen to start, whatever it calls itself, is said under its name, whichever way it goes. The person's words go as they are.</summary>
    [Theory]
    [InlineData("de1-tia1-parser", true, false, "[session de1-tia1-parser] merge it", "de1-tia1-parser")]
    [InlineData("gui", true, false, "[session gui] merge it", "gui")]
    [InlineData("controller", true, false, "[session controller] merge it", "another-session")]
    [InlineData("cli", true, true, "[program cli] merge it", "cli")]
    [InlineData("gui", false, false, "merge it", "controller")]
    public async Task WordsThatAreNotThePersonsSayWhoseTheyAre(string who, bool agent, bool unseen, string text, string from)
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd),
            AgentRows.Background(AgentRows.SessionA, "pil5-busy", "working", pid: 4344, status: "busy", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent), AgentRows.Background(AgentRows.SessionA, "pil5-busy", "working", pid: 4344, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);
        CommandRequest From(string id) => Say(id, "merge it") with { Who = who, Agent = agent, Unseen = unseen };

        (await _messenger.SayAsync(From("a1b2c3d4"), Ct)).Way.ShouldBe(SayWays.Relayed);
        (await _messenger.SayAsync(From("b2c3d4e5"), Ct)).Way.ShouldBe(SayWays.Resumed);

        var relay = _delivery.Relays.ShouldHaveSingleItem();
        (relay.Text, relay.From).ShouldBe((text, from));
        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldBe(text);
        _log.ToString().ShouldContain($"who={who} from={(agent ? "session" : "owner")} ");
    }

    [Fact]
    public async Task ASessionsSayToAnIdleWatchtowerIsRelayedUnderItsNameAlsoWhenItCallsItselfAClient()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", pid: 4343, status: "idle", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "merge it") with { Who = "gui", Agent = true }, Ct);

        result.Way.ShouldBe(SayWays.Relayed, "only the person's say is a user turn");
        var relay = _delivery.Relays.ShouldHaveSingleItem();
        (relay.Text, relay.From).ShouldBe(("[session gui] merge it", "gui"));
    }

    [Theory]
    [InlineData("de1-tia1-parser", true, "/compact [session de1-tia1-parser] Keep the leg")]
    [InlineData("gui", false, "/compact Keep the leg")]
    public async Task WhatACompactionIsToKeepSaysWhoAskedForIt(string who, bool agent, string text)
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);

        (await _messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = "session/b2c3d4e5", Args = ["Keep", "the leg"], Who = who, Agent = agent }, Ct)).Error.ShouldBeNull();

        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldBe(text);
    }

    [Fact]
    public async Task ACompactionResumesAnIdleBackgroundSessionWithSlashCompactAndItsFocus()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = "session/b2c3d4e5", Args = ["Keep", "the leg"], Who = "node" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Resumed);
        _delivery.Resumes.ShouldHaveSingleItem().Text.ShouldBe("/compact Keep the leg");
        _log.ToString().ShouldContain("compact: who=node from=node target=session/b2c3d4e5 way=resumed");
    }

    [Theory]
    [InlineData("working", "busy")]
    [InlineData("done", null)]
    public async Task ACompactionOfASessionNotIdleIsRefusedNeverSaidAsWords(string state, string? status)
    {
        // Mid-turn, it would be relayed as words; ended, it would be woken for nothing.
        _agents.Json = AgentRows.List(status is null
            ? AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", state, cwd: Cwd, startedAt: Recent)
            : AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", state, pid: 4343, status: status, cwd: Cwd));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = "session/b2c3d4e5", Args = [], Who = "node" }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("not idle: a compaction is only ever its next turn");
        _delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACompactionOfAnInteractiveSessionIsRefused()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int", status: "idle"));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = "session/a1b2c3d4", Args = [], Who = "node" }, Ct);

        result.Error.ShouldBe("pil5-say-int is interactive: someone is at it, so /compact is typed there, not sent from here");
        _delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEndedBackgroundSessionIsResumedWithoutAStop()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        _state.Sessions().ShouldHaveSingleItem().State.ShouldBe(SessionState.Ended);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "wake", "up"), Ct);

        result.Way.ShouldBe(SayWays.Resumed);
        _delivery.Calls.ShouldBe([$"resume {AgentRows.SessionB}"]);
        _delivery.Resumes.Single().Text.ShouldBe("wake up");
    }

    [Fact]
    public async Task AWorkingBackgroundSessionIsRelayedAndNeitherStoppedNorResumed()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "mid-turn"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Relayed);
        result.SessionId.ShouldBeNull();
        _delivery.Calls.ShouldBe(["relay pil5-say-bg"]);
        _delivery.Relays.Single().ShouldBe(new RelayRequest("pil5-say-bg", SessionKind.Background, "mid-turn", "tests", SessionId: AgentRows.SessionB));
    }

    private async Task<(SessionLedger Ledger, SessionMessenger Messenger)> LedgerMessengerAsync()
    {
        var ledger = new SessionLedger(null, TimeProvider.System);
        var messenger = new SessionMessenger(_state, _tracker, _delivery, _log, ledger: ledger);
        await EndedSessionAsync();
        ledger.Adopt(_state.Sessions().Single());
        return (ledger, messenger);
    }

    [Fact]
    public async Task AResumeRefusedForMissingSavedStateIsRecordedOnTheLedger()
    {
        var (ledger, messenger) = await LedgerMessengerAsync();
        _delivery.ResumeFailure = new SessionDeliveryException("claude --bg --resume failed (1): Can't restart this session \u2014 its saved state is missing");

        var result = await messenger.SayAsync(Say("b2c3d4e5", "carry on"), Ct);

        result.Ok.ShouldBeFalse();
        ledger.IsResumeRefused([AgentRows.SessionB]).ShouldBeTrue();
        ledger.Find([AgentRows.SessionB]).ShouldNotBeNull().ResumeRefusal.ShouldNotBeNull().ShouldContain("its saved state is missing");
    }

    [Fact]
    public async Task AnotherRefusedResumeRecordsNoRefusal()
    {
        var (ledger, messenger) = await LedgerMessengerAsync();
        _delivery.ResumeFailure = new SessionDeliveryException("claude --bg --resume failed (1): the job folder is gone");

        var result = await messenger.SayAsync(Say("b2c3d4e5", "carry on"), Ct);

        result.Ok.ShouldBeFalse();
        ledger.IsResumeRefused([AgentRows.SessionB]).ShouldBeFalse();
    }

    private async Task EndedSessionAsync()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
    }

    [Fact]
    public async Task ASlowResumeSaidAgainWithTheSameIdIsDeliveredOnce()
    {
        await EndedSessionAsync();
        var release = new TaskCompletionSource();
        _delivery.DuringResume = () => release.Task;

        var first = _messenger.SayAsync(Say("b2c3d4e5", "hello") with { RequestId = "r1" }, Ct);
        while (_delivery.Resumes.Count == 0)
        {
            await Task.Delay(10, Ct);
        }
        // The same send again while the resume is slow, and the row reads working by then: it would go by relay.
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        var second = _messenger.SayAsync(Say("b2c3d4e5", "hello") with { RequestId = "r1" }, Ct);
        release.SetResult();

        (await first).Way.ShouldBe(SayWays.Resumed);
        (await second).Ok.ShouldBeTrue();
        _delivery.Resumes.Count.ShouldBe(1);
        _delivery.Relays.ShouldBeEmpty();
        var log = _log.ToString();
        log.Split("delivered as").Length.ShouldBe(2);
        log.ShouldContain("skipped: request id r1 was already sent");
    }

    [Fact]
    public async Task TwoSendsWithTheSameTextAndDifferentIdsAreBothDelivered()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        (await _messenger.SayAsync(Say("b2c3d4e5", "again") with { RequestId = "r1" }, Ct)).Ok.ShouldBeTrue();
        (await _messenger.SayAsync(Say("b2c3d4e5", "again") with { RequestId = "r2" }, Ct)).Ok.ShouldBeTrue();

        _delivery.Relays.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ASayCancelledMidDeliveryStillLogsItsLine()
    {
        await EndedSessionAsync();
        _delivery.DuringResume = () => throw new OperationCanceledException();

        await Should.ThrowAsync<OperationCanceledException>(() => _messenger.SayAsync(Say("b2c3d4e5", "lost") with { RequestId = "r1" }, Ct));

        _log.ToString().ShouldContain("say: who=tests from=session target=session/b2c3d4e5 way=none cancelled");
    }

    [Fact]
    public async Task ASessionIsFoundByItsNameAsWellAsItsRowId()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("pil5-say-bg", "by name"), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        _delivery.Calls.ShouldBe(["relay pil5-say-bg"]);
    }

    [Fact]
    public async Task ASaidFromASessionHereTellsTheRecipientToAnswerWithASayToItsRow()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-asker", status: "busy"),
            AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("b2c3d4e5", "your view?") with { Who = "pil5-asker" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        var relay = _delivery.Relays.Single();
        relay.ReplyTo.ShouldBe("a1b2c3d4");
        ClaudeCliDelivery.RelayText(relay.Text, relay.ReplyTo).ShouldEndWith("To answer, run: pilot say a1b2c3d4 \"<your answer>\". Not SendMessage: it cannot reach the sender.)");
    }

    [Fact]
    public async Task ASaidFromAPersonHasNoRowToAnswer()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 4343, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);

        await _messenger.SayAsync(Say("b2c3d4e5", "hello") with { Who = "gui" }, Ct);

        _delivery.Relays.Single().ReplyTo.ShouldBeNull();
    }

    [Theory]
    [InlineData("idle")]
    [InlineData("busy")]
    [InlineData("waiting")]
    public async Task AnInteractiveSessionIsRelayedAndNeverStopped(string status)
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int", status: status));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("a1b2c3d4", "hello"), Ct);

        result.Way.ShouldBe(SayWays.Relayed);
        _delivery.Calls.ShouldBe(["relay pil5-say-int"]);
        _delivery.Relays.Single().Kind.ShouldBe(SessionKind.Interactive);
    }

    [Fact]
    public async Task AnInteractiveSessionThatHasEndedIsRefusedNotResumed()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"));
        await _tracker.PollAsync(Ct);
        _agents.Json = AgentRows.List();

        var result = await _messenger.SayAsync(Say("a1b2c3d4", "hello"), Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("interactive session that has ended");
        _delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARowIsReKeyedToTheResumedSessionWithOneDelta()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        // What Claude Code lists once the copy runs: the old session, ended, and the copy under the same name.
        _delivery.ListingAfterResume = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent),
            AgentRows.Background(FakeSessionDelivery.Copy, "pil5-say-bg", "working", pid: 5454, status: "busy", cwd: Cwd));
        // The node's own loop polls while the resume runs: it neither ends the row nor adds the copy.
        _delivery.DuringResume = () => _tracker.PollAsync(Ct);
        await _tracker.PollAsync(Ct);
        var before = Deltas.Count;

        await _messenger.SayAsync(Say("b2c3d4e5", "the marker"), Ct);

        var during = Deltas.Skip(before).Where(d => d is not CommandResultEvent).ToList();
        var moved = during.ShouldHaveSingleItem().ShouldBeOfType<SessionChangedEvent>().Session;
        moved.Id.ShouldBe("b2c3d4e5");
        moved.Name.ShouldBe("pil5-say-bg");
        moved.SessionId.ShouldBe(FakeSessionDelivery.Copy);
        moved.State.ShouldBe(SessionState.Working);

        // Polled again with the copy listed: still one row, the same one, on the copy; the old session is no row.
        var after = Deltas.Count;
        await _tracker.PollAsync(Ct);
        Deltas.Skip(after).ShouldNotContain(d => d is SessionAddedEvent || d is SessionRemovedEvent);
        var row = _state.Sessions().ShouldHaveSingleItem();
        row.Id.ShouldBe("b2c3d4e5");
        row.SessionId.ShouldBe(FakeSessionDelivery.Copy);
        row.State.ShouldBe(SessionState.Working);
    }

    [Fact]
    public async Task AResumedRowStaysOneRowAcrossARestartOfTheNode()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        _delivery.ListingAfterResume = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent),
            AgentRows.Background(FakeSessionDelivery.Copy, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        await _messenger.SayAsync(Say("b2c3d4e5", "a round"), Ct);
        _state.Sessions().ShouldHaveSingleItem().EarlierSessionIds.ShouldBe([AgentRows.SessionB]);

        // A restarted node: a tracker of its own, seeded from the store, polls a listing with both copies in it.
        var restarted = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        await restarted.PollAsync(Ct);

        var row = _state.Sessions().ShouldHaveSingleItem();
        (row.Id, row.SessionId).ShouldBe(("b2c3d4e5", FakeSessionDelivery.Copy));
        row.EarlierSessionIds.ShouldBe([AgentRows.SessionB]);
    }

    [Fact]
    public async Task AResumedRowIsResumedAgainFromItsNewSessionId()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        _delivery.ListingAfterResume = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent),
            AgentRows.Background(FakeSessionDelivery.Copy, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        await _messenger.SayAsync(Say("b2c3d4e5", "first"), Ct);

        await _messenger.SayAsync(Say("b2c3d4e5", "second"), Ct);

        _delivery.Resumes.Select(r => r.SessionId).ShouldBe([AgentRows.SessionB, FakeSessionDelivery.Copy]);
    }

    [Fact]
    public async Task ASessionResumedInPlaceStaysListedUnderItsOwnIdAndIsNotEnded()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", pid: 4343, status: "idle", cwd: Cwd));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "done", cwd: Cwd, startedAt: Recent));
        // Claude Code wakes it under its own id: the same session, a new process.
        _delivery.ListingAfterResume = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 5454, status: "busy", cwd: Cwd));
        _delivery.ResumesAs = AgentRows.SessionB;
        await _tracker.PollAsync(Ct);

        await _messenger.SayAsync(Say("b2c3d4e5", "the marker"), Ct);
        await _tracker.PollAsync(Ct);

        var row = _state.Sessions().ShouldHaveSingleItem();
        (row.Id, row.SessionId, row.State).ShouldBe(("b2c3d4e5", AgentRows.SessionB, SessionState.Working));
        row.EarlierSessionIds.ShouldBeNull();

        // A restarted node polls the same listing and keeps it too.
        var restarted = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        await restarted.PollAsync(Ct);
        _state.Sessions().ShouldHaveSingleItem().State.ShouldBe(SessionState.Working);
    }

    [Fact]
    public async Task ARowStoredWithItsOwnIdAmongItsEarlierOnesIsStillListedAfterARestart()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-say-bg", "working", pid: 5454, status: "idle", cwd: Cwd));
        await _tracker.PollAsync(Ct);
        _state.PutSession(_state.Sessions().Single() with { EarlierSessionIds = [AgentRows.SessionB] });

        var restarted = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        await restarted.PollAsync(Ct);

        _state.Sessions().ShouldHaveSingleItem().State.ShouldBe(SessionState.Idle);
    }

    [Fact]
    public async Task ANameTwoLiveSessionsShareIsRefusedForTheRelay()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Interactive(AgentRows.SessionA, 4242, "twin"),
            AgentRows.Interactive(AgentRows.SessionC, 4444, "twin", status: "busy"));
        await _tracker.PollAsync(Ct);

        var result = await _messenger.SayAsync(Say("a1b2c3d4", "which one"), Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("2 live sessions are named twin");
        _delivery.Calls.ShouldBeEmpty();
    }

    private async Task TwoWorkingBackgroundNamesakesAsync()
    {
        // The same start time, so neither replaced the other: two live sessions that merely share a name.
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "twin", "working", pid: 4343, status: "busy", cwd: Cwd),
            AgentRows.Background(AgentRows.SessionC, "twin", "working", pid: 4444, status: "busy", cwd: Cwd));
        await _tracker.PollAsync(Ct);
    }

    [Fact]
    public async Task TheNodesOwnSayToOneOfTwoLiveNamesakesGoesBySessionIdAndIsNotRefused()
    {
        await TwoWorkingBackgroundNamesakesAsync();

        var result = await _messenger.SayAsync(Say("c3d4e5f6", "the job ended") with { Who = Flights.LegWatch.Who }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe(SayWays.Relayed);
        var relay = _delivery.Relays.ShouldHaveSingleItem();
        relay.DirectOnly.ShouldBeTrue();
        relay.SessionId.ShouldBe(AgentRows.SessionC);
    }

    [Fact]
    public async Task APersonsSayToTwoLiveBackgroundNamesakesIsStillRefused()
    {
        await TwoWorkingBackgroundNamesakesAsync();

        var result = await _messenger.SayAsync(Say("c3d4e5f6", "which one"), Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("2 live sessions are named twin");
        _delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheNodesOwnSayWhoseDirectRelayFailsIsRefusedAndNeverRelayedByName()
    {
        await TwoWorkingBackgroundNamesakesAsync();
        _delivery.RelayFailure = new SessionDeliveryException($"twin ({AgentRows.SessionC}) is reached by its session id only, and that failed: no live process has its session record");

        var result = await _messenger.SayAsync(Say("c3d4e5f6", "the job ended") with { Who = Flights.LegWatch.Who }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain(AgentRows.SessionC);
        _delivery.Relays.ShouldHaveSingleItem().DirectOnly.ShouldBeTrue();
        _delivery.Calls.ShouldBe(["relay twin"]);
    }

    [Fact]
    public async Task AFailedRelayIsTheSaysError()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"));
        _delivery.RelayFailure = new SessionDeliveryException("the intercom did not deliver it: failed: no such session");

        var result = await _messenger.SayAsync(Say("a1b2c3d4", "hello"), Ct);

        result.Ok.ShouldBeFalse();
        result.Way.ShouldBeNull();
        result.Error.ShouldBe("the intercom did not deliver it: failed: no such session");
    }

    [Fact]
    public async Task ARelayedSaysLogLineNamesTheRouteItTookAndWhyNotTheDirectOne()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"));
        _delivery.RelayRoute = "cli-relay (direct: its session record has no messagingSocketPath)";

        await _messenger.SayAsync(Say("a1b2c3d4", "hello"), Ct);

        _log.ToString().ShouldStartWith("say: who=tests from=session target=session/a1b2c3d4 way=relayed route=cli-relay (direct: its session record has no messagingSocketPath) delivered (");
        _log.ToString().ShouldContain(" ms)");
    }

    [Fact]
    public async Task ASaysLogLineSplitsItsTimeIntoGateLookChooseAndDeliver()
    {
        // A 51 s say whose relay took 185 ms said only its total (DE1, 2026-11-07): the line says where the time went.
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"));

        await _messenger.SayAsync(Say("a1b2c3d4", "hello"), Ct);

        _log.ToString().ShouldMatch(@"delivered \(\d+ ms: gate \d+ ms, look \d+ ms, choose \d+ ms, deliver \d+ ms\)");
    }

    [Fact]
    public async Task ARefusedSaysLogLineNamesOnlyThePartsItReached()
    {
        await _messenger.SayAsync(Say("nobody", "hello"), Ct);

        _log.ToString().ShouldMatch(@"refused: .* \(\d+ ms: gate \d+ ms, look \d+ ms\)");
    }

    [Fact]
    public async Task EverySayIsLoggedWithWhoTheTargetTheWayAndTheOutcome()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"));

        await _messenger.SayAsync(Say("a1b2c3d4", "hello"), Ct);
        await _messenger.SayAsync(Say("nobody", "hello"), Ct);

        var lines = _log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Length.ShouldBe(2);
        lines[0].ShouldStartWith("say: who=tests from=session target=session/a1b2c3d4 way=relayed route=direct delivered (");
        lines[1].ShouldStartWith("say: who=tests from=session target=session/nobody way=none refused: There is no session nobody: ");
    }

    [Fact]
    public void AResumePassesTheFullSessionIdAndNoFlag()
    {
        // Any flag makes Claude Code start a copy with those flags alone, which loses a worker's --strict-mcp-config.
        ClaudeCliDelivery.ResumeArguments(new ResumeRequest("4dca1bea-1111-2222-3333-444455556666", "de1-tia1737-luminosity", "C:\\work", "text", RemoteControl: true))
            .ShouldBe(["--bg", "--resume", "4dca1bea-1111-2222-3333-444455556666"]);
    }

    [Theory]
    [InlineData("delivered", true)]
    [InlineData("pil5-say-int: delivered", true)]
    [InlineData("failed: no session named pil5-say-int", false)]
    [InlineData("", false)]
    public void TheRelaysAnswerSaysWhetherItDelivered(string answer, bool delivered) => ClaudeCliDelivery.IsDelivered(answer).ShouldBe(delivered);
}

/// <summary>A refused say over the real socket: a 400 envelope, and the same result on the stream.</summary>
public sealed class SayRouteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string, string[], string> Refusals => new TheoryData<string, string[], string>
    {
        { "session/ffffffff", ["hello"], "There is no session ffffffff" },
        { "session/a1b2c3d4", ["  "], "say session needs the text to say" },
        { "session/a1b2c3d4", [], "say session needs the text to say" },
        { "node", ["hello"], "say takes a session target, session/<id>, not node" },
        { "session/c3d4e5f6", ["hello"], "2 live sessions are named twin" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task ARefusalIsA400EnvelopeAndACommandResult(string target, string[] args, string why)
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        node.Agents.Json = AgentRows.List(
            AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"),
            AgentRows.Interactive(AgentRows.SessionB, 4343, "twin"),
            AgentRows.Interactive(AgentRows.SessionC, 4444, "twin", status: "busy"));
        await using var events = await node.Client.OpenEventsAsync(since: null, stream: null, Ct);
        (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();

        var refused = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Say, Target = target, Args = args, Who = "tests" }, Ct);

        refused.Success.ShouldBeFalse();
        refused.StatusCode.ShouldBe(400);
        refused.Error.ShouldContain(why);
        var result = refused.Response.ShouldNotBeNull();
        result.Ok.ShouldBeFalse();
        result.Way.ShouldBeNull();
        NodeEvent? next;
        do
        {
            next = await events.ReadAsync(Ct);
        }
        while (next is not CommandResultEvent);
        ((CommandResultEvent)next).Result.ShouldBe(result);
        node.Delivery.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ADeliveredSayIsA200EnvelopeSayingTheWay()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        node.Agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int", status: "busy"));

        var said = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Say, Target = "session/a1b2c3d4", Args = ["hello"], Who = "tests" }, Ct);

        said.Success.ShouldBeTrue(said.Error);
        said.Response.ShouldNotBeNull().Way.ShouldBe(SayWays.Relayed);
        node.Delivery.Calls.ShouldBe(["relay pil5-say-int"]);
    }
}

public sealed class RelayTextTests
{
    [Theory]
    [InlineData("gui", "controller")]
    [InlineData("CLI", "controller")]
    [InlineData("", "controller")]
    [InlineData(null, "controller")]
    [InlineData("du1-watchtower", "du1-watchtower")]
    [InlineData("PIL5 gui-say", "PIL5-gui-say")]
    [InlineData("  @!  ", "controller")]
    [InlineData("sebastiangodelet@seb-surface/gui", "controller")]
    [InlineData("sebastiangodelet@seb-surface/du1-watchtower", "sebastiangodelet-seb-surface-du1-watchtower")]
    public void AMessageComesFromWhoSentItAndAClientIsTheController(string? who, string from) =>
        ClaudeCliDelivery.RelayFrom(who).ShouldBe(from);

    /// <summary>Nobody else goes by the controller's name, whatever a client or a session calls itself.</summary>
    [Theory]
    [InlineData("de1-tia1-parser", "de1-tia1-parser")]
    [InlineData("gui", "gui")]
    [InlineData("Controller", "another-session")]
    [InlineData("", "another-session")]
    [InlineData(null, "another-session")]
    public void AMessageOfNobodySeenToBeThePersonIsNotTheControllers(string? who, string from) =>
        ClaudeCliDelivery.RelayFrom(who, persons: false).ShouldBe(from);

    [Fact]
    public void TheRelayRunsUnderTheSendersName() =>
        ClaudeCliDelivery.RelayArguments("controller").ShouldContain("controller");

    [Fact]
    public void ARelayedMessageKeepsItsTextAndSaysTheSenderCannotBeAnswered()
    {
        var text = ClaudeCliDelivery.RelayText("  line one\nline two  ");

        text.ShouldStartWith("line one\nline two\n\n");
        text.ShouldContain("not with SendMessage");
    }
}
