using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1884: which ancestors of a busy process name its work (<see cref="ProcessChain"/>). The command lines are the live ones read on DE1 on
/// 2026-12-15 and the shells a person leaves open. A fake table; nothing real is read.
/// </summary>
public sealed class ProcessChainTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);

    private sealed class Table : IProcessTable
    {
        public Dictionary<int, (int Parent, string Name, DateTimeOffset Start, string? Command)> Rows { get; } = [];

        public Table Add(int pid, int parent, string name, string? command = null, int startHours = 0)
        {
            Rows[pid] = (parent, name, T0.AddHours(startHours), command);
            return this;
        }

        public IReadOnlyList<ProcessEntry> Snapshot() => [.. Rows.Select(r => new ProcessEntry(r.Key, r.Value.Parent, r.Value.Name))];

        public DateTimeOffset? StartOf(int pid) => Rows.TryGetValue(pid, out var r) ? r.Start : null;

        public void Kill(int pid)
        {
        }

        public ProcessDetail? DetailsOf(int pid) => Rows.TryGetValue(pid, out var r) ? new ProcessDetail(r.Command, null) : null;

        public CardAncestor[] Walk(int pid, IReadOnlySet<int>? live = null, int self = -1)
        {
            var parents = Rows.ToDictionary(r => r.Key, r => r.Value.Parent);
            var names = Rows.ToDictionary(r => r.Key, r => r.Value.Name);
            return ProcessChain.Of(pid, Rows[pid].Start, parents, names, this, live ?? new HashSet<int>(), self);
        }
    }

    [Theory]
    [InlineData("pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\" -NoProfile -File D:/temp/tianwen-scratch/r24/chain.ps1", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh.exe -NoProfile -File C:/temp/e2/gpu-run.ps1 python x.py", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh -f run.ps1", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh -COMMAND \"python x.py\"", ProcessChain.Verdict.Counts)]
    [InlineData("powershell.exe", "powershell -ExecutionPolicy Bypass -File a.ps1", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh -EncodedCommand AAAA", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh -enc AAAA", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh run.ps1", ProcessChain.Verdict.Counts)]
    [InlineData("cmd.exe", "cmd.exe /c build.cmd", ProcessChain.Verdict.Counts)]
    [InlineData("bash", "bash -c \"python x.py\"", ProcessChain.Verdict.Counts)]
    [InlineData("bash", "bash run.sh --fast", ProcessChain.Verdict.Counts)]
    [InlineData("sh.exe", "sh -c ls", ProcessChain.Verdict.Counts)]
    [InlineData("python.exe", "python.exe driver.py", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\"", ProcessChain.Verdict.Stop)]
    [InlineData("pwsh.exe", null, ProcessChain.Verdict.Stop)]
    [InlineData("pwsh.exe", "pwsh -NoExit -Command Write-Host hi", ProcessChain.Verdict.Stop)]
    [InlineData("pwsh.exe", "pwsh -NoProfile -NoExit -File a.ps1", ProcessChain.Verdict.Stop)]
    [InlineData("pwsh.exe", "pwsh -NoProfile", ProcessChain.Verdict.Stop)]
    [InlineData("cmd.exe", "cmd.exe /k title x", ProcessChain.Verdict.Stop)]
    [InlineData("cmd.exe", "cmd.exe", ProcessChain.Verdict.Stop)]
    [InlineData("bash", "bash --login -i", ProcessChain.Verdict.Stop)]
    [InlineData("bash", "-bash", ProcessChain.Verdict.Stop)]
    [InlineData("WindowsTerminal.exe", "WindowsTerminal.exe", ProcessChain.Verdict.Stop)]
    [InlineData("conhost.exe", "conhost.exe 0x4", ProcessChain.Verdict.Stop)]
    [InlineData("sshd", "sshd: me", ProcessChain.Verdict.Stop)]
    [InlineData("systemd", "/sbin/init", ProcessChain.Verdict.Stop)]
    [InlineData("claude.exe", "claude.exe --resume a -n b", ProcessChain.Verdict.Stop)]
    [InlineData("claude.exe.old.99", null, ProcessChain.Verdict.Stop)]
    [InlineData("explorer.exe", "explorer.exe", ProcessChain.Verdict.Stop)]
    // What follows the script or the command is its own, not the shell's.
    [InlineData("pwsh.exe", "pwsh -File chain.ps1 -i 3", ProcessChain.Verdict.Counts)]
    [InlineData("pwsh.exe", "pwsh -File chain.ps1 -NoExit", ProcessChain.Verdict.Counts)]
    [InlineData("bash", "bash chain.sh -i", ProcessChain.Verdict.Counts)]
    [InlineData("cmd.exe", "cmd.exe /c build.cmd /k", ProcessChain.Verdict.Counts)]
    // An option's value is no script.
    [InlineData("pwsh.exe", "pwsh -ex Bypass -NoExit", ProcessChain.Verdict.Stop)]
    [InlineData("bash", "bash --rcfile my.rc -i", ProcessChain.Verdict.Stop)]
    [InlineData("bash", "bash --init-file shellIntegration.sh", ProcessChain.Verdict.Stop)]
    [InlineData("bash", "bash -euo pipefail chain.sh", ProcessChain.Verdict.Counts)]
    // An unquoted program path with spaces is the program, not a script.
    [InlineData("pwsh.exe", "C:\\Program Files\\PowerShell\\7\\pwsh.exe", ProcessChain.Verdict.Stop)]
    [InlineData("pwsh.exe", "C:\\Program Files\\PowerShell\\7\\pwsh.exe -NoExit", ProcessChain.Verdict.Stop)]
    [InlineData("pwsh.exe", "C:\\Program Files\\PowerShell\\7\\pwsh.exe -NoProfile -File chain.ps1", ProcessChain.Verdict.Counts)]
    [InlineData("bash.exe", "C:\\Program Files\\Git\\bin\\bash.exe --login", ProcessChain.Verdict.Stop)]
    [InlineData("python.exe", "C:\\Program Files\\Python\\python.exe", ProcessChain.Verdict.Skip)]
    [InlineData("python.exe", "python.exe", ProcessChain.Verdict.Skip)]
    [InlineData("python.exe", null, ProcessChain.Verdict.Skip)]
    public void WhatCountsAsNamingTheWork(string name, string? commandLine, ProcessChain.Verdict expected) =>
        ProcessChain.Judge(name, commandLine).ShouldBe(expected);

    [Theory]
    [InlineData("pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\"", true)]
    [InlineData("pwsh.exe", "pwsh -NoLogo -NoExit -WorkingDirectory C:\\w", true)]
    [InlineData("cmd.exe", "cmd.exe /k", true)]
    [InlineData("bash.exe", "\"C:\\Program Files\\Git\\usr\\bin\\bash.exe\" --login -i", true)]
    [InlineData("bash", "-bash", true)]
    [InlineData("zsh", "zsh -il", true)]
    [InlineData("bash", "bash --init-file shellIntegration.sh", true)]
    [InlineData("pwsh.exe", "pwsh -NoExit -Command gh auth login", false)]
    [InlineData("pwsh.exe", "pwsh -NoExit -File a.ps1", false)]
    [InlineData("cmd.exe", "cmd.exe /d /k pilot status", false)]
    [InlineData("cmd.exe", "cmd.exe /c pilot status", false)]
    [InlineData("bash", "bash -ic \"pilot status\"", false)]
    [InlineData("bash", "bash -i chain.sh", false)]
    [InlineData("bash", null, false)]
    [InlineData("python.exe", "python.exe", false)]
    public void AShellIsTypedInWhenItWasGivenNothingToRunWhetherOrNotItStaysOpen(string name, string? commandLine, bool expected) =>
        ProcessChain.IsOpenShell(name, commandLine).ShouldBe(expected);

    [Fact]
    public void TheLiveChainGivesItsRunnersNearestFirstAndStopsAtTheTerminal()
    {
        var table = new Table()
            .Add(100, 1, "WindowsTerminal.exe", "WindowsTerminal.exe")
            .Add(17920, 100, "pwsh.exe", "pwsh -NoProfile -File D:/temp/tianwen-scratch/r24/chain.ps1", 1)
            .Add(83072, 17920, "pwsh.exe", "pwsh -NoProfile -File C:/temp/e2/gpu-run.ps1 python x", 2)
            .Add(132952, 83072, "python.exe", "python.exe x", 3);

        table.Walk(132952).Select(a => a.Pid).ShouldBe([83072, 17920]);
    }

    [Fact]
    public void AnAncestorThatStartedAfterItsChildIsAReusedPidAndEndsTheWalk()
    {
        var table = new Table()
            .Add(17920, 1, "pwsh.exe", "pwsh -File chain.ps1", 5)
            .Add(83072, 17920, "pwsh.exe", "pwsh -File gpu-run.ps1", 2)
            .Add(132952, 83072, "python.exe", "python.exe x", 3);

        table.Walk(132952).Select(a => a.Pid).ShouldBe([83072]);
    }

    [Fact]
    public void AMissingAncestorEndsTheWalk()
    {
        var table = new Table()
            .Add(83072, 65292, "pwsh.exe", "pwsh -File gpu-run.ps1", 2)
            .Add(132952, 83072, "python.exe", "python.exe x", 3);

        table.Walk(132952).Select(a => a.Pid).ShouldBe([83072]);
    }

    [Fact]
    public void AClaudeSessionTheNodeAndATerminalEndTheWalkAndAScriptRunnerAboveThemIsNotCounted()
    {
        foreach (var (name, command, pid) in new[] { ("claude.exe", "claude.exe --resume a", 300), ("dotnet.exe", "dotnet node.dll", 301), ("mintty.exe", "mintty", 302), ("tool.exe", "tool.exe run", 303) })
        {
            var table = new Table()
                .Add(50, 1, "pwsh.exe", "pwsh -File chain.ps1")
                .Add(pid, 50, name, command, 1)
                .Add(60, pid, "pwsh.exe", "pwsh -File gpu-run.ps1", 2)
                .Add(70, 60, "python.exe", "python.exe x", 3);

            var counted = table.Walk(70, live: pid == 303 ? new HashSet<int> { 303 } : null, self: pid == 301 ? 301 : -1).Select(a => a.Pid).ToList();

            counted.ShouldBe([60], name);
        }
    }

    [Fact]
    public void AnInteractiveShellEndsTheWalkAndAProgramWithNoArgumentIsSkipped()
    {
        var table = new Table()
            .Add(40, 1, "pwsh.exe", "pwsh -File chain.ps1")
            .Add(41, 40, "pwsh.exe", "\"C:\\Program Files\\PowerShell\\7\\pwsh.exe\"", 1)
            .Add(42, 41, "pwsh.exe", "pwsh -File gpu-run.ps1", 2)
            .Add(43, 42, "python.exe", "python.exe x", 3);
        table.Walk(43).Select(a => a.Pid).ShouldBe([42]);

        var skipped = new Table()
            .Add(40, 1, "pwsh.exe", "pwsh -File chain.ps1")
            .Add(41, 40, "launcher.exe", null, 1)
            .Add(42, 41, "python.exe", "python.exe x", 2);
        skipped.Walk(42).Select(a => a.Pid).ShouldBe([40]);
    }

    [Fact]
    public void AWalkNeverFollowsALoopOrMoreThanTheHopBound()
    {
        var table = new Table().Add(10, 11, "a.exe", "a x").Add(11, 10, "b.exe", "b x");
        table.Walk(10).Select(a => a.Pid).ShouldBe([11]);

        var deep = new Table();
        for (var pid = 10; pid < 10 + ProcessChain.MaxHops + 20; pid++)
        {
            deep.Add(pid, pid + 1, "tool.exe", "tool run", 0);
        }
        deep.Add(10 + ProcessChain.MaxHops + 20, 1, "tool.exe", "tool run", 0);
        deep.Walk(10).Length.ShouldBe(ProcessChain.MaxHops);
    }
}
