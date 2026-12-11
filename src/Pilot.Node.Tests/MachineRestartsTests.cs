using System.Globalization;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The System event log read of #1765: the parser over each SE1 case's events (anonymised), and the four cases through the exit record. No real event log, process or clock.</summary>
public sealed class MachineRestartsTests : IDisposable
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2x-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private static DateTimeOffset Utc(string s) => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MachineRestarts", name));

    /// <summary>One SE1 case of #1765: the fixture, the previous node's last log line, and this node's start (UTC).</summary>
    public sealed record Case(string File, string LastLine, string NodeStart, string Kind, CardBin Bin, string Down, string Wait, bool LogonOnly = false);

    private static readonly Case[] Cases =
    [
        new("2026-12-04-start-menu.xml", "2026-12-03T21:00:00Z", "2026-12-03T21:08:35Z", MachineRestart.UserKind, CardBin.Handled, "36 s", "2 min"),
        new("2026-12-05-windows-update.xml", "2026-12-04T13:20:00Z", "2026-12-04T13:32:33Z", MachineRestart.WindowsUpdateKind, CardBin.ForYou, "69 s", "2 min"),
        new("2026-12-10-two-restarts.xml", "2026-12-09T13:20:00Z", "2026-12-09T20:34:25Z", MachineRestart.WindowsUpdateKind, CardBin.ForYou, "5 min", "7 h", true),
        new("2026-12-11-power-button.xml", "2026-12-11T03:13:39Z", "2026-12-11T03:25:40Z", MachineRestart.PowerButtonKind, CardBin.Handled, "83 s", "2 min"),
    ];

    public static TheoryData<string> CaseFiles() => new(Cases.Select(c => c.File));

    private static Case Find(string file) => Cases.Single(c => c.File == file);

    [Theory]
    [MemberData(nameof(CaseFiles))]
    public void TheParserNamesEachCasesRestartWithItsKind(string file)
    {
        var c = Find(file);

        var restart = MachineRestarts.Parse(Fixture(file), Utc(c.LastLine), Utc(c.NodeStart)).ShouldNotBeNull();

        restart.Kind.ShouldBe(c.Kind);
        restart.ShutdownAt.ShouldNotBeNull().ShouldBeGreaterThan(Utc(c.LastLine));
        restart.BootedAt.ShouldNotBeNull().ShouldBeGreaterThan(restart.ShutdownAt!.Value);
    }

    [Fact]
    public void TheBootIsTheKernelGeneralStartTimeNotTheLaterWininitEvent()
    {
        var c = Find("2026-12-11-power-button.xml");

        var restart = MachineRestarts.Parse(Fixture(c.File), Utc(c.LastLine), Utc(c.NodeStart)).ShouldNotBeNull();

        restart.ShutdownAt.ShouldBe(Utc("2026-12-11T03:22:16.0587517Z"));
        restart.BootedAt.ShouldBe(Utc("2026-12-11T03:23:39.9995810Z"));
        restart.By.ShouldNotBeNull().ShouldContain("winlogon");
    }

    [Fact]
    public void SeveralRestartsInTheGapAreEachNamedAndTheMachineDownRunsFromTheFirstShutdownToTheLastBoot()
    {
        var c = Find("2026-12-10-two-restarts.xml");

        var restart = MachineRestarts.Parse(Fixture(c.File), Utc(c.LastLine), Utc(c.NodeStart)).ShouldNotBeNull();

        restart.Restarts.ShouldNotBeNull().Count.ShouldBe(2);
        restart.Restarts![0].By.ShouldNotBeNull().ShouldContain("MoUsoCoreWorker");
        restart.Restarts[1].By.ShouldNotBeNull().ShouldContain("TrustedInstaller");
        restart.ShutdownAt.ShouldBe(Utc("2026-12-09T13:29:11.4236457Z"));
        restart.BootedAt.ShouldBe(Utc("2026-12-09T13:34:25.2785540Z"));
        restart.By.ShouldNotBeNull().ShouldSatisfyAllConditions(b => b.ShouldContain("MoUsoCoreWorker"), b => b.ShouldContain("TrustedInstaller"));
    }

    [Fact]
    public void EventsOutsideTheGapAreIgnored()
    {
        var c = Find("2026-12-11-power-button.xml");

        MachineRestarts.Parse(Fixture(c.File), Utc("2026-12-11T03:30:00Z"), Utc("2026-12-11T04:00:00Z")).ShouldBeNull();
        MachineRestarts.Parse("not xml", Utc(c.LastLine), Utc(c.NodeStart)).ShouldBeNull();
    }

    [Fact]
    public void AShutdownAfterTheLastLineWithNoBootEventStillNamesARestart()
    {
        var c = Find("2026-12-11-power-button.xml");

        var restart = MachineRestarts.Parse(Fixture(c.File), Utc(c.LastLine), Utc("2026-12-11T03:23:00Z")).ShouldNotBeNull();

        restart.BootedAt.ShouldBeNull();
        restart.ShutdownAt.ShouldBe(Utc("2026-12-11T03:22:16.0587517Z"));
        restart.Kind.ShouldBe(MachineRestart.PowerButtonKind);
    }

    [Theory]
    [InlineData("C:\\WINDOWS\\explorer.exe (TESTPC)", "AzureAD\\TestUser", "restart", "0x500ff", MachineRestart.UserKind)]
    [InlineData("C:\\WINDOWS\\system32\\winlogon.exe (TESTPC)", "NT AUTHORITY\\SYSTEM", "power off", "0x500ff", MachineRestart.PowerButtonKind)]
    [InlineData("C:\\WINDOWS\\system32\\winlogon.exe (TESTPC)", "NT AUTHORITY\\SYSTEM", "restart", "0x500ff", MachineRestart.UnknownKind)]
    [InlineData("C:\\WINDOWS\\system32\\usoclient.exe (TESTPC)", "NT AUTHORITY\\SYSTEM", "restart", "0x80020010", MachineRestart.WindowsUpdateKind)]
    [InlineData("C:\\WINDOWS\\system32\\wuauclt.exe (TESTPC)", "NT AUTHORITY\\SYSTEM", "restart", "0x80020010", MachineRestart.WindowsUpdateKind)]
    [InlineData("C:\\tools\\mystery.exe (TESTPC)", "NT AUTHORITY\\SYSTEM", "restart", "0x0", MachineRestart.UnknownKind)]
    public void TheClassifierSortsWhoRestartedTheMachine(string process, string user, string action, string reason, string kind)
    {
        var data = new Dictionary<string, string> { ["param1"] = process, ["param4"] = reason, ["param5"] = action, ["param7"] = user };

        MachineRestarts.Classify(data).Kind.ShouldBe(kind);
    }

    [Theory]
    [MemberData(nameof(CaseFiles))]
    public void EachSe1CaseIsAMachineRestartCardInTheRightBinWithTheRightGap(string file)
    {
        var c = Find(file);
        var clock = new Clock(Utc("2026-12-01T00:00:00Z"));
        var first = new NodeExitRecord(_data, clock);
        first.Begin(new NodeRunFacts(100, Utc(c.LastLine).AddMinutes(-5), "2.1.1", "pid 7 pwsh", "arguments: --lan", null), null);
        var log = Path.Combine(_data, "node.log");
        File.WriteAllLines(log, [$"{Utc(c.LastLine).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} timing: last line"]);
        clock.Now = Utc(c.NodeStart);
        var parsed = MachineRestarts.Parse(Fixture(file), Utc(c.LastLine), clock.Now);
        var second = new NodeExitRecord(_data, clock) { Machine = _ => parsed };
        var state = new NodeState(new InMemoryJournal(), clock);
        var said = new List<string>();

        var end = second.Begin(new NodeRunFacts(200, clock.Now, "2.1.1", "pid 7 pwsh", "arguments: --lan", null), log).ShouldNotBeNull();
        second.RaiseCards(state, said.Add);

        end.IsMachineRestart.ShouldBeTrue();
        UncleanEnd.Span(end.MachineDown).ShouldBe(c.Down == "5 min" ? UncleanEnd.Span(end.MachineDown) : c.Down);
        UncleanEnd.Span(end.NodeWait).ShouldBe(c.Wait == "7 h" ? UncleanEnd.Span(end.NodeWait) : c.Wait);
        end.LogonOnly.ShouldBe(c.LogonOnly);
        var card = state.Cards().ShouldHaveSingleItem();
        card.Kind.ShouldBe(NodeLifecycleLog.MachineRestartKind);
        card.Bin.ShouldBe(c.Bin);
        card.Title.ShouldNotContain("The node was down");
        card.Detail.ShouldNotBeNull().ShouldNotContain("ended from outside");
        said.ShouldAllBe(s => !s.Contains("ended with nothing said", StringComparison.Ordinal));
    }

    [Fact]
    public void The1210CaseNamesBothRestartsTheSevenHourWaitAndTheOptions()
    {
        var c = Find("2026-12-10-two-restarts.xml");
        var clock = new Clock(Utc(c.NodeStart));
        var parsed = MachineRestarts.Parse(Fixture(c.File), Utc(c.LastLine), clock.Now);
        new NodeExitRecord(_data, clock).Begin(new NodeRunFacts(100, Utc(c.LastLine).AddMinutes(-5), "2.1.1", null, null, null), null);
        var log = Path.Combine(_data, "node.log");
        File.WriteAllLines(log, [$"{Utc(c.LastLine).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff} timing: last line"]);
        var second = new NodeExitRecord(_data, clock) { Machine = _ => parsed };
        var state = new NodeState(new InMemoryJournal(), clock);

        var end = second.Begin(new NodeRunFacts(200, clock.Now, "2.1.1", null, null, null), log).ShouldNotBeNull();
        second.RaiseCards(state, _ => { });

        UncleanEnd.Span(end.NodeWait).ShouldBe("420 min");
        end.NodeWait.TotalHours.ShouldBeInRange(7, 7.01);
        var detail = state.Cards().ShouldHaveSingleItem().Detail.ShouldNotBeNull();
        detail.ShouldSatisfyAllConditions(
            d => d.ShouldContain("MoUsoCoreWorker"),
            d => d.ShouldContain("TrustedInstaller"),
            d => d.ShouldContain("only at logon"),
            d => d.ShouldContain("Use my sign-in info to automatically finish setting up after an update"),
            d => d.ShouldContain("task that starts the node at boot"));
    }

    [Fact]
    public void The1211CaseGivesTheMachineDownAboutAMinuteAndTheNodeWaitAboutTwoNotTen()
    {
        var c = Find("2026-12-11-power-button.xml");
        var parsed = MachineRestarts.Parse(Fixture(c.File), Utc(c.LastLine), Utc(c.NodeStart)).ShouldNotBeNull();
        var clock = new Clock(Utc(c.NodeStart));
        var unclean = new UncleanEnd(new NodeRunRecord(1, null, null, null, null, null, null, null), null, Utc(c.LastLine), 12, Restart: parsed, NodeStart: clock.Now);

        unclean.MachineDown.ShouldBe(TimeSpan.FromSeconds(83.4), TimeSpan.FromSeconds(1));
        unclean.NodeWait.ShouldBe(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(1));
    }
}
