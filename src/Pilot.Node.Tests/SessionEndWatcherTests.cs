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
        SessionEndWatcher.ReasonFor(Critical | CloseApp).ShouldBe("windows session end: shutdown or restart (flags 0x40000001: ENDSESSION_CLOSEAPP, ENDSESSION_CRITICAL)");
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
        var window = watcher!.Window;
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
