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
/// What the node says of a watchtower that does not run (#2301): the answer to a tell, the chat page and the node's row say the same, and
/// that one is starting only while one is. Over the fakes of <see cref="WatchtowerStreamTests"/> and a fake clock.
/// </summary>
public sealed class WatchtowerDownTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);

    private const string Result = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wtdown-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly FakeWorkers _workers = new();
    private readonly SessionLedger _ledger;
    private readonly TempProfile _profile = new();
    private readonly FakeClaudeAgents _agents = new();
    private readonly SessionMessenger _messenger;
    private Watchtower _tower;
    private readonly RebootHold _reboot = new();
    private readonly StartGate _gate;

    public WatchtowerDownTests()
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
        _tower = NewTower(_launcher);
        _messenger = new SessionMessenger(_state, tracker, new FakeSessionDelivery(_agents), TextWriter.Synchronized(new StringWriter()), ledger: _ledger) { Streams = () => _tower };
        _state.PutFlight(new FlightRow
        {
            Code = "TIA9", Repo = "tianwen", RepoPath = "/r", Issue = 9, Branch = "flight/tia9", Worktree = "/r/w", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying });
    }

    private Watchtower NewTower(IStreamProcessLauncher? streams, NodeOptions? options = null, string pilot = "pilot") => new(_state, _workers, Run, options ?? _options, _time)
    {
        Pilot = pilot,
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
        var session = _launcher.SessionOf(0);
        _launcher.Process(0).Emit($$"""{"type":"system","subtype":"init","session_id":"{{session}}","model":"sonnet"}""");
        _launcher.Process(0).Emit(Result);
        await Until(() => _tower.Current() is { State: SessionState.Idle }, "the first reply to leave it idle");
        _time.Advance(TimeSpan.FromMinutes(40));
    }

    private async Task CrashAsync()
    {
        _launcher.Process(0).Exit(143);
        await Until(() => _tower.Current() is { State: SessionState.Failed }, "the exit to show on its row");
    }

    private void Quiet()
    {
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed, LandedAt = _time.GetUtcNow() });
    }

    private string At(DateTimeOffset at) => LocalMoment.Of(at, _time.GetUtcNow());

    private string ChatWords(Watchtower tower) =>
        WatchtowerWords.Down(new WatchtowerChat(tower, new TranscriptBook(_profile.Profile), time: _time).Page(-1).WatchtowerDown.ShouldNotBeNull(), _time.GetUtcNow());

    private string RowWords(Watchtower tower) =>
        WatchtowerWords.Line(new NodeRow { Watchtower = tower.Health() }.Watchtower, _time.GetUtcNow()).ShouldNotBeNull();

    private const string ByMessage = "; " + WatchtowerWords.MessageStarts;

    // The three places together: one sentence, on the chat page, as a refused tell's answer and first on the row.
    private string Said(Watchtower? tower = null)
    {
        tower ??= _tower;
        var chat = ChatWords(tower);
        tower.NotRunningWords().ShouldBe(chat);
        RowWords(tower).ShouldStartWith(chat + " · ");
        return chat;
    }

    [Fact]
    public async Task OnTheAccountLimitEveryPlaceNamesTheTimeTheNodeStartsItAndSoDoesTheHandledLine()
    {
        await UpAsync();
        await CrashAsync();
        var until = _time.GetUtcNow() + TimeSpan.FromHours(2);
        _gate.Outage = new TurnOutage(_state);
        _gate.Outage.OpenLimit(until, "test", _time.GetUtcNow());

        await _tower.LookAsync(Ct);

        var said = Said();
        said.ShouldStartWith($"the watchtower has not been running since {At(_time.GetUtcNow())} (it exited (143)");
        said.ShouldEndWith($"; the node starts it at {At(until)}{ByMessage}");
        var line = _state.Cards().Single(c => c.Kind == Watchtower.Waits);
        line.Summary.ShouldBe($"The watchtower waits to start; the node starts it at {At(until)}{ByMessage}.");
    }

    [Fact]
    public async Task ARebootAskedForIsWhatItWaitsFor()
    {
        await UpAsync();
        await CrashAsync();
        _reboot.Set(_time.GetUtcNow());

        await _tower.LookAsync(Ct);

        // Nor does a message start it then.
        Said().ShouldEndWith("; a reboot was asked for, and the node starts it once that is done or cancelled");
    }

    [Fact]
    public async Task OneThatCouldNotBeResumedIsStartedAtTheRetryTimeAndAfterTwoFailuresOnlyOnAChange()
    {
        await UpAsync();
        await CrashAsync();
        _launcher.Fail = new IOException("claude is not there");

        await _tower.LookAsync(Ct);

        Said().ShouldEndWith($"; the node starts it at {At(_time.GetUtcNow() + _tower.RetryAfter)}{ByMessage}");

        _time.Advance(_tower.RetryAfter);
        await _tower.LookAsync(Ct);

        Said().ShouldEndWith("; it failed to start 2 times, so the node tries again only after a new release or once a card is closed" + ByMessage);
    }

    // An update that changes the brief: a fresh one takes the ended one's place, under the hold a resume of it would have had.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAnUpdateThatChangedTheBriefItSaysWhatTheNextLookDoes(bool weekSpent)
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        var next = new WatchtowerStreamTests.FakeLauncher();
        _tower = NewTower(next, pilot: "pilot-of-the-update");
        var resets = _time.GetUtcNow() + TimeSpan.FromDays(2);
        _state.PutUsage(new UsageRow
        {
            ReadAt = _time.GetUtcNow(),
            FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = _time.GetUtcNow() + TimeSpan.FromHours(2) },
            SevenDay = new UsageWindow { UsedPercent = weekSpent ? 100 : 50, ResetsAt = resets },
        });

        var said = ChatWords(_tower);
        await _tower.LookAsync(Ct);

        if (weekSpent)
        {
            said.ShouldEndWith($"; the node starts it at {At(resets)}{ByMessage}");
            next.Started.ShouldBeEmpty();
        }
        else
        {
            said.ShouldEndWith($"; the node starts it at its next look{ByMessage}");
            next.Started.ShouldHaveSingleItem().Arguments.ShouldContain("--session-id");
        }
    }

    [Fact]
    public async Task OneEndedWithNothingHoldingItIsDueAtTheNextLook()
    {
        await UpAsync();
        await CrashAsync();

        Said().ShouldEndWith("; the node starts it at its next look" + ByMessage);
    }

    [Fact]
    public async Task OneNeverStartedAndHeldByThePaceIsSaidToStartAtTheLatestAtTheReset()
    {
        var resets = _time.GetUtcNow() + TimeSpan.FromMinutes(70);
        _state.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 80, ResetsAt = resets } });
        _time.Advance(TimeSpan.FromMinutes(10));
        _state.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = 86, ResetsAt = resets } });

        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldBeEmpty();
        Said().ShouldBe($"the watchtower is not running; the node starts it at {At(resets)} at the latest{ByMessage}");
        _state.Cards().Single(c => c.Kind == Watchtower.Waits).Summary.ShouldBe($"The watchtower waits to start; the node starts it at {At(resets)} at the latest{ByMessage}.");
    }

    [Fact]
    public async Task WithNothingToWatchItSaysWhatHasToHappenFirst()
    {
        Quiet();

        await _tower.LookAsync(Ct);

        Said().ShouldBe("the watchtower is not running; there is nothing to watch, and the node starts it when there is (a flight, a job or a ring)" + ByMessage);
    }

    [Fact]
    public void ANodeThatKeepsNoneSaysSo()
    {
        var tower = NewTower(_launcher, _options with { Watchtower = false });

        tower.NotRunningWords().ShouldBe("this node keeps no watchtower (--no-watchtower)");
        ChatWords(tower).ShouldBe("the watchtower is not running; this node keeps no watchtower (--no-watchtower)");
        tower.Health().ShouldBeNull();
    }

    [Fact]
    public async Task AnEndByTheNodesOwnStopIsSaidInPlainWords()
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        var next = NewTower(new WatchtowerStreamTests.FakeLauncher());

        var chat = ChatWords(next);
        chat.ShouldBe($"the watchtower has not been running since {At(_time.GetUtcNow())} (pilot was updated or restarted); the node starts it at its next look{ByMessage}");
        RowWords(next).ShouldStartWith(chat + " · ");

        // Ended, not crashed: a tell still goes to its session.
        (await next.BringUpAsync(persons: false, "tests", Ct)).Target.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartIsSaidOnlyWhileOneIsUnderWay(bool resume)
    {
        if (resume)
        {
            await UpAsync();
            await CrashAsync();
        }
        string? meanwhile = null;
        _launcher.Starting = () => meanwhile = Said();

        await _tower.LookAsync(Ct);

        meanwhile.ShouldNotBeNull().ShouldStartWith("the watchtower is starting; it was not running");
        // Up: it runs, so there is nothing to say of a watchtower that does not.
        _tower.DownNow().ShouldBeNull();
        RowWords(_tower).ShouldStartWith("watchtower ");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartThatFailedIsNoLongerSaidToBeUnderWay(bool resume)
    {
        if (resume)
        {
            await UpAsync();
            await CrashAsync();
        }
        string? meanwhile = null;
        _launcher.Starting = () => meanwhile = Said();
        _launcher.Fail = new IOException("claude is not there");

        await _tower.LookAsync(Ct);

        meanwhile.ShouldNotBeNull().ShouldStartWith("the watchtower is starting");
        var after = Said();
        after.ShouldNotContain("is starting");
        after.ShouldEndWith($"; the node starts it at {At(_time.GetUtcNow() + _tower.RetryAfter)}{ByMessage}");
    }

    [Fact]
    public async Task ABackgroundOneIsStartingUntilTheListingShowsItOrItsTimeToShowUpIsOver()
    {
        var tower = NewTower(streams: null);

        await tower.LookAsync(Ct);

        _workers.Started.ShouldHaveSingleItem();
        Said(tower).ShouldBe("the watchtower is starting; it was not running");

        _time.Advance(tower.ShowUpGrace);

        Said(tower).ShouldBe($"the watchtower is not running; the node starts it at {At(_time.GetUtcNow() + tower.RetryAfter)}{ByMessage}");
    }

    [Fact]
    public async Task TheRowIsPublishedAgainWhenWhatIsSaidChanges()
    {
        var published = 0;
        _tower.DownChanged = () => published++;
        await UpAsync();
        var up = new NodeRow { Watchtower = _tower.Health() };
        await CrashAsync();
        _reboot.Set(_time.GetUtcNow());
        await _tower.LookAsync(Ct);
        var before = published;
        before.ShouldBeGreaterThan(0);

        await _tower.LookAsync(Ct);

        published.ShouldBe(before);
        var held = new NodeRow { Watchtower = _tower.Health() };
        NodeRow.Differs(up, held).ShouldBeTrue();
    }
}
