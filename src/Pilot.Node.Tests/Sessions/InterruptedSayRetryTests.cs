using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// The next node retries the say a node stop cut (PIL1543): a ledger mark with no process behind it is resumed once with the recorded
/// say, through the normal say path; a say no longer to be acted on, or one its sender retries, is dropped with its mark cleared.
/// </summary>
public sealed class InterruptedSayRetryTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Worker = "b2c3d4e5";

    private readonly TempProfile _profile = new TempProfile();
    private readonly string _root = Directory.CreateTempSubdirectory("interrupted-say-").FullName;
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly StringWriter _log = new();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private SessionLedger? _ledgerOrNull;
    private SessionLedger _ledger
    {
        get => _ledgerOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _ledger is not set yet");
        set => _ledgerOrNull = value;
    }
    private FakeSessionDelivery? _deliveryOrNull;
    private FakeSessionDelivery _delivery
    {
        get => _deliveryOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _delivery is not set yet");
        set => _deliveryOrNull = value;
    }
    private SessionMessenger? _messengerOrNull;
    private SessionMessenger _messenger
    {
        get => _messengerOrNull ?? throw new InvalidOperationException("InitializeAsync has not run: _messenger is not set yet");
        set => _messengerOrNull = value;
    }

    public void Dispose()
    {
        _profile.Dispose();
        TestDirs.DeleteTree(_root);
    }

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    private string LedgerFile => SessionLedger.FileIn(Path.Combine(_root, "data"));

    /// <summary>The previous node's ledger: the worker was marked as being stopped and resumed for <paramref name="text"/> from <paramref name="who"/>.</summary>
    private void Mark(string who, string text, bool senderRetries = false, bool compact = false, bool persons = false, bool unseen = false)
    {
        var previous = new SessionLedger(LedgerFile);
        previous.Started(Worker, "pil5-worker", SessionRoles.Resolve("pil5-worker", background: true), SessionStartReasons.Other, "claude-sonnet-5-5");
        previous.ResumeBegun([Worker], who, text, senderRetries, compact, persons, unseen);
    }

    /// <summary>The next node, its first poll done: the worker is listed with a process (<paramref name="live"/>) or stopped with none.</summary>
    private async Task StartAsync(bool live, Action<JsonObject>? editAfterPolls = null)
    {
        _ledger = new SessionLedger(LedgerFile);
        var tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance)
        {
            Launched = _ledger,
            JobRecord = _ => new ClaudeJobRecord("stopped", null),
        };
        _delivery = new FakeSessionDelivery(_agents);
        _messenger = new SessionMessenger(_state, tracker, _delivery, _log, ledger: _ledger);
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m1", input: 1));
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "working", pid: 4343, status: "busy", cwd: Cwd));
        await tracker.PollAsync(Ct);
        if (!live)
        {
            _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "stopped", cwd: Cwd));
            await tracker.PollAsync(Ct);
            await tracker.PollAsync(Ct);
            await tracker.PollAsync(Ct);
            _state.Sessions().Single(s => s.Id == Worker).State.ShouldBe(SessionState.Ended);
        }
        if (editAfterPolls is not null)
        {
            // The polls rewrite an ended entry's end fields, so a stop since the mark is written after them and the ledger read again.
            EditEntry(editAfterPolls);
            _ledger = new SessionLedger(LedgerFile);
            _messenger = new SessionMessenger(_state, tracker, _delivery, _log, ledger: _ledger);
        }
    }

    /// <summary>Edits the ledger file's one entry, as a stop since the mark would have left it.</summary>
    private void EditEntry(Action<JsonObject> edit)
    {
        var array = JsonNode.Parse(File.ReadAllText(LedgerFile)).ShouldNotBeNull().AsArray();
        edit(array[0].ShouldNotBeNull().AsObject());
        File.WriteAllText(LedgerFile, array.ToJsonString());
    }

    private async Task AssertDroppedAsync(string reason)
    {
        await _messenger.RetryInterruptedAsync(Ct);

        _delivery.Calls.ShouldBeEmpty();
        _ledger.Find([Worker]).ShouldNotBeNull().ResumeMark.ShouldBeNull();
        var line = _log.ToString().Split('\n').Single(l => l.Contains("not retried", StringComparison.Ordinal));
        line.ShouldContain(reason);
    }

    [Fact]
    public async Task ANodeSayCutByTheStopIsResumedOnceWithTheNodesVoiceOnce()
    {
        Mark(LegWatch.Who, "the marker");
        await StartAsync(live: false);

        await _messenger.RetryInterruptedAsync(Ct);
        await _messenger.RetryInterruptedAsync(Ct);

        _delivery.Calls.ShouldBe([$"resume {AgentRows.SessionB}"]);
        var text = _delivery.Resumes.Single().Text;
        text.ShouldBe(NodeVoice.Prefix + "the marker");
        text.Split(NodeVoice.Prefix).Length.ShouldBe(2);
        _log.ToString().ShouldContain("retrying a say the node's stop cut");
        _ledger.Find([Worker]).ShouldNotBeNull().ResumeMark.ShouldBeNull();
    }

    [Fact]
    public async Task ARetryTheDeliveryRefusesIsLoggedAsLeavingTheSessionStoppedAndTheMarkIsCleared()
    {
        Mark("gui", "please go on");
        await StartAsync(live: false);
        _delivery.ResumeFailure = new SessionDeliveryException("claude --bg --resume failed");

        await _messenger.RetryInterruptedAsync(Ct);

        _delivery.Calls.ShouldBe([$"resume {AgentRows.SessionB}"]);
        var line = _log.ToString().Split('\n').Single(l => l.Contains("stays stopped", StringComparison.Ordinal));
        line.ShouldContain("the say the node's stop cut");
        _ledger.Find([Worker]).ShouldNotBeNull().ResumeMark.ShouldBeNull();
    }

    [Fact]
    public async Task APersonsSayCutByTheStopIsResumedWithTheirWordsAsTheyWere()
    {
        Mark("gui", "please go on", persons: true);
        await StartAsync(live: false);

        await _messenger.RetryInterruptedAsync(Ct);

        _delivery.Resumes.Single().Text.ShouldBe("please go on");
        _ledger.Find([Worker]).ShouldNotBeNull().ResumeMark.ShouldBeNull();
    }

    /// <summary>What was not the person's before the stop is not theirs after it, and one that an older release left, which did not say, is taken for a session's.</summary>
    [Theory]
    [InlineData("du1-pil5-parser", false, "[session du1-pil5-parser] please go on")]
    [InlineData("gui", false, "[session gui] please go on")]
    [InlineData("cli", true, "[program cli] please go on")]
    public async Task ASayOfAnybodyElseCutByTheStopIsResumedUnderTheirName(string who, bool unseen, string text)
    {
        Mark(who, "please go on", unseen: unseen);
        await StartAsync(live: false);

        await _messenger.RetryInterruptedAsync(Ct);

        _delivery.Resumes.Single().Text.ShouldBe(text);
    }

    /// <summary>The mark that a say leaves while it stops and resumes a session says whose it is, for the node that finds it.</summary>
    [Theory]
    [InlineData("gui", false, false, true, false)]
    [InlineData("du1-pil5-parser", true, false, false, false)]
    [InlineData("cli", true, true, false, true)]
    public async Task ASayInFlightSaysOnTheLedgerWhoseItIs(string who, bool agent, bool unseen, bool persons, bool noted)
    {
        new SessionLedger(LedgerFile).Started(Worker, "pil5-worker", SessionRoles.Resolve("pil5-worker", background: true), SessionStartReasons.Other, "claude-sonnet-5-5");
        await StartAsync(live: true);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "done", pid: 4343, status: "idle", cwd: Cwd));
        SessionResumeMark? mark = null;
        _delivery.DuringStop = () =>
        {
            mark = _ledger.Find([Worker])?.ResumeMark;
            return Task.CompletedTask;
        };

        await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(Worker), Args = ["please go on"], Who = who, Agent = agent, Unseen = unseen }, Ct);

        var left = mark.ShouldNotBeNull();
        (left.Who, left.Text, left.Persons, left.Unseen).ShouldBe((who, "please go on", persons, noted));
    }

    [Fact]
    public async Task ACompactionCutByTheStopIsNotRetriedAsAPlainSay()
    {
        Mark("gui", "the focus", compact: true);
        await StartAsync(live: false);

        await AssertDroppedAsync("it was a compaction");
    }

    [Fact]
    public async Task AMarkedSessionListedWithAProcessIsNotResumed()
    {
        Mark(LegWatch.Who, "the marker");
        await StartAsync(live: true);

        await AssertDroppedAsync("it has a process");
    }

    [Fact]
    public async Task AWoundDownSessionIsNotResumed()
    {
        Mark(LegWatch.Who, "the marker");
        await StartAsync(live: false, e => e["endReason"] = SessionEndReasons.Landed);

        await AssertDroppedAsync("wound down");
    }

    [Fact]
    public async Task ASessionAPersonStoppedSinceTheMarkIsNotResumed()
    {
        Mark("gui", "the marker");
        await StartAsync(live: false, e =>
        {
            e["endedAt"] = DateTimeOffset.UtcNow.AddMinutes(1);
            e["endReason"] = $"{SessionEndReasons.Person}: not needed";
            e["endedBy"] = "someone";
        });

        await AssertDroppedAsync("was stopped since the say was held");
    }

    [Fact]
    public async Task AWorkerItsLegNoLongerNamesIsNotResumed()
    {
        Mark(LegWatch.Who, "the marker");
        await StartAsync(live: false);
        _state.PutSession(_state.Sessions().Single(s => s.Id == Worker) with { Role = SessionRole.Worker, Flight = "PIL5", Leg = "a-leg" });
        _state.PutLeg(new LegRow { Flight = "PIL5", Name = "a-leg", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, WorkerJob = "c3d4e5f6" });

        await AssertDroppedAsync("its leg names another worker");
    }

    [Fact]
    public async Task ASaySentByJobRunnerIsLeftToItsSenderToRetry()
    {
        Mark(LegWatch.Who, "the marker", senderRetries: true);
        await StartAsync(live: false);

        await AssertDroppedAsync("its sender retries it itself");
    }

    [Fact]
    public async Task AWiredJobRunnerSayIsMarkedAsRetriedByItsSender()
    {
        var first = new SessionLedger(LedgerFile);
        first.Started(Worker, "pil5-worker", SessionRoles.Resolve("pil5-worker", background: true), SessionStartReasons.Other, "claude-sonnet-5-5");
        await StartAsync(live: true);
        var cut = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        _delivery.DuringStop = async () =>
        {
            cut.SetResult();
            await release.Task;
        };
        // Idle with a process for the say's stop, as the first node saw it.
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-worker", "done", pid: 4343, status: "idle", cwd: Cwd));
        var say = _messenger.RetriedBySender(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(Worker), Args = ["job ended"], Who = LegWatch.Who });
        var saying = _messenger.SayAsync(say, Ct);
        try
        {
            await cut.Task.WaitAsync(Ct);

            _ledger.Find([Worker]).ShouldNotBeNull().ResumeMark.ShouldNotBeNull().SenderRetries.ShouldBeTrue();
        }
        finally
        {
            release.SetResult();
        }
        await saying;
    }

    [Fact]
    public async Task AnOutageRedoCutByTheStopIsResumedWithItsText()
    {
        // JobRunner's outage redo is not marked as retried by its sender: its window is in memory only, so no later node sends it again.
        const string redo = "Redo: sessions were not taking turns from 10:00 to 10:05, so the earlier tell of this probably never reached you.";
        Mark(LegWatch.Who, redo, senderRetries: false);
        await StartAsync(live: false);

        await _messenger.RetryInterruptedAsync(Ct);

        _delivery.Calls.ShouldBe([$"resume {AgentRows.SessionB}"]);
        _delivery.Resumes.Single().Text.ShouldBe(NodeVoice.Prefix + redo);
        _ledger.Find([Worker]).ShouldNotBeNull().ResumeMark.ShouldBeNull();
    }
}
