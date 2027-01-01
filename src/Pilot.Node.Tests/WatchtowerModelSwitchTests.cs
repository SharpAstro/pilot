using Microsoft.Extensions.Hosting;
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
/// The person's switch of the watchtower's model and effort (PIL1859): <c>watchtower-model</c> saves this node's own watchtower-range, the idle
/// stream watchtower is relaunched on <c>--resume</c> of the same session at its next idle (never mid-turn, never a fresh generation), and the
/// pair is kept by every start and resume after. On the fake stream launcher <see cref="WatchtowerStreamTests"/> uses: in memory, a fake clock,
/// no process.
/// </summary>
public sealed class WatchtowerModelSwitchTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 12, 16, 9, 0, 0, TimeSpan.Zero);

    private const string Result = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wtmodel-" + Guid.NewGuid().ToString("N"));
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
    private readonly RoleModels _roles;
    private readonly NodeSettingsCommands _commands;
    private readonly List<CommandRequest> _ran = [];

    public WatchtowerModelSwitchTests()
    {
        _options = new NodeOptions("/tmp/n.sock", _data, MachinePrefix: "DU1");
        _state = new NodeState(new InMemoryJournal(), _time);
        _ledger = new SessionLedger(SessionLedger.FileIn(_data), _time);
        // The node starts on a range from sonnet-medium up to opus-medium: the switch changes where it starts, not how high it may step.
        var saved = NodeSettings.With(new NodeSettings(), RoleModels.RangeKey(RoleModels.Watchtower), ["sonnet-medium..opus-medium"]).Settings
            ?? throw new InvalidOperationException("the starting range was not accepted");
        saved.Write(_options.SettingsFile);
        _roles = new RoleModels(saved);
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance)
        {
            Launched = _ledger,
            IsStreamSession = id => _tower?.OwnsSession(id) == true,
        };
        _delivery = new FakeSessionDelivery(_agents);
        _tower = NewTower(_launcher, _roles);
        _messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), ledger: _ledger) { Streams = () => _tower };
        _commands = new NodeSettingsCommands(_options, _state, new NodeRestarter(new FakeLifetime(), NullLogger<NodeRestarter>.Instance),
            new NodeSetup(_options, Path.Combine(_data, "pilot-node.exe"), _data), _time, new JobRunner(_state, _options, _time), _roles, FakeSignIn.None);
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
    }

    private Watchtower NewTower(WatchtowerStreamTests.FakeLauncher launcher, RoleModels models, string pilot = "pilot") => new(_state, _workers, Run, _options, _time)
    {
        Pilot = pilot,
        AllowedTools = ClaudePermissions.SessionRules("/bin/pilot.exe"),
        Streams = launcher,
        Ledger = _ledger,
        Error = new StringWriter(),
        Models = models,
    };

    public void Dispose()
    {
        _profile.Dispose();
        TestDirs.DeleteTree(_data);
    }

    private async Task<CommandResult> Run(CommandRequest command, CancellationToken cancellationToken)
    {
        _ran.Add(command);
        return command.Verb switch
        {
            Verbs.Say => await _messenger.SayAsync(command, cancellationToken),
            Verbs.Compact => await _messenger.CompactAsync(command, cancellationToken),
            Verbs.EndSession => await _messenger.EndAsync(command, cancellationToken),
            _ => _state.Complete(command, null),
        };
    }

    private static CommandRequest Switch(params string[] args) =>
        new() { Verb = Verbs.WatchtowerModel, Target = Verbs.WatchtowerTarget, Args = args, Who = "gui" };

    private CommandResult SwitchTo(string pair) => _commands.WatchtowerModel(Switch(pair), _tower);

    private SessionRow Row() => _tower.Current().ShouldNotBeNull();

    private Task<CommandResult> Say(string text) =>
        _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(Row().Id), Args = [text], Who = "gui" }, Ct);

    private static string Init(string id) => $$"""{"type":"system","subtype":"init","session_id":"{{id}}","model":"sonnet"}""";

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

    /// <summary>A look that starts it on sonnet-medium, and the first reply that leaves it idle.</summary>
    private async Task UpAndIdleAsync()
    {
        await _tower.LookAsync(Ct);
        _launcher.Started.ShouldHaveSingleItem();
        _launcher.Process(0).Emit(Init(_launcher.SessionOf(0)));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle }, "the first reply to leave it idle");
    }

    private static void RanOn(IReadOnlyList<string> arguments, string model, string effort)
    {
        arguments[arguments.ToList().IndexOf("--model") + 1].ShouldBe(model);
        arguments[arguments.ToList().IndexOf("--effort") + 1].ShouldBe(effort);
    }

    [Fact]
    public async Task AnIdleWatchtowerSwitchedToOpusHighIsRelaunchedOnResumeOfTheSameSessionWithNoDividerOrFreshBrief()
    {
        await UpAndIdleAsync();
        var session = _launcher.SessionOf(0);
        var id = Row().Id;
        RanOn(_launcher.Started[0].Arguments, "sonnet", "medium");

        var switched = SwitchTo("opus-high");

        switched.Ok.ShouldBeTrue(switched.Error);
        switched.Way.ShouldNotBeNull().ShouldContain("watchtower-range saved as opus-high..opus-high");
        switched.Way.ShouldContain("switches to opus-high at its next idle");
        switched.Way.ShouldContain("sonnet-medium");
        _launcher.Started.ShouldHaveSingleItem();

        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        var arguments = _launcher.Started[1].Arguments;
        arguments.ShouldContain("--resume");
        arguments.ShouldNotContain("--session-id");
        _launcher.SessionOf(1).ShouldBe(session);
        RanOn(arguments, "opus", "high");
        _tower.NewestStreamProcess().ShouldNotBeNull().ProcessId.ShouldBe(_launcher.Process(1).Id);
        // No fresh brief: the one thing written is the line that says the person switched it.
        _launcher.Process(1).Said.ShouldHaveSingleItem().ShouldContain("switched your model");
        _launcher.Process(1).Said[0].ShouldContain("opus at effort high");
        Row().Id.ShouldBe(id);
        _tower.Generations().ShouldHaveSingleItem();
        _ran.ShouldNotContain(c => c.Verb == Verbs.EndSession);
        _ledger.Find([id]).ShouldNotBeNull().Resumes.ShouldContain(r => r.Contains("opus", StringComparison.Ordinal));
        _workers.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task AWatchtowerAlreadyOnThePairIsLeftAloneAndTheAnswerSaysSo()
    {
        await UpAndIdleAsync();

        var switched = SwitchTo("sonnet-medium");

        switched.Ok.ShouldBeTrue(switched.Error);
        switched.Way.ShouldNotBeNull().ShouldContain("already on sonnet-medium");
        await _tower.LookAsync(Ct);
        _launcher.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AWatchtowerMidTurnIsNotRelaunchedAndIsOnceItsTurnEnds()
    {
        await UpAndIdleAsync();
        (await Say("look at the flights")).Ok.ShouldBeTrue();
        await Until(() => Row().State == SessionState.Working, "it to be working");

        var switched = SwitchTo("opus-high");

        switched.Ok.ShouldBeTrue(switched.Error);
        await _tower.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _tower.LookAsync(Ct);
        _launcher.Started.ShouldHaveSingleItem();
        _launcher.Process(0).Killed.ShouldBeFalse();

        _launcher.Process(0).Emit(Result);
        await Until(() => Row().State == SessionState.Idle, "the turn to end");
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.SessionOf(1).ShouldBe(_launcher.SessionOf(0));
        RanOn(_launcher.Started[1].Arguments, "opus", "high");
    }

    [Fact]
    public async Task ARestartForAnotherClaudeAccountIsNoSwitchAndOneStillToComeIsToldAsEver()
    {
        var login = new AccountRow { Email = "ada@example.org", Organization = "Example" };
        _tower.Account = () => login;
        await UpAndIdleAsync();
        SwitchTo("opus-high").Ok.ShouldBeTrue();

        login = new AccountRow { Email = "bob@example.org", Organization = "Example" };
        _state.PutUsage(new UsageRow { Account = login, ReadAt = _time.GetUtcNow() });
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        RanOn(_launcher.Started[1].Arguments, "sonnet", "medium");
        _launcher.Process(1).Said.ShouldBeEmpty();
        _launcher.Process(1).Emit(Init(_launcher.SessionOf(1)));
        await Until(() => Row().State == SessionState.Idle, "it to be up again");

        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(3);
        RanOn(_launcher.Started[2].Arguments, "opus", "high");
        _launcher.Process(2).Said.ShouldHaveSingleItem().ShouldContain("because gui switched your model");
    }

    [Fact]
    public async Task ARestartForAnotherClaudeAccountLeavesAHeldSwitchsWaitAsItWasSaid()
    {
        var login = new AccountRow { Email = "ada@example.org", Organization = "Example" };
        _tower.Account = () => login;
        await UpAndIdleAsync();
        var spent = new UsageWindow { UsedPercent = 99, ResetsAt = _time.GetUtcNow() + TimeSpan.FromHours(2) };
        _state.PutUsage(new UsageRow { Account = login, FiveHour = spent, ReadAt = _time.GetUtcNow() });
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        await _tower.LookAsync(Ct);
        CardRow[] Waits() => [.. _state.Cards().Where(c => c.Title.StartsWith("The watchtower waits to restart", StringComparison.Ordinal))];
        // It runs meanwhile, so its card says nothing of a start, of the node's or by a message.
        var summary = Waits().ShouldHaveSingleItem().Summary.ShouldNotBeNull();
        summary.ShouldStartWith("The watchtower waits to restart on its new model.");
        summary.ShouldNotContain("waits to start");
        summary.ShouldNotContain(WatchtowerWords.MessageStarts);

        login = new AccountRow { Email = "bob@example.org", Organization = "Example" };
        _state.PutUsage(new UsageRow { Account = login, FiveHour = spent, ReadAt = _time.GetUtcNow() });
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);
        await Until(() => Row().State == SessionState.Idle, "the restarted one to be idle");
        await _tower.LookAsync(Ct);

        Waits().ShouldHaveSingleItem().Outcome.ShouldNotBe(StartGate.TakenOutcome);
        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ARestartForAnotherAccountIsNoEndInTheLedger()
    {
        var login = new AccountRow { Email = "ada@example.org", Organization = "Example" };
        _tower.Account = () => login;
        await UpAndIdleAsync();

        login = new AccountRow { Email = "bob@example.org", Organization = "Example" };
        _state.PutUsage(new UsageRow { Account = login, ReadAt = _time.GetUtcNow() });
        await _tower.LookAsync(Ct);
        _launcher.Started.Count.ShouldBe(2);

        // Told nothing, it has no turn that would open its account again. A node that dies now is to find it as one that was running.
        await Until(() => Row().State == SessionState.Idle, "the restarted one to be idle");
        _ledger.Find([Row().Id]).ShouldNotBeNull().ShouldSatisfyAllConditions(e => e.EndReason.ShouldBeNull(), e => e.EndedAt.ShouldBeNull());
    }

    [Fact]
    public async Task AFailedSwitchGoesOnWithTheConversationFirstAndIsMadeAfterThat()
    {
        await UpAndIdleAsync();
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        _launcher.Fail = new IOException("claude is not there");

        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldHaveSingleItem();
        _state.Cards(openOnly: true).Single(c => c.Kind == Watchtower.Down).ShouldSatisfyAllConditions(
            c => c.Title.ShouldBe("The watchtower could not restart on its new model"),
            c => c.Detail.ShouldNotBeNull().ShouldEndWith(" minutes, in the same conversation"));

        // On what it ran on before, and told nothing.
        _launcher.Fail = null;
        _time.Advance(_tower.RetryAfter);
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.SessionOf(1).ShouldBe(_launcher.SessionOf(0));
        RanOn(_launcher.Started[1].Arguments, "sonnet", "medium");
        _launcher.Process(1).Said.ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == Watchtower.Down);

        _launcher.Process(1).Emit(Init(_launcher.SessionOf(1)));
        await Until(() => Row().State == SessionState.Idle, "it to be up again");
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(3);
        _launcher.SessionOf(2).ShouldBe(_launcher.SessionOf(0));
        RanOn(_launcher.Started[2].Arguments, "opus", "high");
        _launcher.Process(2).Said.ShouldHaveSingleItem().ShouldContain("because gui switched your model");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASwitchBeforeTheFailedRestartIsTriedAgainSaysWhatComesFirstAndIsItsMakers(bool back)
    {
        await UpAndIdleAsync();
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        _launcher.Fail = new IOException("claude is not there");
        await _tower.LookAsync(Ct);

        if (back)
        {
            SwitchTo("sonnet-medium").Way.ShouldNotBeNull().ShouldEndWith("the next start goes on with its conversation on sonnet-medium, as it ran before");
            // Nobody's switch is left to tell of: a changed setting after that is just the setting.
            _roles.Apply(NodeSettings.With(new NodeSettings(), RoleModels.RangeKey(RoleModels.Watchtower), ["opus-medium..opus-medium"]).Settings.ShouldNotBeNull());
        }
        else
        {
            _commands.WatchtowerModel(Switch("opus-medium") with { Who = "ada" }, _tower).Way
                .ShouldNotBeNull().ShouldEndWith("the next start goes on with its conversation on sonnet-medium, and switches to opus-medium at its next idle after that");
        }

        _launcher.Fail = null;
        _time.Advance(_tower.RetryAfter);
        await _tower.LookAsync(Ct);
        RanOn(_launcher.Started[1].Arguments, "sonnet", "medium");
        _launcher.Process(1).Emit(Init(_launcher.SessionOf(1)));
        await Until(() => Row().State == SessionState.Idle, "it to be up again");
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(3);
        RanOn(_launcher.Started[2].Arguments, "opus", "medium");
        _launcher.Process(2).Said.ShouldHaveSingleItem().ShouldContain(back ? "as Settings now say" : "because ada switched your model");
    }

    [Theory]
    [InlineData(false, "it runs on sonnet-medium now")]
    [InlineData(true, "the next start goes on with its conversation on sonnet-medium")]
    public async Task ASwitchThatTheStartGateHoldsSaysSoBeforeAFailedRestartIsTriedAgainToo(bool failed, string first)
    {
        await UpAndIdleAsync();
        if (failed)
        {
            SwitchTo("opus-high").Ok.ShouldBeTrue();
            _launcher.Fail = new IOException("claude is not there");
            await _tower.LookAsync(Ct);
        }
        _state.PutUsage(new UsageRow { FiveHour = new UsageWindow { UsedPercent = 99, ResetsAt = _time.GetUtcNow() + TimeSpan.FromHours(2) }, ReadAt = _time.GetUtcNow() });

        SwitchTo("opus-medium").Way.ShouldNotBeNull().ShouldContain($"{first}; the switch to opus-medium is held by the start gate: ");
    }

    [Fact]
    public async Task ASayBeforeTheFailedRestartIsTriedAgainMakesItAndNoSwitch()
    {
        var login = new AccountRow { Email = "ada@example.org", Organization = "Example" };
        _tower.Account = () => login;
        await UpAndIdleAsync();
        login = new AccountRow { Email = "bob@example.org", Organization = "Example" };
        _state.PutUsage(new UsageRow { Account = login, ReadAt = _time.GetUtcNow() });
        _launcher.Fail = new IOException("claude is not there");
        await _tower.LookAsync(Ct);
        // The node goes on with the conversation by itself, and the button says that it does not.
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == Watchtower.Down);
        card.Detail.ShouldBe($"claude is not there; the node tries again in {_tower.RetryAfter.TotalMinutes:0} minutes, in the same conversation");
        card.Choices.ShouldHaveSingleItem().ShouldSatisfyAllConditions(
            c => (c.Label, c.Verb).ShouldBe(("Start a fresh watchtower now", Verbs.RestartWatchtower)),
            c => c.Consequence.ShouldNotBeNull().ShouldContain("knows nothing of the conversation"));
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        _launcher.Fail = null;

        (await Say("are you there?")).Ok.ShouldBeTrue();

        _launcher.Started.Count.ShouldBe(2);
        RanOn(_launcher.Started[1].Arguments, "sonnet", "medium");
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == Watchtower.Down);

        // The switch is made once that turn and the retry time are over, and it is told of it.
        _launcher.Process(1).Emit(Init(_launcher.SessionOf(1)));
        _launcher.Process(1).Emit(Result);
        await Until(() => Row().State == SessionState.Idle, "its answer to leave it idle");
        _time.Advance(_tower.RetryAfter);
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(3);
        RanOn(_launcher.Started[2].Arguments, "opus", "high");
        _launcher.Process(2).Said.ShouldHaveSingleItem().ShouldContain("on opus at effort high");
    }

    [Fact]
    public async Task ANodeThatStartsBeforeTheFailedRestartIsTriedAgainGoesOnWithTheConversation()
    {
        var login = new AccountRow { Email = "ada@example.org", Organization = "Example" };
        _tower.Account = () => login;
        await UpAndIdleAsync();
        var session = Row().SessionId;
        login = new AccountRow { Email = "bob@example.org", Organization = "Example" };
        _state.PutUsage(new UsageRow { Account = login, ReadAt = _time.GetUtcNow() });
        _launcher.Fail = new IOException("claude is not there");
        await _tower.LookAsync(Ct);
        Row().ShouldSatisfyAllConditions(r => r.State.ShouldBe(SessionState.Ended), r => r.EndedBecause.ShouldNotBeNull().ShouldBe("it exited for a restart that could not be made yet"));

        var launcher = new WatchtowerStreamTests.FakeLauncher();
        await NewTower(launcher, _roles).LookAsync(Ct);

        var arguments = launcher.Started.ShouldHaveSingleItem().Arguments.ToList();
        arguments[arguments.IndexOf("--resume") + 1].ShouldBe(session);
        launcher.Process(0).Said.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACrashResumeStartsWithTheSwitchedPair()
    {
        await UpAndIdleAsync();
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        // A watchtower that lived a while: one that ends as it starts is churn, tried again only after the retry time.
        _time.Advance(TimeSpan.FromMinutes(40));
        _launcher.Process(0).Exit(1, "socket hang up");
        await Until(() => Row().State == SessionState.Failed, "the exit to show on its row");

        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
        _launcher.SessionOf(1).ShouldBe(_launcher.SessionOf(0));
        RanOn(_launcher.Started[1].Arguments, "opus", "high");
    }

    [Fact]
    public async Task ASayAfterItEndedResumesOnTheSwitchedPair()
    {
        await UpAndIdleAsync();
        SwitchTo("opus-low").Ok.ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(40));
        _launcher.Process(0).Exit(1);
        await Until(() => Row().State == SessionState.Failed, "the exit to show on its row");

        (await Say("are you there?")).Ok.ShouldBeTrue();

        _launcher.Started.Count.ShouldBe(2);
        _launcher.SessionOf(1).ShouldBe(_launcher.SessionOf(0));
        RanOn(_launcher.Started[1].Arguments, "opus", "low");
        _launcher.Process(1).Said.ShouldBe(["are you there?"]);
    }

    [Fact]
    public async Task ACompactionKeepsTheSwitchedPairForTheResumeAfterIt()
    {
        await UpAndIdleAsync();
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        var compacted = await _messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = Verbs.SessionTarget(Row().Id), Args = ["keep the flights"], Who = LegWatch.Who }, Ct);
        compacted.Ok.ShouldBeTrue(compacted.Error);
        // Claude Code continues the conversation under a new session id after a compaction.
        const string After = "11111111-2222-4333-8444-555555555555";
        _launcher.Process(0).Emit(Init(After));
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Generations().Count == 2 && Row().State == SessionState.Idle, "the compaction to be a generation and the turn over");

        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.SessionOf(1).ShouldBe(After);
        RanOn(_launcher.Started[1].Arguments, "opus", "high");
    }

    [Fact]
    public async Task AChangedBriefStartsAFreshWatchtowerOnTheSwitchedPair()
    {
        await UpAndIdleAsync();
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        var next = NewTower(_launcher, _roles, pilot: "pilot --changed");

        await next.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--session-id");
        _launcher.Started[1].Arguments.ShouldNotContain("--resume");
        RanOn(_launcher.Started[1].Arguments, "opus", "high");
    }

    [Fact]
    public async Task ANodeStopThenTheNextNodesResumeStartsWithTheSwitchedPair()
    {
        await UpAndIdleAsync();
        var session = _launcher.SessionOf(0);
        SwitchTo("opus-high").Ok.ShouldBeTrue();
        await _tower.StopAsync(Ct);

        // The next node reads the setting back from its file.
        var launcher = new WatchtowerStreamTests.FakeLauncher();
        var next = NewTower(launcher, new RoleModels(NodeSettings.Read(_options.SettingsFile)));
        await next.LookAsync(Ct);

        launcher.Started.ShouldHaveSingleItem();
        launcher.Started[0].Arguments.ShouldContain("--resume");
        launcher.SessionOf(0).ShouldBe(session);
        RanOn(launcher.Started[0].Arguments, "opus", "high");
    }

    [Fact]
    public async Task AMaxHigherThanTheSwitchedPairIsKeptAsTheRangesMax()
    {
        await UpAndIdleAsync();

        var switched = SwitchTo("sonnet-low");

        switched.Ok.ShouldBeTrue(switched.Error);
        _roles.Range(RoleModels.Watchtower).ToString().ShouldBe("sonnet-low..opus-medium");
        NodeSettings.Read(_options.SettingsFile).Get(RoleModels.RangeKey(RoleModels.Watchtower)).ShouldBe(["sonnet-low..opus-medium"]);
    }

    [Theory]
    [InlineData("opus-max", "never takes effort max")]
    [InlineData("max", "never takes effort max")]
    [InlineData("gpt-5", "is not a pair")]
    [InlineData("opus-turbo", "is not a pair")]
    [InlineData("", "is not a pair")]
    public async Task ABadPairAndEffortMaxAreRefusedWithTheReasonAndChangeNothing(string pair, string reason)
    {
        await UpAndIdleAsync();
        var before = _roles.Range(RoleModels.Watchtower).ToString();
        var file = File.ReadAllText(_options.SettingsFile);

        var refused = SwitchTo(pair);

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain(reason);
        _roles.Range(RoleModels.Watchtower).ToString().ShouldBe(before);
        File.ReadAllText(_options.SettingsFile).ShouldBe(file);
        await _tower.LookAsync(Ct);
        _launcher.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ACallThatNamesNoWatchtowerOrNoPairOrTwoIsRefusedAndChangesNothing()
    {
        await UpAndIdleAsync();
        var before = _roles.Range(RoleModels.Watchtower).ToString();

        _commands.WatchtowerModel(Switch(), _tower).Ok.ShouldBeFalse();
        _commands.WatchtowerModel(Switch("opus-high", "sonnet-low"), _tower).Ok.ShouldBeFalse();
        _commands.WatchtowerModel(Switch("opus-high") with { Target = Verbs.NodeTarget }, _tower).Ok.ShouldBeFalse();

        _roles.Range(RoleModels.Watchtower).ToString().ShouldBe(before);
    }

    [Fact]
    public void TheWatchtowersOwnCallIsRefusedAndAPersonsOrAnAssistantsIsNot()
    {
        Standing.YourOnlyVerbs.ShouldContain(Verbs.WatchtowerModel);

        var own = Switch("opus-high") with { Who = _tower.Name, Agent = true };
        Standing.Of(own, _state, _tower.Name).Refusal(own, _state).ShouldNotBeNull();

        var person = Switch("opus-high");
        Standing.Of(person, _state, _tower.Name).Refusal(person, _state).ShouldBeNull();

        // An assistant's your-only call runs at once, as chat-now's does.
        var assistant = Switch("opus-high") with { Who = "claude-chat", Agent = true };
        Standing.Of(assistant, _state, _tower.Name).Refusal(assistant, _state).ShouldBeNull();
    }

    [Fact]
    public async Task TheSettingsRowForTheWatchtowerRangeReadsTheSwitchedPair()
    {
        var before = (await _commands.PageAsync(Ct)).Settings.Single(s => s.Key == RoleModels.RangeKey(RoleModels.Watchtower));
        before.Value.ShouldBe("sonnet-medium..opus-medium");

        var switched = SwitchTo("opus-high");

        switched.Setting.ShouldNotBeNull().Value.ShouldBe("opus-high..opus-high");
        var row = (await _commands.PageAsync(Ct)).Settings.Single(s => s.Key == RoleModels.RangeKey(RoleModels.Watchtower));
        row.Value.ShouldBe("opus-high..opus-high");
        row.Saved.ShouldBe("opus-high..opus-high");
        row.Source.ShouldBe(SettingSources.ThisNode);
        row.Pending.ShouldBeFalse();
    }
}
