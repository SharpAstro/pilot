using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A Windows shutdown, restart or logoff as the node's exit reason (#1765), heard through a hidden window; no child process, no spin.</summary>
public sealed class SessionEndWatcherTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    private static readonly nint Logoff = unchecked((nint)0x80000000u);
    private const nint Critical = 0x40000000;
    private const nint CloseApp = 1;

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly Clock _clock = new(T0);

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private NodeRunFacts Facts(int pid, DateTimeOffset at) => new(pid, at, "2.1.1", "pid 7 pwsh", "arguments: --lan", null);

    [Fact]
    public void TheEndSessionFlagsBecomeReasonText()
    {
        SessionEndWatcher.ReasonFor(0).ShouldBe("windows session end: shutdown or restart (flags 0x00000000)");
        SessionEndWatcher.ReasonFor(Critical | CloseApp).ShouldBe("windows session end: app close by the Restart Manager (flags 0x40000001: ENDSESSION_CLOSEAPP, ENDSESSION_CRITICAL)");
        SessionEndWatcher.ReasonFor(Logoff).ShouldBe("windows session end: logoff (flags 0x80000000: ENDSESSION_LOGOFF)");
    }

    [Fact]
    public void ASessionEndReasonRingsOnTheNextStartButAPlainStopDoesNot()
    {
        NodeExitRecord.RingsOnNextStart(SessionEndWatcher.ReasonFor(0)).ShouldBeTrue();
        NodeExitRecord.RingsOnNextStart(SessionEndWatcher.ReasonFor(Logoff)).ShouldBeTrue();
        NodeExitRecord.RingsOnNextStart("signal CTRL_C (SIGINT)").ShouldBeFalse();
        NodeExitRecord.RingsOnNextStart("stop").ShouldBeFalse();
    }

    [Fact]
    public void AShutdownRecordFollowedByABootIsAMachineRestartMeasuredFromItsEndedAt()
    {
        var first = new NodeExitRecord(_data, _clock);
        first.Begin(Facts(100, T0), null);
        // The last log line is well before the shutdown; the record's own time is the one the machine down is measured from.
        _clock.Now = T0.AddMinutes(30);
        first.Planned(SessionEndWatcher.ReasonFor(0));
        var boot = T0.AddMinutes(35);
        _clock.Now = boot.AddMinutes(1);
        var second = new NodeExitRecord(_data, _clock) { Machine = _ => new MachineRestart(boot) };
        var state = new NodeState(new InMemoryJournal(), _clock);

        var end = second.Begin(Facts(200, _clock.Now), null).ShouldNotBeNull();
        second.RaiseCards(state, _ => { });

        end.IsMachineRestart.ShouldBeTrue();
        end.MachineDown.ShouldBe(TimeSpan.FromMinutes(5));
        end.NodeWait.ShouldBe(TimeSpan.FromMinutes(1));
        state.Cards(openOnly: true).ShouldHaveSingleItem().Kind.ShouldBe(NodeLifecycleLog.MachineRestartKind);
    }

    [Theory]
    [InlineData("2026-12-04-start-menu.xml", "2026-12-03T21:00:00Z", "2026-12-03T21:06:06Z", "2026-12-03T21:08:35.800Z", "2026-12-03T21:06:00.5319211Z")]
    [InlineData("2026-12-11-power-button.xml", "2026-12-11T03:13:39Z", "2026-12-11T03:22:19Z", "2026-12-11T03:25:40Z", "2026-12-11T03:22:16Z")]
    public void ASessionEndAfterThe1074StillNamesWhoRestartedTheMachineFromTheRealEventLogRead(string file, string lastLine, string endedAt, string nodeStart, string shutdown)
    {
        static DateTimeOffset Utc(string v) => DateTimeOffset.Parse(v, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal);
        var xml = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MachineRestarts", file));
        var clock = new Clock(Utc(lastLine).AddMinutes(-5));
        var first = new NodeExitRecord(_data, clock);
        first.Begin(Facts(100, clock.Now), null);
        var log = Path.Combine(_data, "node.log");
        // Windows logs the 1074 when the shutdown starts; WM_ENDSESSION, and so EndedAt, comes after it and before the 109. The watcher logs its own
        // line at WM_ENDSESSION, just before it sets EndedAt, so the last log line is after the 1074, as on the live node.
        File.WriteAllLines(log, [
            $"{Utc(lastLine).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} timing: last line",
            $"{Utc(endedAt).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} pilot-node: {SessionEndWatcher.ReasonFor(0)}",
        ]);
        clock.Now = Utc(endedAt);
        first.Planned(SessionEndWatcher.ReasonFor(0));
        clock.Now = Utc(nodeStart);
        // The real "after" goes through the parser, as MachineBoot.Read does, so a read starting at EndedAt would drop the 1074.
        var second = new NodeExitRecord(_data, clock) { Machine = after => MachineRestarts.Parse(xml, after, clock.Now) };
        var state = new NodeState(new InMemoryJournal(), clock);

        var end = second.Begin(Facts(200, clock.Now), log).ShouldNotBeNull();
        second.RaiseCards(state, _ => { });

        end.IsMachineRestart.ShouldBeTrue();
        end.Restart.ShouldNotBeNull().ShutdownAt.ShouldNotBeNull().ShouldBe(Utc(shutdown), TimeSpan.FromSeconds(1));
        end.Restart.By.ShouldNotBeNull();
        end.Handled.ShouldBeTrue();
        state.Cards().ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Handled);
    }

    [Fact]
    public void ALogoffRecordWithNoBootAfterGivesTheNodeDownCardNamingTheLogoff()
    {
        var first = new NodeExitRecord(_data, _clock);
        first.Begin(Facts(100, T0), null);
        _clock.Now = T0.AddMinutes(10);
        first.Planned(SessionEndWatcher.ReasonFor(Logoff));
        _clock.Now = T0.AddMinutes(12);
        var second = new NodeExitRecord(_data, _clock) { Machine = _ => new MachineRestart(T0.AddHours(-5)) };
        var state = new NodeState(new InMemoryJournal(), _clock);

        var end = second.Begin(Facts(200, _clock.Now), null).ShouldNotBeNull();
        second.RaiseCards(state, _ => { });

        end.IsMachineRestart.ShouldBeFalse();
        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(NodeLifecycleLog.DownKind);
        card.Detail.ShouldNotBeNull().ShouldContain("was ended by windows session end: logoff");
        card.Detail.ShouldNotContain("Nothing in the log");
    }

    [Fact]
    public void TheHiddenWindowWritesTheReasonAndItsDisposeEndsTheThread()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the session-end window is Windows only");
        var record = new NodeExitRecord(_data, _clock);
        record.Begin(Facts(100, T0), null);
        var said = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var watcher = SessionEndWatcher.Start(said.Enqueue, record);
        Assert.SkipWhen(watcher is null, "this session has no desktop to create a window on: " + string.Join("; ", said));
        var window = watcher.ShouldNotBeNull().Window;
        window.ShouldNotBe(0);

        SendMessageW(window, 0x0011, 0, 0).ShouldBe(1);
        record.Read().ShouldNotBeNull().ExitReason.ShouldBeNull();
        SendMessageW(window, 0x0016, 0, 0);
        record.Read().ShouldNotBeNull().ExitReason.ShouldBeNull();
        SendMessageW(window, 0x0016, 1, Logoff);

        record.Read().ShouldNotBeNull().ExitReason.ShouldBe(SessionEndWatcher.ReasonFor(Logoff));
        said.ShouldContain(l => l.Contains("windows session end: logoff"));
        var thread = watcher.Thread.ShouldNotBeNull();
        watcher.Dispose();
        thread.Join(TimeSpan.FromSeconds(10)).ShouldBeTrue();
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint wParam, nint lParam);
}
