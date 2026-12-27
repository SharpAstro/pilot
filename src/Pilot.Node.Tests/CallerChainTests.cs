using Microsoft.AspNetCore.Http;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Who is at the other end of the node's socket (<see cref="CallerChain"/>), told by the calling process and what stands above it. The chains are the ones read on a Windows machine on 2026-12-26 for a shell in
/// Windows Terminal and for Claude Code's Bash and PowerShell tools, and those of a Linux one. A made-up table; nothing real is read.
/// </summary>
public sealed class CallerChainTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);

    private const int Caller = 100;
    private const int Node = 7;
    private const string Bash = """
        "C:\Program Files\Git\bin\..\usr\bin\bash.exe"
        """;
    private const string ToolShell = Bash + """
         -c "source /c/Users/me/.claude/shell-snapshots/snapshot-bash-x.sh 2>/dev/null || true && eval 'pilot answer c1 1'"
        """;

    private static readonly (string, string?) Pilot = ("pilot.exe", "pilot answer c1 1");
    private static readonly (string, string?) Terminal = ("WindowsTerminal.exe", "WindowsTerminal.exe");
    private static readonly (string, string?) Desktop = ("explorer.exe", @"C:\WINDOWS\Explorer.EXE");
    private static readonly (string, string?) OpenPwsh = ("pwsh.exe", """
        "C:\Program Files\PowerShell\7\pwsh.exe"
        """);

    /// <summary>The caller and what stands above it, nearest first, each started a minute before the one below it. The parent of the last one has ended.</summary>
    private static FakeProcessTable Chain(params (string Name, string? Line)[] upwards)
    {
        var table = new FakeProcessTable();
        for (var i = 0; i < upwards.Length; i++)
        {
            table.Add(Caller + i, Caller + i + 1, upwards[i].Name, T0.AddMinutes(-i), upwards[i].Line);
        }
        return table;
    }

    private static CallerChain On(FakeProcessTable table, int? peer = Caller, (int, string)[]? sessions = null, JobRow[]? jobs = null) => new(table)
    {
        PeerOf = _ => peer, Self = Node, CanLook = true, Sessions = () => sessions ?? [], Jobs = () => jobs ?? [],
    };

    private static SeenAssistant? Look(FakeProcessTable table, int? peer = Caller, (int, string)[]? sessions = null, JobRow[]? jobs = null) => On(table, peer, sessions, jobs).Look(new DefaultHttpContext());

    private static JobRow Job(string id, int pid, DateTimeOffset started, string? owner = null, DateTimeOffset? ended = null) => new()
    {
        Id = id, Command = "x", Cwd = "/w", LogPath = "/l", Timeout = TimeSpan.FromMinutes(5), State = ended is null ? JobState.Running : JobState.Succeeded, StartedAt = started, Pid = pid, ProcessStartedAt = started,
        OwnerName = owner, EndedAt = ended,
    };

    public static TheoryData<string, (string, string?)[]> WherePeopleType() => new()
    {
        { "a shell in Windows Terminal", [Pilot, OpenPwsh, Terminal, Desktop] },
        { "a command prompt whose starter has ended", [Pilot, ("cmd.exe", @"""C:\WINDOWS\system32\cmd.exe""")] },
        // Git Bash forks itself for each command, and the window's own first process has ended.
        { "a Git Bash window", [Pilot, ("bash.exe", Bash + " --login -i"), ("bash.exe", Bash + " --login -i")] },
        { "the terminal of an editor, whose shell was given something first", [Pilot, ("pwsh.exe", @"pwsh.exe -noexit -command ""try { . \""C:\code\shellIntegration.ps1\"" } catch {}"""), ("Code.exe", "Code.exe")] },
        { "a script they run in their shell", [Pilot, ("pwsh.exe", "pwsh -File C:/w/answer.ps1"), OpenPwsh] },
        { "a shell that is not known, in a terminal", [Pilot, ("nu.exe", "nu.exe"), Terminal] },
        { "a login over SSH, whose shell is given nothing to run", [Pilot, ("cmd.exe", @"""c:\windows\system32\cmd.exe"""), ("sshd-session.exe", null), ("sshd.exe", null)] },
        { "the desktop", [Pilot, Desktop] },
    };

    [Theory]
    [MemberData(nameof(WherePeopleType))]
    public void SomebodyWhoTypesItIsThePerson(string where, (string, string?)[] upwards) => Look(Chain(upwards)).ShouldBeNull(where);

    [Fact]
    public void OnLinuxTheTerminalSaysSoWhateverTheShellIs()
    {
        FakeProcessTable Shell(bool terminal) =>
            Chain(("pilot", "pilot answer c1 1"), ("nu", "nu"), ("foot", "foot"), ("systemd", "/usr/lib/systemd/systemd --user"))
                .WithTerminal(Caller, terminal).WithTerminal(Caller + 1, terminal).WithTerminal(Caller + 2, false).WithTerminal(Caller + 3, false);

        Look(Shell(terminal: true)).ShouldBeNull();
        Look(Shell(terminal: false)).ShouldNotBeNull();
        // One that was left behind is init's child there, and has no terminal; a shell that was given nothing to run says nothing then.
        Look(Chain(("pilot", "pilot answer c1 1"), ("bash", "bash"), ("systemd", "/sbin/init")).WithTerminal(Caller, false).WithTerminal(Caller + 1, false).WithTerminal(Caller + 2, false)).ShouldNotBeNull();
    }

    /// <summary>Whoever sends something along with ssh is on another machine, where this one sees nobody. A login is a shell as any other, and what is sent along is typed at a terminal when it was given one (<c>ssh -t</c>), where the system says so.</summary>
    [Theory]
    [InlineData("-bash", true, true)]
    [InlineData("bash -c \"pilot answer c1 1\"", true, true)]
    [InlineData("bash -c \"pilot answer c1 1\"", false, false)]
    [InlineData("-bash", false, false)] // what the login is to run is read from a file or a pipe
    public void OverSshItIsTheTerminalToo(string shell, bool terminal, bool persons)
    {
        var seen = Look(Chain(("pilot", "pilot answer c1 1"), ("bash", shell), ("sshd-session", "sshd-session: me"), ("sshd-session", "sshd-session: me [priv]"), ("sshd", "sshd: /usr/sbin/sshd -D"), ("systemd", "/sbin/init"))
            .WithTerminal(Caller, terminal).WithTerminal(Caller + 1, terminal).WithTerminal(Caller + 2, false).WithTerminal(Caller + 3, false).WithTerminal(Caller + 4, false).WithTerminal(Caller + 5, false));

        seen?.Why.ShouldBe("it came along with ssh, with no terminal to be seen");
        (seen is null).ShouldBe(persons);
    }

    /// <summary>Windows does not say whether there is a terminal, so there only the login's own shell tells: a command that came along is in its line, with <c>-t</c> too.</summary>
    [Theory]
    [InlineData("cmd.exe", @"""c:\windows\system32\cmd.exe"" /c ""pilot answer c1 1""")]
    [InlineData("pwsh.exe", @"""C:\Program Files\PowerShell\7\pwsh.exe"" -c ""pilot answer c1 1""")]
    public void WhatCameAlongWithSshIsInTheShellsLineOnWindows(string shell, string line) =>
        Look(Chain(Pilot, (shell, line), ("sshd-session.exe", null), ("sshd.exe", null))).ShouldNotBeNull().Why.ShouldBe("it came along with ssh, with no terminal to be seen");

    [Theory]
    [InlineData("pilot-gui.exe", @"C:\pilot\pilot-gui.exe")]
    [InlineData("pilot-gui.exe~old-1", @"C:\pilot\pilot-gui.exe --page flights")]
    [InlineData("pilot-gui", "/opt/pilot/pilot-gui pilot://card/c1")]
    [InlineData("pilot-tui", "pilot-tui")]
    [InlineData("pilot-buddy.exe", null)]
    public void PilotsOwnWindowIsThePersonsHoweverItCameToBeOpen(string name, string? line) => Look(Chain((name, line))).ShouldBeNull();

    [Fact]
    public void AWindowThatWasToldWhatToSayIsNone() => Look(Chain(("pilot-gui.exe", "pilot-gui --say se1-watchtower \"merge it\""))).ShouldNotBeNull();

    [Fact]
    public void WhatComesFromASessionIsThatSessionsWhereverThatWasStarted()
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("bash.exe", ToolShell), ("claude.exe", "claude.exe"), OpenPwsh, Terminal, Desktop);

        var seen = Look(table, sessions: [(Caller + 3, "se1-helper"), (Caller + 40, "se1-other")]).ShouldNotBeNull();

        (seen.Session, seen.Why).ShouldBe(("se1-helper", "it comes from the session se1-helper"));
        // One that the node has not listed yet, or never will, is an assistant all the same.
        var unknown = Look(table).ShouldNotBeNull();
        (unknown.Session, unknown.Why).ShouldBe((null, "it comes from Claude Code (claude 103)"));
    }

    /// <summary>Background sessions have one Claude Code process above them all, which may stand below the session that first started one.</summary>
    [Fact]
    public void TheNearestSessionIsTheOneThatSpeaks()
    {
        var table = Chain(Pilot, ("bash", "bash -c x"), ("claude", "claude --bg-pty-host"), ("claude", "claude daemon run"), ("bash", "bash -c y"), ("claude", "claude"));

        Look(table, sessions: [(Caller + 5, "se1-first")]).ShouldNotBeNull().Session.ShouldBeNull();
        Look(table, sessions: [(Caller + 5, "se1-first"), (Caller + 2, "se1-second")]).ShouldNotBeNull().Session.ShouldBe("se1-second");
    }

    [Theory]
    [InlineData("claude.exe.old.1766740000.4", null, "claude")] // an update renamed it while it ran
    [InlineData("node", "node /usr/lib/node_modules/@anthropic-ai/claude-code/cli.js -p x", "node")]
    [InlineData("2.1.354", "/home/me/.local/share/claude/versions/2.1.354 --resume a", "2.1.354")]
    public void ClaudeCodeIsKnownByWhatItRuns(string name, string? line, string said) =>
        Look(Chain(Pilot, ("bash", "bash -c x"), (name, line), OpenPwsh, Terminal)).ShouldNotBeNull().Why.ShouldBe($"it comes from Claude Code ({said} 102)");

    [Fact]
    public void WhatOnlyNamesClaudeCodeIsNotIt() =>
        Look(Chain(Pilot, ("bash", "bash /home/me/notes.sh /home/me/.local/share/claude/versions/2.1.354"), OpenPwsh)).ShouldBeNull();

    [Fact]
    public void WhatComesFromAJobIsItsOwnersAsLongAsItIsThatJobsProcess()
    {
        var table = Chain(Pilot, ("pwsh.exe", "pwsh -File j12.ps1"), ("pilot-node.exe", "pilot-node"), OpenPwsh, Terminal);
        var started = T0.AddMinutes(-1);

        var seen = Look(table, jobs: [Job("j12", Caller + 1, started, "se1-helper")]).ShouldNotBeNull();

        (seen.Session, seen.Why).ShouldBe(("se1-helper", "it comes from job j12"));
        Look(table, jobs: [Job("j12", Caller + 1, started)]).ShouldNotBeNull().Session.ShouldBeNull();
        // Another process had that id when the job started, or the job is over.
        Look(table, jobs: [Job("j3", Caller + 1, started.AddHours(-1), "se1-other"), Job("j4", Caller + 1, started, "se1-other", ended: T0)])?.Session.ShouldBeNull();
    }

    [Fact]
    public void AWindowOfPilotsThatAJobOpenedIsThatJobs()
    {
        var table = Chain(("pilot-gui.exe", "pilot-gui"), ("pwsh.exe", "pwsh -File j12.ps1"));

        Look(table, jobs: [Job("j12", Caller + 1, T0.AddMinutes(-1), "se1-helper")]).ShouldNotBeNull().Session.ShouldBe("se1-helper");
    }

    [Fact]
    public void AShellThatASessionOpenedIsTheSessions() => Look(Chain(Pilot, OpenPwsh, ("claude.exe", "claude.exe"), OpenPwsh, Terminal)).ShouldNotBeNull();

    public static TheoryData<string, (string, string?)[]> WhereNobodyIsSeen() => new()
    {
        { "left behind by a shell that has ended", [Pilot, ("nohup.exe", "nohup.exe pilot answer c1 1")] },
        { "left behind on its own", [Pilot] },
        { "a shell with a script whose starter has ended", [Pilot, ("bash.exe", ToolShell)] },
        { "a shell that stays open after what it was given", [Pilot, ("cmd.exe", "cmd.exe /k pilot answer c1 1")] },
        { "and another", [Pilot, ("pwsh.exe", "pwsh -NoExit -Command pilot answer c1 1")] },
        { "and a third", [Pilot, ("bash.exe", "bash -ic \"pilot answer c1 1\"")] },
        { "a scheduled task", [Pilot, ("cmd.exe", "cmd.exe /c nightly.cmd"), ("svchost.exe", null), ("services.exe", null), ("wininit.exe", null)] },
    };

    [Theory]
    [MemberData(nameof(WhereNobodyIsSeen))]
    public void WhereNobodyCanBeSeenItCountsAsAnAssistants(string where, (string, string?)[] upwards)
    {
        var seen = Look(Chain(upwards)).ShouldNotBeNull(where);

        seen.Session.ShouldBeNull();
        seen.Why.ShouldStartWith("neither a window of pilot's nor a shell that somebody types in is seen above pilot 100");
    }

    [Fact]
    public void AndWhereTheCallerHasEndedOrNothingCanBeRead()
    {
        Look(Chain(Pilot, OpenPwsh), peer: 5000).ShouldNotBeNull().Why.ShouldBe("the program it came from has ended, or is another user's");
        Look(Chain(Pilot, OpenPwsh), peer: null).ShouldNotBeNull();
        var broken = Chain(Pilot, OpenPwsh);
        broken.Broken = true;
        Look(broken).ShouldNotBeNull().Why.ShouldContain("could not read who sent it");
    }

    /// <summary>What Git Bash starts for <c>env</c>, <c>nohup</c>, <c>timeout</c> or a script has a parent that has ended, while the shell it was typed in still waits.</summary>
    [Fact]
    public void WhereAParentHasEndedTheConsoleLeadsOn()
    {
        FakeProcessTable Table() => Chain(Pilot, ("env.exe", "env.exe -u X pilot answer c1 1"))
            .Add(300, 301, "bash.exe", T0.AddHours(-1), ToolShell).Add(301, 302, "claude.exe", T0.AddHours(-2), "claude.exe")
            .Add(400, 401, "WindowsTerminal.exe", T0.AddHours(-3), "WindowsTerminal.exe");

        Look(Table()).ShouldNotBeNull().Session.ShouldBeNull();
        Look(Table().InConsoleOf(Caller + 1, 300), sessions: [(301, "se1-helper")]).ShouldNotBeNull().Session.ShouldBe("se1-helper");
        Look(Table().InConsoleOf(Caller + 1, 400)).ShouldBeNull();
    }

    [Fact]
    public void AnIdThatWasHandedOutAgainIsNoParent()
    {
        // The caller's starter has ended, and a terminal that was opened since has its id.
        var table = new FakeProcessTable().Add(Caller, 200, "pilot.exe", T0, "pilot answer c1 1").Add(200, 201, "WindowsTerminal.exe", T0.AddSeconds(1), "WindowsTerminal.exe");

        Look(table).ShouldNotBeNull();
    }

    [Fact]
    public void WhoStartedTheNodeSaysNothingOfWhatTheNodeStarts()
    {
        var table = new FakeProcessTable().Add(Caller, 101, "pilot.exe", T0, "pilot answer c1 1").Add(101, Node, "pwsh.exe", T0.AddMinutes(-1), "pwsh -File check.ps1")
            .Add(Node, 8, "pilot-node.exe", T0.AddHours(-1), "pilot-node").Add(8, 9, "pwsh.exe", T0.AddHours(-2), "pwsh.exe");

        Look(table).ShouldNotBeNull();
    }

    [Fact]
    public void ALoopInTheParentsEnds() => Look(new FakeProcessTable().Add(Caller, 101, "a.exe", T0, "a x").Add(101, Caller, "b.exe", T0, "b x")).ShouldNotBeNull();

    [Fact]
    public void TheNodeItselfIsNotLookedAtNorAnybodyWhereTheSystemDoesNotTell()
    {
        var table = Chain(Pilot);

        Look(table, peer: Node).ShouldBeNull();
        new CallerChain(table) { PeerOf = _ => null, CanLook = false }.Look(new DefaultHttpContext()).ShouldBeNull();
        table.EntryReads.ShouldBe(0);
    }

    private static CommandRequest Command(string who, bool agent) => new() { Verb = Verbs.Answer, Target = Verbs.CardTarget("c1"), Args = ["1"], Who = who, Agent = agent };

    [Fact]
    public void ACommandGoesOutAsWhatTheNodeSaw()
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("claude.exe", "claude.exe"));
        var context = new DefaultHttpContext();

        // Under the session's own name, whatever name it came with.
        var seen = On(table, sessions: [(Caller + 2, "se1-helper")]).AsSeen(Command("gui", agent: false), context);
        (seen.Who, seen.Agent, seen.Seen, seen.Verb, seen.Target).ShouldBe(("se1-helper", true, "it comes from the session se1-helper", Verbs.Answer, "card/c1"));
        seen = On(table).AsSeen(Command("cli", agent: false), context);
        (seen.Who, seen.Agent, seen.Seen).ShouldBe(("cli", true, "it comes from Claude Code (claude 102)"));
        var persons = Command("cli", agent: false);
        On(Chain(Pilot, OpenPwsh)).AsSeen(persons, context).ShouldBeSameAs(persons);
    }

    // A verdict, a leg's end and the watchtower's word go by the name they come with, so a session's name is only its own.
    [Theory]
    [InlineData("se1-other")]
    [InlineData("se1-tia1-review")]
    [InlineData("se1-watchtower")]
    public void OneThatSaysItIsAnAssistantsGoesByTheSessionItIsSeenToComeFrom(string named)
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("claude.exe", "claude.exe"));
        var context = new DefaultHttpContext();
        var said = Command(named, agent: true);

        var seen = On(table, sessions: [(Caller + 2, "se1-tia1-parser"), (999, named)]).AsSeen(said, context);
        (seen.Who, seen.Agent, seen.Unseen).ShouldBe(("se1-tia1-parser", true, false));
        On(table, sessions: [(Caller + 2, named)]).AsSeen(said, context).ShouldBe(said);
    }

    // It keeps the name, and with it that name's limits, but not what the name alone gives (WhoSpeaksTests has what follows from it).
    [Fact]
    public void WhereNoSessionIsSeenOneThatComesInTheNameOfOneThatRunsIsMarked()
    {
        var table = Chain(Pilot, ("cmd.exe", "cmd /c pilot flight review pass"));
        var context = new DefaultHttpContext();
        var said = Command("se1-tia1-review", agent: true);

        var seen = On(table, sessions: [(999, "se1-tia1-review")]).AsSeen(said, context);
        (seen.Who, seen.Agent, seen.Unseen, seen.NameNotSeen).ShouldBe(("se1-tia1-review", true, true, true));
        seen.Seen.ShouldNotBeNull();

        // No session of that name is known to run (not listed yet, or on another machine): it is what it says, and nobody saw it.
        seen = On(table).AsSeen(said, context);
        (seen.Who, seen.Agent, seen.Unseen, seen.NameNotSeen).ShouldBe(("se1-tia1-review", true, true, false));
    }
}
