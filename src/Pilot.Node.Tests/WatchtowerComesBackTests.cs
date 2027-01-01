using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A stream watchtower that ended with nobody asking (an update or a restart of the node, a crash) is up again at the next look, whatever
/// the pace of the 5-hour window (#2301). Only a limit the account has really reached, or a reboot that was asked for, holds it. Over the
/// fakes of <see cref="WatchtowerStreamTests"/> and a fake clock.
/// </summary>
public sealed class WatchtowerComesBackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 3, 9, 0, 0, TimeSpan.Zero);

    private const string Result = """{"type":"result","subtype":"success","is_error":false,"duration_ms":900,"session_id":"x"}""";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-wtback-" + Guid.NewGuid().ToString("N"));
    private readonly NodeOptions _options;
    private readonly WatchtowerStreamTests.FakeLauncher _launcher = new();
    private readonly SessionLedger _ledger;
    private readonly TempProfile _profile = new();
    private readonly FakeClaudeAgents _agents = new();
    private readonly SessionMessenger _messenger;
    private readonly Watchtower _tower;
    private readonly RebootHold _reboot = new();
    private StartGate _gate;

    public WatchtowerComesBackTests()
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

    private Watchtower NewTower(WatchtowerStreamTests.FakeLauncher launcher, string pilot = "pilot") => new(_state, new FakeWorkers(), Run, _options, _time)
    {
        Pilot = pilot,
        AllowedTools = ClaudePermissions.SessionRules("/bin/pilot.exe"),
        Streams = launcher,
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

    private SessionRow Row() => _tower.Current().ShouldNotBeNull();

    private CardRow[] Waits() => [.. _state.Cards().Where(c => c.Kind == Watchtower.Waits)];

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

    // A look that starts it and the first reply that leaves it idle, then a while of service, so that an end is no "ended at once".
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
        await Until(() => Row().State == SessionState.Failed, "the exit to show on its row");
    }

    private void Quiet()
    {
        _state.PutLeg(new LegRow { Flight = "TIA9", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        _state.PutFlight(_state.Flights().Single() with { State = FlightState.Landed, LandedAt = _time.GetUtcNow() });
    }

    private void Usage(double fiveHour, DateTimeOffset resets, UsageWindow? week = null) =>
        _state.PutUsage(new UsageRow { ReadAt = _time.GetUtcNow(), FiveHour = new UsageWindow { UsedPercent = fiveHour, ResetsAt = resets }, SevenDay = week });

    /// <summary>Why the gate holds a fresh start, none of it a limit the account has reached.</summary>
    public enum Pace { Projection, Blind, StartLimit, Week, Outage }

    // Puts the gate in a hold of that kind now, and shows that a start asked the ordinary way would wait.
    private void Hold(Pace pace)
    {
        var now = _time.GetUtcNow();
        double? margin = null;
        switch (pace)
        {
            case Pace.Projection:
                var resets = now + TimeSpan.FromMinutes(70);
                Usage(80, resets);
                _time.Advance(TimeSpan.FromMinutes(10));
                Usage(86, resets);
                _gate.Check(90).ShouldNotBeNull().Projected.ShouldBeTrue();
                break;
            case Pace.Blind:
                _gate = new StartGate(_state, _time) { Reboot = _reboot, StartedAt = now };
                _tower.Gate = _gate;
                Usage(70, now + TimeSpan.FromHours(2));
                _gate.Check(90).ShouldNotBeNull().Blind.ShouldBeTrue();
                break;
            case Pace.StartLimit:
                Usage(95, now + TimeSpan.FromHours(2));
                break;
            case Pace.Week:
                margin = 5;
                Usage(10, now + TimeSpan.FromHours(2), new UsageWindow { UsedPercent = 99, ResetsAt = now + TimeSpan.FromDays(6) });
                break;
            case Pace.Outage:
                _gate.Outage = new TurnOutage(_state);
                _gate.Outage.AccountChanged(now);
                _time.Advance(TurnOutage.ProbeEvery + TimeSpan.FromMinutes(1));
                break;
        }
        _gate.WouldHold(90, margin).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(Pace.Projection)]
    [InlineData(Pace.Blind)]
    [InlineData(Pace.StartLimit)]
    [InlineData(Pace.Week)]
    [InlineData(Pace.Outage)]
    public async Task ACrashedOneIsResumedAtTheNextLookWhateverThePaceHolds(Pace pace)
    {
        await UpAsync();
        await CrashAsync();
        Hold(pace);

        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
        _launcher.SessionOf(1).ShouldBe(_launcher.SessionOf(0));
        _launcher.Process(1).Said.ShouldBeEmpty();
        Waits().ShouldBeEmpty();
        if (pace == Pace.Outage)
        {
            // No probe of the outage went on it.
            _gate.CheckOutage("another start").ShouldBeNull();
        }
    }

    [Theory]
    [InlineData(Pace.Projection)]
    [InlineData(Pace.Blind)]
    [InlineData(Pace.StartLimit)]
    [InlineData(Pace.Week)]
    [InlineData(Pace.Outage)]
    public async Task OneTheNodesOwnStopEndedIsResumedByTheNextNodeWhateverThePaceHolds(Pace pace)
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        Hold(pace);
        var launcher = new WatchtowerStreamTests.FakeLauncher();

        await NewTower(launcher).LookAsync(Ct);

        launcher.Started.ShouldHaveSingleItem().Arguments.ShouldContain("--resume");
        launcher.SessionOf(0).ShouldBe(_launcher.SessionOf(0));
        launcher.Process(0).Said.ShouldBeEmpty();
        Waits().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOpenAccountLimitHoldsItWithOneLineNamingTheTimeAndTheFirstLookAfterItResumesIt()
    {
        await UpAsync();
        await CrashAsync();
        var until = _time.GetUtcNow() + TimeSpan.FromHours(2);
        _gate.Outage = new TurnOutage(_state);
        _gate.Outage.OpenLimit(until, "test", _time.GetUtcNow());

        await _tower.LookAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldHaveSingleItem();
        var wait = Waits().ShouldHaveSingleItem();
        wait.Bin.ShouldBe(CardBin.Handled);
        wait.Title.ShouldContain(until.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture));

        _time.Advance(TimeSpan.FromHours(2));
        // The node's look at the sessions is what closes a limit at its reset.
        _gate.Outage.Look(_state.Sessions(), _time.GetUtcNow());
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWindowReadAtAHundredPercentHoldsItUntilItsReset(bool week)
    {
        await UpAsync();
        await CrashAsync();
        var now = _time.GetUtcNow();
        var resets = now + TimeSpan.FromHours(2);
        if (week)
        {
            Usage(10, now + TimeSpan.FromHours(1), new UsageWindow { UsedPercent = 100, ResetsAt = resets });
        }
        else
        {
            Usage(100, resets);
        }

        await _tower.LookAsync(Ct);
        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldHaveSingleItem();
        var wait = Waits().ShouldHaveSingleItem();
        wait.Title.ShouldContain($"{(week ? "7-day" : "5-hour")} window is spent to 100 %");
        wait.Title.ShouldContain(resets.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture));

        _time.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
    }

    [Fact]
    public async Task AStandingRebootRequestHoldsIt()
    {
        await UpAsync();
        await CrashAsync();
        _reboot.Set(_time.GetUtcNow());

        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldHaveSingleItem();

        _reboot.Set(null);
        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ACrashedOneIsResumedWithNothingToWatch()
    {
        await UpAsync();
        Quiet();
        await CrashAsync();

        await _tower.LookAsync(Ct);

        _launcher.Started.Count.ShouldBe(2);
        _launcher.Started[1].Arguments.ShouldContain("--resume");
    }

    [Fact]
    public async Task OneWhoseBriefAnUpdateChangedStartsFreshAtThatLookUnderTheSameHold()
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        var launcher = new WatchtowerStreamTests.FakeLauncher();
        var next = NewTower(launcher, "pilot --changed");
        Hold(Pace.StartLimit);

        await next.LookAsync(Ct);

        launcher.Started.ShouldHaveSingleItem().Arguments.ShouldContain("--session-id");
        launcher.Process(0).Said.ShouldHaveSingleItem();
        Waits().ShouldBeEmpty();
    }

    [Fact]
    public async Task OneWhoseBriefChangedWaitsForAWindowReadAtAHundredPercent()
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        var launcher = new WatchtowerStreamTests.FakeLauncher();
        var next = NewTower(launcher, "pilot --changed");
        Usage(100, _time.GetUtcNow() + TimeSpan.FromHours(2));

        await next.LookAsync(Ct);

        launcher.Started.ShouldBeEmpty();
        Waits().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OneWhoseBriefChangedIsNotStartedFreshWithNothingToWatch()
    {
        await UpAsync();
        await _tower.StopAsync(Ct);
        Quiet();
        var launcher = new WatchtowerStreamTests.FakeLauncher();

        await NewTower(launcher, "pilot --changed").LookAsync(Ct);

        launcher.Started.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFirstWatchtowerStillWaitsForTheWholeGate()
    {
        Hold(Pace.StartLimit);

        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldBeEmpty();
        Waits().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task OneEndedOnPurposeStillWaitsForTheWholeGate()
    {
        await UpAsync();
        var ended = await _messenger.EndAsync(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(Row().Id), Args = ["done with it"], Who = "gui" }, Ct);
        ended.Ok.ShouldBeTrue(ended.Error);
        Hold(Pace.StartLimit);

        await _tower.LookAsync(Ct);

        _launcher.Started.ShouldHaveSingleItem();
        Waits().ShouldHaveSingleItem();
    }
}
