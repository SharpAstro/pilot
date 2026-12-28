using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The lines heard from sessions' guard hooks (<see cref="ShellLines"/>), and what <see cref="CallerChain"/> makes of them for a shell that Claude Code started beforehand, which hides what was written for it. A made-up
/// process table and a clock that the test moves; no shell is started. One test starts a node in the test host, for its own wiring.
/// </summary>
public sealed class ShellLinesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private const int Caller = 100;
    private const int Shell = Caller + 1;
    private const int Claude = Caller + 2;
    private const string Name = "se1-tia1-review";
    private const string Id = "3f2a9c1e-1111-2222-3333-444455556666";
    private const string Verdict = "pilot flight review TIA1 pass \"checked it\"";

    // What Claude Code hands a Bash that it started beforehand: it reads the command and evals it.
    private const string Wrapper = """
        bash.exe -c "\builtin read -r -N "$__claude_bytes" __claude_line && \builtin printf . >> "$__CLAUDE_MARK_PATH" && SECONDS=0; eval "\builtin unset -v __CLAUDE_MARK_PATH __claude_bytes __claude_line; $__claude_line"
        """;

    private static readonly CommandRequest Pass = new() { Verb = Verbs.Review, Target = "flight/TIA1", Args = ["pass", "checked it"], Who = Name, Agent = true };

    private readonly ManualTime _time = new(T0);
    private readonly ShellLines _lines;
    private readonly Warnings _warnings = new();

    public ShellLinesTests() => _lines = new ShellLines(_time);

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

    /// <summary>What sent the verdict of a session whose shell started <paramref name="shellStarted"/> after the lines began to be kept, and whether the log says that the words were not to be seen.</summary>
    private (string? Through, bool Warned) Sent(TimeSpan shellStarted, string shellLine = Wrapper)
    {
        var table = new FakeProcessTable()
            .Add(Caller, Shell, "pilot.exe", T0 + shellStarted + Minute, Verdict)
            .Add(Shell, Claude, "bash.exe", T0 + shellStarted, shellLine)
            .Add(Claude, 1, "claude.exe", T0 - Minute, "claude.exe");
        var chain = new CallerChain(table, _warnings) { PeerOf = _ => Caller, Self = 7, CanLook = true, Heard = _lines, Sessions = () => [new ListedSession(Claude, Name, T0 + shellStarted, Id)] };
        _warnings.Said.Clear();

        var seen = chain.Look(new DefaultHttpContext(), Pass).ShouldNotBeNull();

        seen.Session.ShouldBe(Name);
        return (seen.Through, _warnings.Said.Count > 0);
    }

    private void Heard(string line, TimeSpan at, string session = Id)
    {
        _time.Advance(T0 + at - _time.GetUtcNow());
        _lines.Add(session, line);
    }

    [Theory]
    [InlineData(Verdict)]
    // A subagent's line comes under its parent's session id, so it is one of these.
    [InlineData("cd src && C:/pilot/pilot.exe flight review TIA1 pass \"$(cat notes.md)\"")]
    public void WhatStandsInALineHeardFromTheSessionIsItsOwn(string line)
    {
        Heard(line, 2 * Minute);

        Sent(shellStarted: Minute).ShouldBe((null, false));
    }

    /// <summary>A long-running shell's own line was heard when it started, and many others since.</summary>
    [Fact]
    public void ALineHeardBeforeTheShellStartedCountsToo()
    {
        Heard($"sleep 3600; {Verdict}", Minute);
        for (var i = 2; i < 40; i++)
        {
            Heard("git status", i * Minute);
        }

        Sent(shellStarted: 2 * Minute).ShouldBe((null, false));
    }

    [Fact]
    public void WhereAllSinceTheShellStartedIsHeardAndNoneHasTheWordsItIsAScripts()
    {
        Heard("./build.ps1", 2 * Minute);

        Sent(shellStarted: Minute).ShouldBe(("a script that it ran", false));
        // The words of two lines are not the words of one command.
        Heard("./flight.sh review", 3 * Minute);
        Heard("echo pass", 4 * Minute);
        Sent(shellStarted: Minute).Through.ShouldBe("a script that it ran");
    }

    [Fact]
    public void WhereNothingWasHeardSinceTheShellStartedItIsTaken()
    {
        Sent(shellStarted: Minute).ShouldBe((null, true), "nothing heard at all");

        Heard("./build.ps1", Minute);

        Sent(shellStarted: 5 * Minute).ShouldBe((null, true));
    }

    [Fact]
    public void WhereTheNodeStartedLaterThanTheShellItIsTaken()
    {
        Heard("./build.ps1", 2 * Minute);

        Sent(shellStarted: -Minute).ShouldBe((null, true));
    }

    [Fact]
    public void WhereLinesSinceTheShellStartedWereGivenUpItIsTaken()
    {
        for (var i = 0; i <= ShellLines.MaxLines; i++)
        {
            Heard("./build.ps1", TimeSpan.FromSeconds(120 + i));
        }

        Sent(shellStarted: Minute).ShouldBe((null, true));
        // A shell that started after the last one given up is judged by what is held.
        Sent(shellStarted: 4 * Minute).ShouldBe((null, true), "nothing heard since");
        Heard("./build.ps1", 10 * Minute);
        Sent(shellStarted: 4 * Minute).Through.ShouldBe("a script that it ran");
    }

    [Fact]
    public void WhatWasHeardFromAnotherSessionSaysNothing()
    {
        Heard("./build.ps1", 2 * Minute, session: "another");
        Heard(Verdict, 2 * Minute, session: "a third");

        Sent(shellStarted: Minute).ShouldBe((null, true));
    }

    /// <summary>One that is listed live again after a blip posts under the same id, and a line of before is gone.</summary>
    [Fact]
    public void AfterASessionWasDroppedOrALineWasMissedWhatCameBeforeIsNotHeld()
    {
        Heard("git status", 2 * Minute);
        _lines.Drop(Id);
        _lines.Of(Id).Lines.ShouldBeEmpty();
        Heard("./build.ps1", 3 * Minute);
        Sent(shellStarted: Minute).ShouldBe((null, true));
        Sent(shellStarted: TimeSpan.FromSeconds(150)).Through.ShouldBe("a script that it ran");

        _lines.Missed(new JsonObject { ["session_id"] = Id, ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = Verdict } }.ToJsonString());
        Heard("./build.ps1", 5 * Minute);
        Sent(shellStarted: TimeSpan.FromSeconds(150)).ShouldBe((null, true));
    }

    [Fact]
    public void AfterAPostWasCutOffAShellFromBeforeIsTakenAndALineHeardStillCounts()
    {
        Heard("./build.ps1", 2 * Minute);
        _time.Advance(Minute);
        _lines.MissedUnread();
        Heard("./build.ps1", 4 * Minute);

        Sent(shellStarted: Minute).ShouldBe((null, true));
        // Lines given up after it do not move back from when all is held.
        for (var i = 0; i < ShellLines.MaxLines - 1; i++)
        {
            Heard("./build.ps1", (5 * Minute) + TimeSpan.FromSeconds(i));
        }
        // One line given up, from before the post: the floor stays where the post put it.
        _lines.Of(Id).AllSince.ShouldBe(T0 + (3 * Minute));

        Heard(Verdict, 10 * Minute);
        Sent(shellStarted: Minute).ShouldBe((null, false));
    }

    /// <summary>A shell whose text can be seen is judged by that, whatever was heard.</summary>
    [Fact]
    public void AShellWhoseTextIsSeenDoesNotAskWhatWasHeard()
    {
        Heard(Verdict, 2 * Minute);
        Sent(Minute, "bash.exe -c \"true && eval './build.sh'\"").Through.ShouldBe("a script that it ran");

        Heard("./build.ps1", 3 * Minute);
        Sent(Minute, "bash.exe -c \"true && eval 'pilot flight review TIA1 pass'\"").ShouldBe((null, false));
    }

    /// <summary>A node of the test's own: what its guard route is posted is what its caller check reads, under the id by which that check knows the session.</summary>
    [Fact]
    public async Task TheNodesCallerCheckReadsWhatItsGuardRouteHeardUnderTheListedSessionsId()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(ct, sessionPorts: OwnUserOnlyTests.FreePorts());
        node.Agents.Json = AgentRows.List(AgentRows.Background(Id, Name, "working", pid: 9001, status: "busy"));
        await node.App.Services.GetRequiredService<SessionTracker>().PollAsync(ct);
        var line = new JsonObject { ["hook_event_name"] = "PreToolUse", ["session_id"] = Id, ["tool_name"] = "Bash", ["tool_input"] = new JsonObject { ["command"] = "git status" }, ["cwd"] = "/work" };

        var status = await OwnUserOnlyTests.PostAsync(node.Options.HooksPort, NodeWire.HooksGuardRoute, node.App.Services.GetRequiredService<HookHttp>().Token, line.ToJsonString());

        status.ShouldBe(HttpStatusCode.NoContent);
        var chain = node.App.Services.GetRequiredService<CallerChain>();
        var listed = chain.Sessions().ShouldHaveSingleItem();
        listed.SessionId.ShouldBe(Id);
        chain.Heard.ShouldNotBeNull().Of(listed.SessionId).Lines.ShouldHaveSingleItem().Text.ShouldBe("git status");
    }

    [Fact]
    public void WhatIsHeldOfASessionIsBoundedByLinesAndByCharacters()
    {
        for (var i = 0; i < 3 * ShellLines.MaxLines; i++)
        {
            _lines.Add(Id, $"echo {i}");
        }
        _lines.Of(Id).Lines.Count.ShouldBe(ShellLines.MaxLines);
        _lines.Of(Id).Lines[^1].Text.ShouldBe($"echo {(3 * ShellLines.MaxLines) - 1}");

        var half = new string('a', ShellLines.MaxCharacters / 2);
        _lines.Add(Id, half);
        _lines.Add(Id, half);
        _lines.Of(Id).Lines.Select(l => l.Text.Length).ShouldBe([half.Length, half.Length]);

        // One that is too long on its own is not held, and what is held says so.
        _time.Advance(Minute);
        _lines.Add(Id, new string('b', ShellLines.MaxCharacters + 1));
        _lines.Of(Id).ShouldSatisfyAllConditions(h => h.Lines.ShouldBeEmpty(), h => h.AllSince.ShouldBe(_time.GetUtcNow()));
    }

    [Fact]
    public void AndTheSessionsHeldAreBoundedTheLongestSilentFirstToGo()
    {
        for (var i = 0; i <= ShellLines.MaxSessions; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            _lines.Add($"s{i}", "git status");
        }

        _lines.Of("s0").Lines.ShouldBeEmpty();
        _lines.Of("s1").Lines.Count.ShouldBe(1);
        _lines.Of($"s{ShellLines.MaxSessions}").Lines.Count.ShouldBe(1);
    }
}
