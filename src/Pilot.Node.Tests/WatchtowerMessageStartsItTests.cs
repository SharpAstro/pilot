using Microsoft.Extensions.DependencyInjection;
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
/// A message starts a watchtower that does not run (#2301): the person's whatever holds the node's own start but a reboot, anybody else's
/// held as that one is. Over the fakes of <see cref="WatchtowerStreamTests"/> and a fake clock.
/// </summary>
public sealed class WatchtowerMessageStartsItTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);

    private const string Result = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wtmsg-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly FakeWorkers _workers = new();
    private readonly SessionLedger _ledger;
    private readonly TempProfile _profile = new();
    private readonly FakeClaudeAgents _agents = new();
    private readonly FakeSessionDelivery _delivery;
    private readonly RebootHold _reboot = new();
    private readonly StartGate _gate;
    private Watchtower _tower;
    private readonly SessionMessenger _messenger;

    public WatchtowerMessageStartsItTests()
    {
        _options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = new NodeState(new InMemoryJournal(), _time);
        _ledger = new SessionLedger(SessionLedger.FileIn(_data), _time);
        _gate = new StartGate(_state, _time) { Reboot = _reboot };
        var tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance)
        {
            Launched = _ledger,
            IsStreamSession = id => _tower?.OwnsSession(id) == true,
        };
        _delivery = new FakeSessionDelivery(_agents);
        _tower = NewTower(_launcher);
        _messenger = new SessionMessenger(_state, tracker, _delivery, TextWriter.Synchronized(new StringWriter()), ledger: _ledger) { Streams = () => _tower };
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
    }

    private Watchtower NewTower(IStreamProcessLauncher streams) => new(_state, _workers, Run, _options, _time)
    {
        Pilot = "pilot",
        AllowedTools = ClaudePermissions.SessionRules("/bin/pilot.exe"),
        Streams = streams,
        Ledger = _ledger,
        Error = new StringWriter(),
        Gate = _gate,
    };

    public void Dispose()
    {
        _profile.Dispose();
        TestDirs.DeleteTree(_data);
    }

    private async Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken) => command.Verb switch
    {
        Verbs.Say => await _messenger.SayAsync(command, cancellationToken),
        Verbs.EndSession => await _messenger.EndAsync(command, cancellationToken),
        _ => _state.Complete(command, null),
    };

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

    private async Task UpAsync()
    {
        await _tower.LookAsync(Ct);
        _launcher.Process(0).Emit($$"""{"type":"system","subtype":"init","session_id":"{{_launcher.SessionOf(0)}}","model":"sonnet"}""");
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle }, "the first reply to leave it idle");
        _time.Advance(TimeSpan.FromMinutes(40));
    }

    private async Task CrashAsync()
    {
        _launcher.Process(0).Exit(143);
        await Until(() => _tower.Current() is { State: SessionState.Failed }, "the exit to show on its row");
    }

    // 95 % of the window, and an account limit that has not ended.
    private DateTimeOffset HoldTheNode()
    {
        var until = _time.GetUtcNow() + TimeSpan.FromHours(2);
        _state.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = until } });
        _gate.Outage = new TurnOutage(_state);
        _gate.Outage.OpenLimit(until, "test", _time.GetUtcNow());
        return until;
    }

    private NodeCommands Commands() => new(new ServiceCollection().AddSingleton(_tower).AddSingleton(_messenger).AddSingleton<TimeProvider>(_time).AddSingleton(new RoleModels(null)).BuildServiceProvider(), _state);

    // The tell as the node routes it: the watchtower is brought up for it, and the words said to its session.
    private async Task<(string? Error, string? Way)> Tell(string words, bool persons, string? requestId = null)
    {
        var said = await Commands().RunAsync(new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = [words], Who = persons ? "gui" : "du1-tia9-parser", Agent = !persons, RequestId = requestId }, Ct);
        return (said.Error, said.Way);
    }

    private string At(DateTimeOffset at) => LocalMoment.Of(at, _time.GetUtcNow());

    private static int Count(WatchtowerStreamTests.FakeProcess process, string words) => process.Said.Count(s => s.Contains(words, StringComparison.Ordinal));

    [Fact]
    public async Task ThePersonsMessageStartsItOnceOnItsConversationWhateverHoldsTheNodesOwnStart()
    {
        await UpAsync();
        await CrashAsync();
        HoldTheNode();
        var session = _launcher.SessionOf(0);

        (await Tell("are you there?", persons: true, "req-1")).Error.ShouldBeNull();
        (await Tell("are you there?", persons: true, "req-1")).Error.ShouldBeNull();

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
        _launcher.SessionOf(1).ShouldBe(session);
        Count(_launcher.Process(1), "are you there?").ShouldBe(1);
    }

    [Fact]
    public async Task AfterARestartOfTheNodeAMessageGoesToItsStreamProcessAndNeverToABackgroundCopy()
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        var next = new WatchtowerStreamTests.FakeLauncher();
        _tower = NewTower(next);

        var said = await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(_tower.Current().ShouldNotBeNull().Id), Args = ["hello again"], Who = "gui" }, Ct);

        said.Error.ShouldBeNull();
        said.Way.ShouldBe(SayWays.Streamed);
        next.Started.ShouldHaveSingleItem().Arguments.ShouldContain("--resume");
        next.SessionOf(0).ShouldBe(_launcher.SessionOf(0));
        Count(next.Process(0), "hello again").ShouldBe(1);
        _delivery.Resumes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASayToOneEndedOnPurposeDoesNotWakeIt()
    {
        await UpAsync();
        var row = _tower.Current().ShouldNotBeNull();
        (await _messenger.EndAsync(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(row.Id), Args = ["enough"], Who = "gui" }, Ct)).Error.ShouldBeNull();
        var next = new WatchtowerStreamTests.FakeLauncher();
        _tower = NewTower(next);

        var said = await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = ["wake up"], Who = "gui" }, Ct);

        said.Error.ShouldNotBeNull().ShouldContain("is not woken by a say");
        next.Started.ShouldBeEmpty();
        _delivery.Resumes.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARebootAskedForRefusesThePersonsMessageInWordsThatAreSo()
    {
        await UpAsync();
        await CrashAsync();
        _reboot.Set(_time.GetUtcNow());

        var error = (await Tell("now?", persons: true)).Error.ShouldNotBeNull();

        error.ShouldEndWith("; a reboot was asked for, and the node starts it once that is done or cancelled");
        _launcher.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnybodyElsesMessageIsHeldAsTheNodesOwnStartIsAndAnsweredWithHowItStands()
    {
        await UpAsync();
        await CrashAsync();
        var until = HoldTheNode();

        var error = (await Tell("status?", persons: false)).Error.ShouldNotBeNull();

        error.ShouldStartWith("the watchtower has not been running since ");
        error.ShouldEndWith($"; the node starts it at {At(until)}; {WatchtowerWords.MessageStarts}");
        _launcher.Started.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AStartThatFailedIsAnsweredWithWhyAndWhenTheNodeTriesAgain()
    {
        await UpAsync();
        await CrashAsync();
        _launcher.Fail = new IOException("claude is not there");

        var error = (await Tell("go", persons: true)).Error.ShouldNotBeNull();

        error.ShouldStartWith("the watchtower did not start: claude is not there; ");
        error.ShouldContain($"the node starts it at {At(_time.GetUtcNow() + _tower.RetryAfter)}");
    }

    [Fact]
    public async Task ThePersonsStartClearsTheParking()
    {
        await UpAsync();
        await CrashAsync();
        _launcher.Fail = new IOException("claude is not there");
        await _tower.LookAsync(Ct);
        _time.Advance(_tower.RetryAfter);
        await _tower.LookAsync(Ct);
        _launcher.Fail = null;
        (await _tower.BringUpAsync(persons: false, "tests", Ct)).Target.ShouldBeNull();

        var up = await _tower.BringUpAsync(persons: true, "tests", Ct);

        up.Target.ShouldNotBeNull();
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task WithNoneBeforeTheStartIsAFreshOneAndOneThatRunsIsSaidToRunAlready()
    {
        var up = await _tower.BringUpAsync(persons: true, "tests", Ct);

        up.Error.ShouldBeNull();
        var row = _tower.Current().ShouldNotBeNull();
        up.Target.ShouldBe(Verbs.SessionTarget(row.Id));
        _launcher.Started.ShouldHaveSingleItem().Arguments.ShouldContain("--session-id");

        var again = await _tower.BringUpAsync(persons: true, "tests", Ct);

        again.Way.ShouldBe($"the watchtower runs already ({row.Id}): nothing was started");
        _launcher.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OnAChangedBriefTheStartIsAFreshOne()
    {
        await UpAsync();
        await CrashAsync();
        File.WriteAllText(_tower.BriefFile, "another brief");
        _tower = NewTower(_launcher);

        (await _tower.BringUpAsync(persons: true, "tests", Ct)).Error.ShouldBeNull();

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--session-id");
    }

    [Fact]
    public async Task TheStartVerbStartsItWhateverHoldsTheNodesOwnStartAndSaysSoWhenItRuns()
    {
        await UpAsync();
        await CrashAsync();
        HoldTheNode();
        var start = new CommandRequest { Verb = Verbs.StartWatchtower, Target = Verbs.WatchtowerTarget, Who = "gui" };

        (await Commands().RunAsync(start, Ct)).Error.ShouldBeNull();

        _launcher.Started.Count.ShouldBe(2);
        var again = await Commands().RunAsync(start, Ct);
        again.Way.ShouldNotBeNull().ShouldContain("runs already");
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ASayToItsStoredRowDoesNotResumeItOnAnOlderBrief()
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        File.WriteAllText(_tower.BriefFile, "another brief");
        var next = new WatchtowerStreamTests.FakeLauncher();
        _tower = NewTower(next);

        var said = await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(_tower.Current().ShouldNotBeNull().Id), Args = ["hello"], Who = "gui" }, Ct);

        said.Error.ShouldNotBeNull().ShouldContain("an older brief");
        next.Started.ShouldBeEmpty();
        _delivery.Resumes.ShouldBeEmpty();
    }
}
