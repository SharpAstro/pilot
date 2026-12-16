using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What the chat meter and the switch read (PIL1859): the stream watchtower's row counts its spend as the tracker counts any session's (each
/// message once, subagents included, over its current and earlier session ids, across a resume and a node restart), a burst of streamed
/// words reads no transcript, and the chat page carries the row, the setting's pair, the choices, the compact share and why a switch waits.
/// In memory on the fake stream launcher; the transcripts are lines written to a temp folder laid out as a Claude profile.
/// </summary>
public sealed class WatchtowerMeterTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private const string Result = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wtmeter-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;
    private readonly FakeWorkers _workers = new();
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly SessionLedger _ledger;
    private readonly TempProfile _profile = new();
    private readonly FakeClaudeAgents _agents = new();
    private readonly FakeSessionDelivery _delivery;
    private readonly SessionTracker _tracker;
    private readonly SessionMessenger _messenger;
    private readonly Watchtower _tower;

    public WatchtowerMeterTests()
    {
        _options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = new NodeState(new InMemoryJournal(), _time);
        _ledger = new SessionLedger(SessionLedger.FileIn(_data), _time);
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance)
        {
            Launched = _ledger,
            IsStreamSession = id => _tower?.OwnsSession(id) == true,
        };
        _delivery = new FakeSessionDelivery(_agents);
        _tower = NewTower(_launcher, Roles("sonnet-medium..opus-medium"));
        _messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), ledger: _ledger) { Streams = () => _tower };
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
    }

    private static RoleModels Roles(string range) =>
        new(NodeSettings.With(new NodeSettings(), RoleModels.RangeKey(RoleModels.Watchtower), [range]).Settings
            ?? throw new InvalidOperationException("the range was not accepted: " + range));

    private Watchtower NewTower(WatchtowerStreamTests.FakeLauncher? launcher, RoleModels models) => new(_state, _workers, Run, _options, _time)
    {
        Pilot = "pilot",
        AllowedTools = ClaudePermissions.SessionRules("/bin/pilot.exe"),
        Streams = launcher,
        Ledger = _ledger,
        Error = new StringWriter(),
        Models = models,
        Profile = _profile.Profile,
    };

    public void Dispose()
    {
        _profile.Dispose();
        if (Directory.Exists(_data))
        {
            Directory.Delete(_data, recursive: true);
        }
    }

    private async Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken) =>
        command.Verb switch
        {
            Verbs.Say => await _messenger.SayAsync(command, cancellationToken),
            Verbs.Compact => await _messenger.CompactAsync(command, cancellationToken),
            Verbs.EndSession => await _messenger.EndAsync(command, cancellationToken),
            _ => _state.Complete(command, null),
        };

    private SessionRow Row() => _tower.Current().ShouldNotBeNull();

    private static string Init(string id) => $$"""{"type":"system","subtype":"init","session_id":"{{id}}","model":"sonnet"}""";

    private static string Words(string text) =>
        $$$$"""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"{{{{text}}}}"}}}""";

    private static async Task Until(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("timed out waiting for " + what);
            }
            await Task.Delay(5, Ct);
        }
    }

    private Task<CommandResult> Say(string text) =>
        _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(Row().Id), Args = [text], Who = "gui" }, Ct);

    /// <summary>A look that starts it, and the first reply that leaves it idle.</summary>
    private async Task UpAndIdleAsync()
    {
        await _tower.LookAsync(Ct);
        _launcher.Started.ShouldHaveSingleItem();
        _launcher.Process(0).Emit(Init(_launcher.SessionOf(0)));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle }, "the first reply to leave it idle");
    }

    private long Counted(string session) => new SessionTranscripts(_profile.Profile, session).Refresh().SpendWeighted;

    [Fact]
    public async Task TheRowsSpendCountsEachMessageOnceSubagentsIncludedOverItsCurrentAndEarlierSessionIds()
    {
        await _tower.LookAsync(Ct);
        var first = _launcher.SessionOf(0);
        // Its first session says a message twice (a streamed message's repeated line) and has a subagent that repeats one of them.
        _profile.Append(_profile.TranscriptPath(first),
            Lines.Assistant("m1", input: 10, cacheCreation: 1_000, cacheRead: 20_000, output: 300),
            Lines.Assistant("m1", input: 10, cacheCreation: 1_000, cacheRead: 20_000, output: 300),
            Lines.Assistant("m2", input: 5, cacheRead: 30_000, output: 200));
        _profile.Append(_profile.SubagentPath(first, "x1"), Lines.Assistant("m2", input: 5, cacheRead: 30_000, output: 200, sidechain: true), Lines.Assistant("s1", input: 40, output: 500, sidechain: true));
        _launcher.Process(0).Emit(Init(first));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle }, "the first turn to end");
        var one = Counted(first);
        one.ShouldBeGreaterThan(0);
        Row().SpendWeighted.ShouldBe(one);

        // Claude Code goes on under another session id: the row follows it and sums both.
        const string second = "d4e5f6a7-0000-4000-8000-000000000004";
        _profile.Append(_profile.TranscriptPath(second), Lines.Assistant("n1", input: 7, cacheCreation: 500, cacheRead: 9_000, output: 100));
        _launcher.Process(0).Emit(Init(second));
        _launcher.Process(0).Emit(Result);
        await Until(() => Row().SessionId == second && Row().SpendWeighted > one, "the second session's spend");

        Row().EarlierSessionIds.ShouldNotBeNull().ShouldContain(first);
        Row().SpendWeighted.ShouldBe(one + Counted(second));
        // The ledger's tokens come from the same row, so the Sessions page and the ledger read one number.
        _ledger.Find([Row().Id]).ShouldNotBeNull().Tokens.ShouldBe(Row().SpendWeighted);
    }

    [Fact]
    public async Task TheSpendIsTheSameAfterAResumeAndAfterAFreshWatchtowerReadsTheSameTranscripts()
    {
        await _tower.LookAsync(Ct);
        var session = _launcher.SessionOf(0);
        _profile.Append(_profile.TranscriptPath(session), Lines.Assistant("m1", input: 10, cacheRead: 40_000, output: 400), Lines.Assistant("m2", input: 3, cacheRead: 41_000, output: 250));
        _launcher.Process(0).Emit(Init(session));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle, SpendWeighted: > 0 }, "the first turn's spend");
        var spend = Row().SpendWeighted;

        // A crash well after it came up, and the resume of the same session by the node's own look.
        _time.Advance(TimeSpan.FromMinutes(30));
        _launcher.Process(0).Exit(1, "boom");
        await Until(() => Row().State == SessionState.Failed, "the crash to show");
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
        _launcher.SessionOf(1).ShouldBe(session);
        Row().SpendWeighted.ShouldBe(spend);

        // A node restart: a fresh watchtower over the same rows and the same transcripts resumes it and counts the same.
        _time.Advance(TimeSpan.FromMinutes(30));
        var again = new WatchtowerStreamTests.FakeLauncher();
        var fresh = NewTower(again, Roles("sonnet-medium..opus-medium"));
        _launcher.Process(1).Exit(1, "the node went down");
        await Until(() => Row().State == SessionState.Failed, "the second crash to show");
        await fresh.LookAsync(Ct);
        again.Started.ShouldHaveSingleItem();
        again.SessionOf(0).ShouldBe(session);
        fresh.Current().ShouldNotBeNull().SpendWeighted.ShouldBe(spend);
    }

    [Fact]
    public async Task AnEarlierTranscriptDeletedBeforeARelaunchStaysInTheSpend()
    {
        await _tower.LookAsync(Ct);
        var first = _launcher.SessionOf(0);
        _profile.Append(_profile.TranscriptPath(first), Lines.Assistant("m1", input: 10, cacheRead: 40_000, output: 400));
        _launcher.Process(0).Emit(Init(first));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle, SpendWeighted: > 0 }, "the first turn's spend");
        const string second = "d4e5f6a7-0000-4000-8000-000000000005";
        _profile.Append(_profile.TranscriptPath(second), Lines.Assistant("n1", input: 7, cacheRead: 9_000, output: 100));
        var both = Counted(first) + Counted(second);
        _launcher.Process(0).Emit(Init(second));
        _launcher.Process(0).Emit(Result);
        await Until(() => Row() is { State: SessionState.Idle } row && row.SpendWeighted == both, "the spend of both sessions");

        File.Delete(_profile.TranscriptPath(first));
        _tower.Models = Roles("opus-high..opus-high");
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        Row().SpendWeighted.ShouldBe(both);
    }

    [Fact]
    public async Task ATranscriptNotThereYetCountsNothingAndIsCountedOnceItIs()
    {
        await _tower.LookAsync(Ct);
        var session = _launcher.SessionOf(0);
        _launcher.Process(0).Emit(Init(session));
        await Until(() => _tower.Current() is { Model: "sonnet" }, "the init's row");
        Row().SpendWeighted.ShouldBe(0);

        _profile.Append(_profile.TranscriptPath(session), Lines.Assistant("m1", input: 10, cacheRead: 40_000, output: 400));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle, SpendWeighted: > 0 }, "the spend once the file is there");
        Row().SpendWeighted.ShouldBe(Counted(session));
    }

    [Fact]
    public async Task ABurstOfStreamedWordsReadsNoTranscript()
    {
        await _tower.LookAsync(Ct);
        var session = _launcher.SessionOf(0);
        var path = _profile.TranscriptPath(session);
        _profile.Append(path, Lines.Assistant("m1", input: 10, cacheRead: 40_000, output: 400));
        _launcher.Process(0).Emit(Init(session));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle, SpendWeighted: > 0 }, "the first turn's spend");
        var spend = Row().SpendWeighted;

        (await Say("look at the flights")).Ok.ShouldBeTrue();
        await Until(() => Row().State == SessionState.Working, "it to be working");
        // The file grows and the words stream: the row is not read again until the turn ends (a word never reaches the tracker's reading).
        _profile.Append(path, Lines.Assistant("m2", input: 3, cacheRead: 41_000, output: 900));
        for (var i = 0; i < 200; i++)
        {
            _launcher.Process(0).Emit(Words("word " + i));
        }
        await Until(() => _tower.CurrentStream() is { PartialText.Length: > 0 }, "the words to arrive");
        Row().SpendWeighted.ShouldBe(spend);

        _launcher.Process(0).Emit(Result);
        await Until(() => Row() is { State: SessionState.Idle, SpendWeighted: var now } && now > spend, "the turn's end to count what was added");
        Row().SpendWeighted.ShouldBe(Counted(session));
    }

    [Fact]
    public async Task TheChatPageCarriesTheRowTheSettingsPairTheChoicesAndTheCompactShare()
    {
        await UpAndIdleAsync();

        var page = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile)).Page(-1);

        page.WatchtowerRow.ShouldNotBeNull().Id.ShouldBe(Row().Id);
        page.WatchtowerRow.Model.ShouldBe("sonnet");
        page.WatchtowerSetting.ShouldBe("sonnet-medium");
        page.WatchtowerChoices.ShouldBe(RoleRange.Line);
        page.CompactShare.ShouldBe(60);
        page.CompactIdleMinutes.ShouldBe(50);
        page.CompactAbove.ShouldBe(100_000);
        page.SwitchWaits.ShouldBeNull();
    }

    [Fact]
    public async Task AWaitReasonIsSaidWhileASwitchWaitsOnARunningTurn()
    {
        await UpAndIdleAsync();
        var chat = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile));
        (await Say("look at the flights")).Ok.ShouldBeTrue();
        await Until(() => Row().State == SessionState.Working, "it to be working");

        _tower.Models = Roles("opus-high..opus-high");

        var waiting = chat.Page(-1);
        waiting.WatchtowerSetting.ShouldBe("opus-high");
        waiting.SwitchWaits.ShouldNotBeNull().ShouldContain("its turn ends first");

        _launcher.Process(0).Emit(Result);
        await Until(() => Row().State == SessionState.Idle, "the turn to end");
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ASwitchHeldByATurnOutageSaysSoAndReadingThePageTakesNoProbe()
    {
        await UpAndIdleAsync();
        var outage = new TurnOutage(_state);
        _tower.Gate.Outage = outage;
        outage.AccountChanged(_time.GetUtcNow());
        _time.Advance(TurnOutage.ProbeEvery + TimeSpan.FromMinutes(1));
        _tower.Models = Roles("opus-high..opus-high");
        var chat = new WatchtowerChat(_tower, new TranscriptBook(_profile.Profile));

        for (var i = 0; i < 3; i++)
        {
            chat.Page(-1).SwitchWaits.ShouldNotBeNull().ShouldContain("held by the start gate: sessions are not taking turns since");
        }

        // The probe is still there for the first start that asks.
        outage.Probe("the first start", _time.GetUtcNow()).ShouldBeTrue();
    }

    [Fact]
    public async Task ABackgroundWatchtowersPageCarriesNoneOfThem()
    {
        var background = NewTower(null, Roles("sonnet-medium..opus-medium"));

        var page = new WatchtowerChat(background, new TranscriptBook(_profile.Profile)).Page(-1);

        page.WatchtowerRow.ShouldBeNull();
        page.WatchtowerSetting.ShouldBeNull();
        page.WatchtowerChoices.ShouldBeNull();
        page.SwitchWaits.ShouldBeNull();
        page.CompactShare.ShouldBeNull();
        page.CompactIdleMinutes.ShouldBeNull();
        page.CompactAbove.ShouldBeNull();
        await Task.CompletedTask;
    }

    [Fact]
    public void ADesignsChatPageCarriesNoneOfThem()
    {
        var page = new ChatPage { Entries = [], Total = 0, Status = "idle" };

        page.WatchtowerRow.ShouldBeNull();
        page.WatchtowerSetting.ShouldBeNull();
        page.WatchtowerChoices.ShouldBeNull();
        page.SwitchWaits.ShouldBeNull();
        page.CompactShare.ShouldBeNull();
    }
}
