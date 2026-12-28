using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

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

    private static readonly string Home = Path.Combine(Path.GetTempPath(), "pilot-home");

    private static CallerChain On(FakeProcessTable table, int? peer = Caller, (int, string)[]? sessions = null, JobRow[]? jobs = null) => new(table)
    {
        PeerOf = _ => peer, Self = Node, CanLook = true, Sessions = () => [.. (sessions ?? []).Select(s => new ListedSession(s.Item1, s.Item2, T0))], Jobs = () => jobs ?? [], Home = Home + Path.DirectorySeparatorChar,
    };

    private static SeenAssistant? Look(FakeProcessTable table, int? peer = Caller, (int, string)[]? sessions = null, JobRow[]? jobs = null, CommandRequest? command = null) =>
        On(table, peer, sessions, jobs).Look(new DefaultHttpContext(), command);

    private static JobRow Job(string id, int pid, DateTimeOffset started, string? owner = null, DateTimeOffset? ended = null) => new()
    {
        Id = id, Command = "x", Cwd = "/w", LogPath = "/l", Timeout = TimeSpan.FromMinutes(5), State = ended is null ? JobState.Running : JobState.Succeeded, StartedAt = started, Pid = pid, ProcessStartedAt = started,
        OwnerName = owner, EndedAt = ended,
    };

    public static TheoryData<string, (string, string?)[]> WherePeopleType() => new()
    {
        { "a shell in Windows Terminal", [Pilot, OpenPwsh, Terminal, Desktop] },
        { "a command prompt from the desktop", [Pilot, ("cmd.exe", @"""C:\WINDOWS\system32\cmd.exe"""), Desktop] },
        // Git Bash forks itself for each command.
        { "Git Bash in Windows Terminal", [Pilot, ("bash.exe", Bash + " --login -i"), ("bash.exe", Bash + " --login -i"), Terminal] },
        { "the terminal of an editor, whose shell was given something first", [Pilot, ("pwsh.exe", @"pwsh.exe -noexit -command ""try { . \""C:\code\shellIntegration.ps1\"" } catch {}"""), ("Code.exe", "Code.exe")] },
        { "a script they run in their shell", [Pilot, ("pwsh.exe", "pwsh -File C:/w/answer.ps1"), OpenPwsh, Terminal] },
        { "a shell that is not known, in a terminal", [Pilot, ("nu.exe", "nu.exe"), Terminal] },
        { "a login over SSH, whose shell is given nothing to run", [Pilot, ("cmd.exe", @"""c:\windows\system32\cmd.exe"""), ("sshd-session.exe", null), ("sshd.exe", null)] },
        // With a terminal the SSH server of Windows starts the shell under a console's host.
        { "a login over SSH with a terminal", [Pilot, ("pwsh.exe", @"""C:\Program Files\PowerShell\7\pwsh.exe"""), ("conhost.exe", @"C:\WINDOWS\system32\conhost.exe --headless --width 120 --height 30 --signal 0x2c4 -- ""C:\Program Files\PowerShell\7\pwsh.exe"""), ("sshd-session.exe", null), ("sshd.exe", null)] },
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
    public void WhatCameAlongWithSshIsInTheShellsLineOnWindows(string shell, string line)
    {
        Look(Chain(Pilot, (shell, line), ("sshd-session.exe", null), ("sshd.exe", null))).ShouldNotBeNull().Why.ShouldBe("it came along with ssh, with no terminal to be seen");
        Look(Chain(Pilot, (shell, line), ("conhost.exe", $@"C:\WINDOWS\system32\conhost.exe --headless --width 120 --height 30 --signal 0x2c4 -- {line}"), ("sshd-session.exe", null), ("sshd.exe", null)))
            .ShouldNotBeNull().Why.ShouldBe("it came along with ssh, with no terminal to be seen");
    }

    [Theory]
    [InlineData("pilot-gui.exe", @"C:\pilot\pilot-gui.exe")]
    [InlineData("pilot-gui.exe~old-1", @"C:\pilot\pilot-gui.exe --page flights")]
    [InlineData("pilot-gui", "/opt/pilot/pilot-gui pilot://card/c1")]
    [InlineData("pilot-tui", "pilot-tui")]
    [InlineData("pilot-buddy.exe", null)]
    public void PilotsOwnWindowIsThePersonsHoweverItCameToBeOpen(string name, string? line)
    {
        Look(Chain((name, line)).At(Caller, Path.Combine(Home, name))).ShouldBeNull();
        // The system may name pilot's folder by another path than the node does: then it is the one that the node's own program lies in.
        var linked = Path.Combine(Path.GetTempPath(), "where-it-lies");
        Look(Chain((name, line)).At(Caller, Path.Combine(linked, name)).At(Node, Path.Combine(linked, "pilot-node.exe"))).ShouldBeNull();
        // A program of that name that lies elsewhere is anybody's, and so is one of which nothing is known.
        Look(Chain((name, line)).At(Caller, Path.Combine(Home, "branch", name))).ShouldNotBeNull();
        Look(Chain((name, line))).ShouldNotBeNull();
    }

    [Fact]
    public void AWindowThatWasToldWhatToSayIsNone() =>
        Look(Chain(("pilot-gui.exe", "pilot-gui --say se1-watchtower \"merge it\"")).At(Caller, Path.Combine(Home, "pilot-gui.exe"))).ShouldNotBeNull();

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

    /// <summary>A session that is over leaves its id to whatever Windows starts next.</summary>
    [Theory]
    [InlineData(Caller)] // pilot itself
    [InlineData(Caller + 1)] // the shell
    public void AShellOrPilotThatHasTheIdOfAnEndedSessionIsWalkedPast(int had)
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("claude.exe", "claude.exe"), OpenPwsh, Terminal);

        Look(table, sessions: [(had, "se1-ended"), (Caller + 2, "se1-helper")]).ShouldNotBeNull().Session.ShouldBe("se1-helper");
    }

    [Fact]
    public void AProcessIsASessionsOnlyWhereItHadStartedWhenTheSessionWasListed()
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("claude.exe", "claude.exe"));
        var started = T0.AddMinutes(-2);
        SeenAssistant Listed(params (string Name, DateTimeOffset At)[] at) =>
            new CallerChain(table) { PeerOf = _ => Caller, Self = Node, CanLook = true, Sessions = () => at.Select(s => new ListedSession(Caller + 2, s.Name, s.At)) }
                .Look(new DefaultHttpContext()).ShouldNotBeNull();

        // Listed a moment after its start, or, as Linux tells a start only to about a second, a moment before it.
        Listed(("se1-helper", started.AddMilliseconds(1))).Session.ShouldBe("se1-helper");
        Listed(("se1-helper", started - ProcessIdentity.Tolerance)).Session.ShouldBe("se1-helper");
        // One that started after the listing has the id of the one that was listed, and is none that is known.
        var newer = Listed(("se1-ended", started.AddMinutes(-1)));
        (newer.Session, newer.Unlisted).ShouldBe((null, Caller + 2));
        // Of the sessions that had one id, the one listed last counts.
        Listed(("se1-old", started.AddMinutes(1)), ("se1-new", started.AddMinutes(2))).Session.ShouldBe("se1-new");
        Listed(("se1-new", started.AddMinutes(2)), ("se1-old", started.AddMinutes(1))).Session.ShouldBe("se1-new");
    }

    [Theory]
    [InlineData("claude.exe.old.1766740000.4", null, "claude")] // an update renamed it while it ran
    [InlineData("node", "node /usr/lib/node_modules/@anthropic-ai/claude-code/cli.js -p x", "node")]
    [InlineData("2.1.354", "/home/me/.local/share/claude/versions/2.1.354 --resume a", "2.1.354")]
    [InlineData("node", "node /usr/lib/node_modules/@anthropic-ai/claude-agent-sdk/cli.js", "node")]
    public void ClaudeCodeIsKnownByWhatItRuns(string name, string? line, string said) =>
        Look(Chain(Pilot, ("bash", "bash -c x"), (name, line), OpenPwsh, Terminal)).ShouldNotBeNull().Why.ShouldBe($"it comes from Claude Code ({said} 102)");

    [Fact]
    public void WhatOnlyNamesClaudeCodeIsNotIt() =>
        Look(Chain(Pilot, ("bash", "bash /home/me/notes.sh /home/me/.local/share/claude/versions/2.1.354"), OpenPwsh, Terminal)).ShouldBeNull();

    [Fact]
    public void WhatComesFromAJobIsItsOwnersAsLongAsItIsThatJobsProcess()
    {
        var table = Chain(Pilot, ("pwsh.exe", "pwsh -File j12.ps1"), ("pilot-node.exe", "pilot-node"), OpenPwsh, Terminal);
        var started = T0.AddMinutes(-1);

        var seen = Look(table, jobs: [Job("j12", Caller + 1, started, "se1-helper")]).ShouldNotBeNull();

        (seen.Session, seen.Why).ShouldBe(("se1-helper", "it comes from job j12"));
        Look(table, jobs: [Job("j12", Caller + 1, started)]).ShouldNotBeNull().Session.ShouldBeNull();
        // One that is told to nobody is still its starter's.
        Look(table, jobs: [Job("j12", Caller + 1, started) with { By = "se1-tia1-parser" }]).ShouldNotBeNull().Session.ShouldBe("se1-tia1-parser");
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
        // Any program can have these started for it.
        { "a script that the desktop started", [Pilot, ("cmd.exe", "cmd.exe /c answer.cmd"), Desktop] },
        { "what the desktop started itself", [Pilot, Desktop] },
        { "a terminal with a shell that ends with what it was given", [Pilot, ("pwsh.exe", "pwsh -c \"pilot answer c1 1\""), Terminal, Desktop] },
    };

    [Theory]
    [MemberData(nameof(WhereNobodyIsSeen))]
    public void WhereNobodyCanBeSeenItCountsAsAnAssistants(string where, (string, string?)[] upwards)
    {
        var seen = Look(Chain(upwards)).ShouldNotBeNull(where);

        seen.Session.ShouldBeNull();
        seen.Why.ShouldStartWith("neither a window of pilot's nor a shell that somebody types in is seen above pilot 100");
    }

    /// <summary>What runs in a shell that was given nothing may be typed, or come out of a file or a pipe: with nothing above it that shows somebody, it is nobody's.</summary>
    [Theory]
    [InlineData("cmd.exe", @"""C:\WINDOWS\system32\cmd.exe""")]
    [InlineData("pwsh.exe", "pwsh")]
    [InlineData("bash.exe", "bash --login -i")]
    public void AShellWithNoTerminalAboveItMayGetItsLinesFromAnywhere(string shell, string line)
    {
        var seen = Look(Chain(Pilot, (shell, line))).ShouldNotBeNull();

        (seen.Session, seen.Why).ShouldBe((null, $"no terminal is seen above {shell[..^4]} 101, whose lines may come from anywhere (Git Bash's own window shows none; Windows Terminal does)"));
    }

    [Fact]
    public void AndWhereTheCallerHasEndedOrNothingCanBeRead()
    {
        Look(Chain(Pilot, OpenPwsh, Terminal), peer: 5000).ShouldNotBeNull().Why.ShouldBe("the program it came from has ended, or is another user's");
        Look(Chain(Pilot, OpenPwsh, Terminal), peer: null).ShouldNotBeNull();
        var broken = Chain(Pilot, OpenPwsh, Terminal);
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
    public async Task ACommandGoesOutAsWhatTheNodeSaw()
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("claude.exe", "claude.exe"));
        var context = new DefaultHttpContext();

        // Under the session's own name, whatever name it came with.
        var seen = await On(table, sessions: [(Caller + 2, "se1-helper")]).AsSeenAsync(Command("gui", agent: false), context, Ct);
        (seen.Who, seen.Agent, seen.Seen, seen.Verb, seen.Target).ShouldBe(("se1-helper", true, "it comes from the session se1-helper", Verbs.Answer, "card/c1"));
        seen = await On(table).AsSeenAsync(Command("cli", agent: false), context, Ct);
        (seen.Who, seen.Agent, seen.Seen).ShouldBe(("cli", true, "it comes from Claude Code (claude 102)"));
        var persons = Command("cli", agent: false);
        (await On(Chain(Pilot, OpenPwsh, Terminal)).AsSeenAsync(persons, context, Ct)).ShouldBeSameAs(persons);
    }

    // ---- What stands between a session and its command ----

    private const string Verdict = "pilot flight review TIA1 pass \"checked it\"";

    // Claude Code's Bash tool, with what the session wrote.
    private static (string, string?) Tool(string wrote) => ("bash.exe", $"{Bash} -c \"source /c/x.sh 2>/dev/null || true && \\builtin shopt -u extglob && eval '{wrote}' < /dev/null\"");

    private static CommandRequest Pass => new() { Verb = Verbs.Review, Target = "flight/TIA1", Args = ["pass", "checked it"], Who = "se1-tia1-review", Agent = true };

    private static string? Through(FakeProcessTable table, int session, CommandRequest? command = null)
    {
        var seen = Look(table, sessions: [(session, "se1-tia1-review")], command: command ?? Pass).ShouldNotBeNull();
        seen.Session.ShouldBe("se1-tia1-review");
        return seen.Through;
    }

    public static TheoryData<string, (string, string?)[]> WhatASessionGivesItself() => new()
    {
        { "pilot in its shell", [("pilot.exe", Verdict), Tool(Verdict)] },
        { "among others", [("pilot.exe", Verdict), Tool($"dotnet test && {Verdict}"), Tool($"dotnet test && {Verdict}")] },
        { "with its words in variables and out of a file", [("pilot.exe", Verdict), Tool("P=pilot; V=pass; $P flight review TIA1 $V \"$(cat notes.md)\"")] },
        { "with a limit to its time", [("pilot.exe", Verdict), ("timeout.exe", "timeout 60 pilot flight review TIA1 pass"), Tool($"timeout 60 {Verdict}")] },
        { "in a shell of which nothing is known", [("pilot.exe", Verdict), ("pwsh.exe", "pwsh -NoProfile -File C:/t/claude-1234.ps1")] },
        { "with what an option is given in a variable", [("pilot.exe", "pilot --why ready flight review TIA1 pass"), Tool("pilot --why $W flight review TIA1 pass")] },
        { "by its own server of pilot's tools", [("pilot.exe", "pilot mcp")] },
    };

    [Theory]
    [MemberData(nameof(WhatASessionGivesItself))]
    public void WhatASessionWritesInItsShellItGivesItself(string how, (string, string?)[] below) =>
        Through(Chain([.. below, ("claude.exe", "claude.exe")]), Caller + below.Length).ShouldBeNull(how);

    public static TheoryData<string, (string, string?)[], string> WhatSomethingElseSends() => new()
    {
        { "the tests of the branch", [("pilot.exe", Verdict), ("testhost.exe", "testhost.exe --port 1"), ("dotnet.exe", "dotnet test"), Tool("dotnet test")], "testhost 101, a program that it ran" },
        { "a program at the socket itself", [("python.exe", "python check.py"), Tool("python check.py")], "python 100, a program that it ran" },
        { "a script at the socket itself, in the session's own shell", [("pwsh.exe", "pwsh -NoProfile -File C:/t/claude-1234.ps1")], "pwsh 100, a program that it ran" },
        { "a script of the branch", [("pilot.exe", Verdict), ("bash.exe", "bash build.sh"), Tool("bash build.sh")], "a script that it ran" },
        // Git Bash runs a script without a first line in a copy of the shell that called it.
        { "and one that shows nothing of itself", [("pilot.exe", Verdict), Tool("./build.sh"), Tool("./build.sh")], "a script that it ran" },
        { "a script beside a verdict that says otherwise", [("pilot.exe", Verdict), Tool("./build.sh; pilot flight review TIA1 changes \"does not build\"")], "a script that it ran" },
        { "words that only stand in others", [("pilot.exe", Verdict), Tool("./flight-review.sh --bypass")], "a script that it ran" },
    };

    [Theory]
    [MemberData(nameof(WhatSomethingElseSends))]
    public void WhatAProgramOrAScriptOfItsSendsItDoesNotGiveItself(string how, (string, string?)[] below, string through) =>
        Through(Chain([.. below, ("claude.exe", "claude.exe")]), Caller + below.Length).ShouldBe(through, how);

    /// <summary>Claude Code's PowerShell tool hands its shell what the session wrote in a variable, which the shell that it starts first keeps.</summary>
    [Theory]
    [InlineData("& C:/pilot/pilot.exe flight review TIA1 pass @'\nchecked it\n'@", null)]
    [InlineData("./build.ps1", "a script that it ran")]
    [InlineData(null, null)] // it cannot be read: then what stands there are shells, and no more is known
    public void WhatTheSessionWroteForPowerShellIsReadToo(string? wrote, string? through)
    {
        const string line = "pwsh.exe -NoProfile -Command \"$s = $env:CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT; Invoke-Expression -Command $s\"";
        var table = Chain(("pilot.exe", Verdict), ("pwsh.exe", line), ("cmd.exe", $"cmd.exe /d /s /c \"chcp.com 65001 >nul & {line}\""), ("claude.exe", "claude.exe"));
        if (wrote is not null)
        {
            table.WithVariable(Caller + 2, "CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT", wrote);
        }

        Through(table, Caller + 3).ShouldBe(through);
    }

    // What Claude Code 2.1.358 hands a PowerShell that it started beforehand: a wrapper that fetches the command. The outer shell keeps the two handover variables; the wrapper clears them only in its own.
    private const string PowerShellWrapper = "try { $__claudeCode = @{ Path = $env:CLAUDE_CODE_SHELL_HANDOVER_PATH; Mac = [Convert]::FromBase64String($env:CLAUDE_CODE_SHELL_HANDOVER_KEY) }";
    private const string HandoverVariable = "CLAUDE_CODE_SHELL_HANDOVER_PATH";

    // The same for Bash: the line reads the command into a variable and evals that.
    private const string BashWrapper = """
        "C:\Program Files\Git\bin\..\usr\bin\bash.exe" -c "\builtin read -r -N "$__claude_bytes" __claude_line && \builtin printf . >> "$__CLAUDE_MARK_PATH" && SECONDS=0; eval "\builtin unset -v __CLAUDE_MARK_PATH __claude_bytes __claude_line; $__claude_line"
        """;

    private static readonly CommandRequest[] ASessionsOwnCommands =
    [
        new() { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget("tianwen"), Args = ["7", "Parser"], Who = "se1-tia1-review", Agent = true },
        new() { Verb = Verbs.Investigated, Target = Verbs.RepoTarget("tianwen"), Args = ["ring", "tried"], Who = "se1-tia1-review", Agent = true },
        Pass,
    ];

    private static FakeProcessTable PowerShellChain(string variable, bool handover)
    {
        const string line = "pwsh.exe -NoProfile -Command \"$s = $env:CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT; Invoke-Expression -Command $s\"";
        var table = Chain(("pilot.exe", "pilot flight create 7 Parser"), ("pwsh.exe", line), ("cmd.exe", $"cmd.exe /d /s /c \"chcp.com 65001 >nul & {line}\""), ("claude.exe", "claude.exe"))
            .WithVariable(Caller + 2, "CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT", variable);
        return handover ? table.WithVariable(Caller + 2, HandoverVariable, @"C:\t\handover") : table;
    }

    private sealed class Warnings : ILogger<CallerChain>
    {
        public List<string> Said { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Said.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>A shell that Claude Code started beforehand does not show what the session wrote, so the command is taken and, where the session's name alone gives it, the log says so.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WhatAShellStartedBeforehandRunsIsTheSessions(bool bash)
    {
        var table = bash
            ? Chain(("pilot.exe", "pilot flight create 7 Parser"), ("bash.exe", BashWrapper), ("claude.exe", "claude.exe"))
            : PowerShellChain(PowerShellWrapper, handover: true);
        var session = bash ? Caller + 2 : Caller + 3;
        var warnings = new Warnings();
        var chain = new CallerChain(table, warnings) { PeerOf = _ => Caller, Self = Node, CanLook = true, Sessions = () => [new ListedSession(session, "se1-tia1-review", T0)], Home = Home + Path.DirectorySeparatorChar };

        foreach (var command in ASessionsOwnCommands)
        {
            warnings.Said.Clear();

            var seen = chain.Look(new DefaultHttpContext(), command).ShouldNotBeNull();

            (seen.Session, seen.Through).ShouldBe(("se1-tia1-review", null), command.Verb);
            warnings.Said.Count.ShouldBe(Standing.ByName.Contains(command.Verb) ? 1 : 0, command.Verb);
            warnings.Said.ShouldAllBe(said => said.Contains("what the session wrote is not to be seen"));
        }
    }

    /// <summary>A session may write the handover's names in a command of its own: what tells a wrapper is what the shell has, and where the name stands in Bash's line.</summary>
    [Fact]
    public void ACommandThatOnlyNamesTheHandoverIsStillRead()
    {
        Through(PowerShellChain($"echo {HandoverVariable}; ./build.ps1", handover: false), Caller + 3).ShouldBe("a script that it ran");
        Through(Chain(("pilot.exe", Verdict), Tool("echo __CLAUDE_MARK_PATH; ./build.sh"), ("claude.exe", "claude.exe")), Caller + 2).ShouldBe("a script that it ran");
    }

    [Fact]
    public void AProgramThatTheBranchCallsPilotIsNotPilots()
    {
        FakeProcessTable Table(string folder) => Chain(("pilot.exe", Verdict), Tool(Verdict), ("claude.exe", "claude.exe")).At(Caller, Path.Combine(folder, "pilot.exe"));

        Through(Table(Home), Caller + 2).ShouldBeNull();
        Through(Table(Path.Combine(Home, "branch")), Caller + 2).ShouldBe("pilot 100, a program that it ran");
    }

    [Fact]
    public async Task WhatAJobSendsIsNotGivenByItsSession()
    {
        var table = Chain(("pilot.exe", Verdict), ("pwsh.exe", "pwsh -File j12.ps1"), ("pilot-node.exe", "pilot-node"));

        Look(table, jobs: [Job("j12", Caller + 1, T0.AddMinutes(-1), "se1-tia1-review")], command: Pass).ShouldNotBeNull().Through.ShouldBe("job j12");
        var seen = await On(table, jobs: [Job("j12", Caller + 1, T0.AddMinutes(-1), "se1-tia1-review")]).AsSeenAsync(Pass, new DefaultHttpContext(), Ct);
        (seen.Who, seen.Through, seen.NameNotSeen, seen.IsItsOwn).ShouldBe(("se1-tia1-review", "job j12", false, false));
    }

    // A verdict, a leg's end and the watchtower's word go by the name they come with, so a session's name is only its own.
    [Theory]
    [InlineData("se1-other")]
    [InlineData("se1-tia1-review")]
    [InlineData("se1-watchtower")]
    public async Task OneThatSaysItIsAnAssistantsGoesByTheSessionItIsSeenToComeFrom(string named)
    {
        var table = Chain(Pilot, ("bash.exe", ToolShell), ("claude.exe", "claude.exe"));
        var context = new DefaultHttpContext();
        var said = Command(named, agent: true);

        var seen = await On(table, sessions: [(Caller + 2, "se1-tia1-parser"), (999, named)]).AsSeenAsync(said, context, Ct);
        (seen.Who, seen.Agent, seen.Unseen).ShouldBe(("se1-tia1-parser", true, false));
        (await On(table, sessions: [(Caller + 2, named)]).AsSeenAsync(said, context, Ct)).ShouldBe(said);
    }

    // It keeps the name, and with it that name's limits, but not what the name alone gives (WhoSpeaksTests has what follows from it).
    [Fact]
    public async Task WhereNoSessionIsSeenOneThatComesInTheNameOfOneThatRunsIsMarked()
    {
        var table = Chain(Pilot, ("cmd.exe", "cmd /c pilot flight review pass"));
        var context = new DefaultHttpContext();
        var said = Command("se1-tia1-review", agent: true);

        var seen = await On(table, sessions: [(999, "se1-tia1-review")]).AsSeenAsync(said, context, Ct);
        (seen.Who, seen.Agent, seen.Unseen, seen.NameNotSeen).ShouldBe(("se1-tia1-review", true, true, true));
        seen.Seen.ShouldNotBeNull();

        // So is one in the name of a session that is over, or was only given its work; and one that says nothing of an assistant.
        var known = new CallerChain(table) { PeerOf = _ => Caller, Self = Node, CanLook = true, IsSessions = name => name == "se1-tia1-review" };
        foreach (var agent in new[] { true, false })
        {
            seen = await known.AsSeenAsync(said with { Agent = agent }, context, Ct);
            (seen.Who, seen.Agent, seen.Unseen, seen.NameNotSeen, seen.IsItsOwn).ShouldBe(("se1-tia1-review", true, true, true, false));
        }
        // A name that is no session's is what it says, and nobody saw it.
        seen = await known.AsSeenAsync(said with { Who = "cli" }, context, Ct);
        (seen.Who, seen.Agent, seen.Unseen, seen.NameNotSeen).ShouldBe(("cli", true, true, false));
    }
}
