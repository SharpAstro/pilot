using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>What a session's hooks make of it: its state the moment it changes, what it waits on, and what stopped it.</summary>
public sealed class HookBookTests
{
    private static readonly DateTimeOffset At = new(2026, 10, 19, 6, 0, 0, TimeSpan.Zero);

    internal static JsonElement HookOf(string name, string extra = "") => Hook(name, extra);

    private static JsonElement Hook(string name, string extra = "") =>
        JsonDocument.Parse($$"""{"session_id":"{{AgentRows.SessionA}}","hook_event_name":"{{name}}","cwd":"/work"{{extra}}}""").RootElement;

    private static HookState? After(params JsonElement[] hooks)
    {
        var book = new HookBook();
        foreach (var hook in hooks)
        {
            book.Apply(hook, At);
        }
        return book.Of(AgentRows.SessionA);
    }

    [Theory]
    [InlineData("SessionStart", SessionState.Idle)]
    [InlineData("UserPromptSubmit", SessionState.Working)]
    [InlineData("PreToolUse", SessionState.Working)]
    [InlineData("Stop", SessionState.Idle)]
    [InlineData("SessionEnd", SessionState.Ended)]
    public void EachEventPutsTheSessionInItsState(string name, SessionState state) =>
        After(Hook(name)).ShouldNotBeNull().State.ShouldBe(state);

    [Fact]
    public void APromptBeginningTheNodeVoiceIsMarkedAsTheNodesAndAnyOtherAsAPersons()
    {
        string Prompt(string text) => $",\"prompt\":\"{text}\"";

        After(Hook("UserPromptSubmit", Prompt(NodeVoice.Prefix + "Your leg is not finished yet."))).ShouldNotBeNull().NodeVoiced.ShouldBe(true);
        After(Hook("UserPromptSubmit", Prompt("please carry on"))).ShouldNotBeNull().NodeVoiced.ShouldBe(false);
        After(Hook("UserPromptSubmit")).ShouldNotBeNull().NodeVoiced.ShouldBe(false);
        After(Hook("Stop")).ShouldNotBeNull().NodeVoiced.ShouldBeNull();
    }

    [Fact]
    public void AStartThatArrivesLateDoesNotUndoTheTurnAfterIt()
    {
        // As a background session's async hooks reached a live node: the prompt first, then the start.
        After(Hook("UserPromptSubmit"), Hook("SessionStart")).ShouldNotBeNull().State.ShouldBe(SessionState.Working);
    }

    [Fact]
    public void ASessionResumedInPlaceStartsAgainAfterItsEnd() =>
        After(Hook("SessionEnd"), Hook("SessionStart")).ShouldNotBeNull().State.ShouldBe(SessionState.Idle);

    [Fact]
    public void APermissionPromptIsWaitingWithItsWords()
    {
        var hook = After(Hook("Notification", ",\"notification_type\":\"permission_prompt\",\"message\":\"Claude needs your permission to use Bash\"")).ShouldNotBeNull();

        hook.State.ShouldBe(SessionState.Waiting);
        hook.WaitingFor.ShouldBe("Claude needs your permission to use Bash");
        After(Hook("PermissionRequest", ",\"tool_name\":\"Bash\"")).ShouldNotBeNull().WaitingFor.ShouldBe("permission to use Bash");
    }

    [Fact]
    public void APermissionRequestKeepsTheCallItAsksLeaveFor()
    {
        var bash = After(Hook("PermissionRequest", ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"git push origin main\\nsecond line\"}")).ShouldNotBeNull();
        bash.Asking.ShouldBe("Bash: git push origin main");
        bash.WaitingFor.ShouldBe("permission to use Bash");

        After(Hook("PermissionRequest", ",\"tool_name\":\"EnterWorktree\",\"tool_input\":{\"path\":\"/r/w\"}")).ShouldNotBeNull().Asking.ShouldBe("EnterWorktree: /r/w");
        After(Hook("PermissionRequest", ",\"tool_name\":\"NotebookEdit\",\"tool_input\":{\"notebook_path\":\"n.ipynb\"}")).ShouldNotBeNull().Asking.ShouldBe("NotebookEdit: n.ipynb");
        // A call with no input says only its tool; a question is no call, and the notification's words say nothing of one.
        After(Hook("PermissionRequest", ",\"tool_name\":\"Skill\"")).ShouldNotBeNull().Asking.ShouldBe("Skill");
        After(Hook("PermissionRequest", ",\"tool_name\":\"AskUserQuestion\",\"tool_input\":{\"questions\":[{\"question\":\"Which?\"}]}")).ShouldNotBeNull().Asking.ShouldBeNull();
        After(Hook("PermissionRequest")).ShouldNotBeNull().Asking.ShouldBeNull();
        After(Hook("Notification", ",\"notification_type\":\"permission_prompt\",\"message\":\"Claude needs your permission to use Bash\"")).ShouldNotBeNull().Asking.ShouldBeNull();
    }

    [Fact]
    public void ThePromptsNotificationKeepsWhatThePermissionRequestSaid()
    {
        var book = new HookBook();
        book.Apply(Hook("PermissionRequest", ",\"tool_name\":\"Bash\",\"tool_input\":{\"command\":\"rm -rf build\"}"), At);
        var notification = Hook("Notification", ",\"notification_type\":\"permission_prompt\",\"message\":\"Claude needs your permission to use Bash\"");

        book.Apply(notification, At.AddSeconds(6));

        var hook = book.Of(AgentRows.SessionA).ShouldNotBeNull();
        (hook.Event, hook.At, hook.WaitingFor, hook.Asking).ShouldBe(("PermissionRequest", At, "permission to use Bash", "Bash: rm -rf build"));

        // Once the call ran the request is over: the next notification speaks for itself.
        book.Apply(Hook("PostToolUse"), At.AddMinutes(1));
        book.Apply(notification, At.AddMinutes(2));
        book.Of(AgentRows.SessionA).ShouldNotBeNull().At.ShouldBe(At.AddMinutes(2));
    }

    [Theory]
    [InlineData("Which branch?", "Which branch?")]
    [InlineData("Pick a branch.", "Pick a branch.?")]
    public void AQuestionsPermissionRequestWaitsOnTheQuestionItself(string question, string says) =>
        After(Hook("PermissionRequest", $",\"tool_name\":\"AskUserQuestion\",\"tool_input\":{{\"questions\":[{{\"question\":\"{question}\"}},{{\"question\":\"And then?\"}}]}}"),
            Hook("Notification", ",\"notification_type\":\"permission_prompt\",\"message\":\"Claude needs your permission to use AskUserQuestion\""))
            .ShouldNotBeNull().WaitingFor.ShouldBe(says);

    [Fact]
    public void AnApiErrorOrAUsageLimitStopsItUntilItWorksAgain()
    {
        After(Hook("StopFailure", ",\"error\":\"rate_limit\"")).ShouldNotBeNull().ApiError.ShouldBe("rate_limit");
        After(Hook("Notification", ",\"notification_type\":\"quota_auto_resume_fired\"")).ShouldNotBeNull().ApiError.ShouldBe("usage_limit_reached");
        // The idle prompt after a stop keeps it; a new turn clears it.
        After(Hook("StopFailure", ",\"error\":\"overloaded\""), Hook("Notification", ",\"notification_type\":\"idle_prompt\"")).ShouldNotBeNull().ApiError.ShouldBe("overloaded");
        After(Hook("StopFailure", ",\"error\":\"overloaded\""), Hook("UserPromptSubmit")).ShouldNotBeNull().ApiError.ShouldBeNull();
    }

    [Fact]
    public void ASubagentsHooksAndUnknownEventsChangeNothing()
    {
        After(Hook("UserPromptSubmit"), Hook("PreToolUse", ",\"agent_id\":\"a1\",\"agent_type\":\"Explore\""), Hook("Stop", ",\"agent_id\":\"a1\"")).ShouldNotBeNull()
            .State.ShouldBe(SessionState.Working);
        After(Hook("Stop"), Hook("CwdChanged"), Hook("Notification", ",\"notification_type\":\"auth_success\"")).ShouldNotBeNull().State.ShouldBe(SessionState.Idle);
        new HookBook().Apply(JsonDocument.Parse("""{"hook_event_name":"Stop"}""").RootElement, At).ShouldBeNull();
    }
}

/// <summary>A row takes its running session's latest hook over the listing, and a stop from the transcript.</summary>
public sealed class HookRowTests : IDisposable
{
    private readonly TempProfile _profile = new();

    public void Dispose() => _profile.Dispose();

    private static ClaudeAgentRow Agent(int? pid, string? status = "idle") =>
        ClaudeAgentsJson.Parse(AgentRows.List(AgentRows.Background(AgentRows.SessionB, "x", "done", pid: pid, status: status))).ShouldNotBeNull().Single();

    [Fact]
    public void ARunningSessionsHookHasTheLastWordOnItsState()
    {
        var hook = new HookState("Notification", DateTimeOffset.UtcNow, SessionState.Waiting, "permission to use Bash", null);

        var row = SessionRowBuilder.Build(Agent(4343), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, hook);

        row.State.ShouldBe(SessionState.Waiting);
        row.WaitingFor.ShouldBe("permission to use Bash");
        row.Asking.ShouldBeNull();

        // The hook's call is the row's Asking before any transcript is read.
        SessionRowBuilder.Build(Agent(4343), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, hook with { Event = "PermissionRequest", Asking = "Bash: dotnet test" })
            .Asking.ShouldBe("Bash: dotnet test");
        // A session whose process is gone is the listing's, whatever its last hook said.
        SessionRowBuilder.Build(Agent(null, status: null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, hook).State.ShouldBe(SessionState.Ended);
    }

    [Theory]
    [InlineData("busy", 11, SessionState.Working)]
    [InlineData("shell", 11, SessionState.Working)]
    [InlineData("waiting", 600, SessionState.Waiting)]
    [InlineData("busy", 9, SessionState.Waiting)]
    public void APermissionPromptThatHasEndedGivesWayToTheListing(string listed, int seconds, SessionState state)
    {
        var at = new DateTimeOffset(2026, 10, 19, 6, 0, 0, TimeSpan.Zero);
        var hook = new HookState("PermissionRequest", at, SessionState.Waiting, "permission to use Bash", null, Asking: "Bash: rm -rf build");

        var row = SessionRowBuilder.Build(Agent(4343, listed), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, hook, now: at.AddSeconds(seconds));

        row.State.ShouldBe(state);
        (row.WaitingFor, row.Asking, row.WaitingSince).ShouldBe(state == SessionState.Waiting
            ? ("permission to use Bash", "Bash: rm -rf build", at)
            : ((string?)null, (string?)null, (DateTimeOffset?)null));
    }

    [Fact]
    public void ASessionEndHookWithNoProcessSaysWhyItEndedWithTheHooksReason()
    {
        var withReason = new HookBook();
        withReason.Apply(HookBookTests.HookOf("SessionEnd", ",\"reason\":\"logout\""), DateTimeOffset.UtcNow);
        var hook = withReason.Of(AgentRows.SessionA).ShouldNotBeNull();
        hook.EndReason.ShouldBe("logout");

        SessionRowBuilder.Build(Agent(null, status: null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, hook).EndedBecause.ShouldBe("session ended (logout)");
        SessionRowBuilder.Build(Agent(null, status: null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc,
            hook with { EndReason = null }).EndedBecause.ShouldBe("session ended");
        // Live again: nothing to say.
        SessionRowBuilder.Build(Agent(4343), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, hook).EndedBecause.ShouldBeNull();
    }

    [Fact]
    public void AListingThatSaysDoneOrFailedWithNoProcessSaysSo()
    {
        SessionRowBuilder.Build(Agent(null, status: null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc).EndedBecause
            .ShouldBe("Claude Code lists it as done with no process");
    }

    [Fact]
    public void AnEndHookDoesNotEndASessionWhoseProcessRuns()
    {
        // A watchtower resumed in place sent its SessionEnd while the resumed process ran on.
        var ended = new HookState("SessionEnd", DateTimeOffset.UtcNow, SessionState.Ended, null, null);

        SessionRowBuilder.Build(Agent(4343), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, ended).State.ShouldBe(SessionState.Idle);
        SessionRowBuilder.Build(Agent(null, status: null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, ended).State.ShouldBe(SessionState.Ended);
    }

    [Fact]
    public void AUsageLimitInTheTranscriptStopsTheRowUntilARealReply()
    {
        var path = _profile.TranscriptPath(AgentRows.SessionB);
        File.WriteAllText(path,
            """{"type":"assistant","uuid":"u1","timestamp":"2026-10-18T11:00:00Z","message":{"id":"m1","model":"claude-opus-5-5","usage":{"input_tokens":10,"output_tokens":5}}}""" + "\n" +
            """{"type":"assistant","uuid":"u2","timestamp":"2026-10-18T11:59:28Z","message":{"id":"m2","model":"<synthetic>","content":[{"type":"text","text":"You've hit your session limit"}]},"apiError":"usage_limit_reached","apiErrorParams":{"rate_limit_info":{"status":"rejected","resetsAt":1792324800,"rateLimitType":"five_hour"}}}""" + "\n");
        var transcripts = new SessionTranscripts(_profile.Profile, AgentRows.SessionB);

        var row = SessionRowBuilder.Build(Agent(4343), transcripts.Refresh(), null, null, SessionRoleInfo.AdHoc);

        row.ApiError.ShouldBe("usage_limit_reached");
        row.ApiErrorResetsAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(1792324800));
        row.Model.ShouldBe("claude-opus-5-5");

        File.AppendAllText(path, """{"type":"assistant","uuid":"u3","timestamp":"2026-10-18T13:01:00Z","message":{"id":"m3","model":"claude-opus-5-5","usage":{"input_tokens":12,"output_tokens":5}}}""" + "\n");
        SessionRowBuilder.Build(Agent(4343), transcripts.Refresh(), null, null, SessionRoleInfo.AdHoc).ApiError.ShouldBeNull();
    }
}

/// <summary>The installer: pilot's hooks in a settings file, idempotent, beside whatever else is there, and out again.</summary>
public sealed class HookInstallerTests
{
    private const string Node = @"C:\Program Files\pilot\pilot-node.exe";

    private const string Theirs = """
        {
          "model": "opus",
          "hooks": {
            "Stop": [ { "hooks": [ { "type": "command", "command": "notify-send done" } ] } ],
            "PreToolUse": [ { "matcher": "Bash", "hooks": [ { "type": "command", "command": "guard.sh" } ] } ]
          }
        }
        """;

    private static JsonObject Parsed(string text) => JsonNode.Parse(text).ShouldNotBeNull().AsObject();

    [Fact]
    public void InstallAddsAnExecFormHookPerEventAsyncButStopAndPermissionRequestAndKeepsEverythingElse()
    {
        var installed = Parsed(HookCommands.Install(Theirs, Node, socket: null));

        installed["model"].ShouldNotBeNull().GetValue<string>().ShouldBe("opus");
        var hooks = installed["hooks"].ShouldNotBeNull().AsObject();
        hooks.Select(h => h.Key).ShouldBe(HookCommands.Events, ignoreOrder: true);
        foreach (var name in HookCommands.Events)
        {
            var ours = hooks[name].ShouldNotBeNull().AsArray().Select(e => e.ShouldNotBeNull()["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull()).Single(h => h["command"].ShouldNotBeNull().GetValue<string>() == Node);
            ours["args"].ShouldNotBeNull().AsArray().Select(a => a.ShouldNotBeNull().GetValue<string>()).ShouldBe(["hook"]);
            // Stop and PermissionRequest wait for the node's answer, as an async hook's is never read; every other event runs async.
            if (name is "Stop" or "PermissionRequest")
            {
                ours.AsObject().ContainsKey("async").ShouldBeFalse();
            }
            else
            {
                ours["async"].ShouldNotBeNull().GetValue<bool>().ShouldBeTrue();
            }
        }
        // Theirs stay, in their place.
        hooks["Stop"].ShouldNotBeNull()[0].ShouldNotBeNull()["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull()["command"].ShouldNotBeNull().GetValue<string>().ShouldBe("notify-send done");
        hooks["PreToolUse"].ShouldNotBeNull()[0].ShouldNotBeNull()["matcher"].ShouldNotBeNull().GetValue<string>().ShouldBe("Bash");
        hooks["Stop"].ShouldNotBeNull().AsArray().Last().ShouldNotBeNull().AsObject().ContainsKey("matcher").ShouldBeFalse();
        hooks["PreToolUse"].ShouldNotBeNull().AsArray().Last().ShouldNotBeNull()["matcher"].ShouldNotBeNull().GetValue<string>().ShouldBe("*");
    }

    [Fact]
    public void ASecondInstallChangesNothingAndANewPathReplacesTheOld()
    {
        var once = HookCommands.Install(Theirs, Node, socket: null);

        HookCommands.Install(once, Node, socket: null).ShouldBe(once);

        var moved = Parsed(HookCommands.Install(once, @"D:\pilot\pilot-node.exe", socket: @"D:\s\node.sock"));
        var stop = moved["hooks"].ShouldNotBeNull()["Stop"].ShouldNotBeNull().AsArray().Select(e => e.ShouldNotBeNull()["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull()).ToList();
        stop.Count.ShouldBe(2);
        stop[1]["command"].ShouldNotBeNull().GetValue<string>().ShouldBe(@"D:\pilot\pilot-node.exe");
        stop[1]["args"].ShouldNotBeNull().AsArray().Select(a => a.ShouldNotBeNull().GetValue<string>()).ShouldBe(["hook", "--node-socket", @"D:\s\node.sock"]);
    }

    [Fact]
    public void AnOlderAsyncPermissionRequestEntryIsRewrittenInStepAndRemoveStillFindsIt()
    {
        // What an install before the node answered permissions wrote: async, so the node's allow was never read.
        var older = $$"""
            { "hooks": { "PermissionRequest": [ { "matcher": "*", "hooks": [ { "type": "command", "command": {{System.Text.Json.JsonSerializer.Serialize(Node)}}, "args": ["hook"], "timeout": 10, "async": true } ] } ] } }
            """;

        var updated = Parsed(HookCommands.Install(older, Node, socket: null));

        var entries = updated["hooks"].ShouldNotBeNull()["PermissionRequest"].ShouldNotBeNull().AsArray();
        var handler = entries.Single().ShouldNotBeNull()["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull().AsObject();
        handler.ContainsKey("async").ShouldBeFalse();
        handler["command"].ShouldNotBeNull().GetValue<string>().ShouldBe(Node);
        HookCommands.Install(HookCommands.Install(older, Node, socket: null), Node, socket: null).ShouldBe(HookCommands.Install(older, Node, socket: null));
        Parsed(HookCommands.Remove(HookCommands.Install(older, Node, socket: null))).ContainsKey("hooks").ShouldBeFalse();
        // The old entry alone is removed as well.
        Parsed(HookCommands.Remove(older)).ContainsKey("hooks").ShouldBeFalse();
    }

    [Fact]
    public void RemoveTakesOnlyPilotsOutAndDropsWhatItEmptied()
    {
        var removed = Parsed(HookCommands.Remove(HookCommands.Install(Theirs, Node, socket: null)));

        JsonNode.DeepEquals(removed, Parsed(Theirs)).ShouldBeTrue();
        HookCommands.Remove(Theirs).ShouldBe(Theirs);
        Parsed(HookCommands.Remove(HookCommands.Install("", Node, null))).ContainsKey("hooks").ShouldBeFalse();
        HookCommands.Remove("").ShouldBe("");
    }

    [Fact]
    public void TheCommandWritesTheFileAndSaysWhat()
    {
        var file = Path.Combine(Path.GetTempPath(), "p2h-" + Guid.NewGuid().ToString("N")[..8], "settings.json");
        var output = new StringWriter();
        try
        {
            HookCommands.Hooks(install: true, file, socket: null, Node, output, TextWriter.Null).ShouldBe(0);
            HookCommands.Hooks(install: true, file, socket: null, Node, output, TextWriter.Null).ShouldBe(0);
            HookCommands.Hooks(install: false, file, socket: null, Node, output, TextWriter.Null).ShouldBe(0);

            output.ToString().ShouldContain("installed for SessionStart");
            output.ToString().ShouldContain("already in");
            output.ToString().ShouldContain("removed");
            File.ReadAllText(file).Trim().ShouldBe("{}");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(file).ShouldNotBeNull(), recursive: true);
        }
    }
}

/// <summary>A hook posted to a live node changes its session's row on the stream.</summary>
public sealed class HookRouteTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHookPostedToTheNodeChangesTheSessionsStateOnTheStream()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        budget.CancelAfter(TimeSpan.FromSeconds(25));
        await using var events = await node.Client.OpenEventsAsync(since: null, stream: null, budget.Token);
        (await events.ReadAsync(budget.Token)).ShouldBeOfType<SnapshotEvent>();
        node.Agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "pil5-hook", "done", pid: 4343, status: "idle"));
        (await events.ReadAsync(budget.Token)).ShouldBeOfType<SessionAddedEvent>().Session.State.ShouldBe(SessionState.Idle);

        // As `pilot-node hook` sends it: the hook's stdin, untouched.
        var stdin = new MemoryStream(Encoding.UTF8.GetBytes(
            $$"""{"session_id":"{{AgentRows.SessionB}}","hook_event_name":"Notification","notification_type":"permission_prompt","message":"Claude needs your permission to use Bash","cwd":"/work"}"""));
        (await HookCommands.HookAsync(node.SocketPath, stdin, TextWriter.Null)).ShouldBe(0);

        NodeEvent? next;
        do
        {
            next = await events.ReadAsync(budget.Token);
        }
        while (next is not SessionChangedEvent);
        var changed = ((SessionChangedEvent)next).Session;
        changed.State.ShouldBe(SessionState.Waiting);
        changed.WaitingFor.ShouldBe("Claude needs your permission to use Bash");
    }

    [Fact]
    public async Task TheHookCommandIsFailOpenWithNoNode()
    {
        var socket = Path.Combine(Path.GetTempPath(), "p2h-" + Guid.NewGuid().ToString("N")[..8] + ".sock");

        var output = new StringWriter();

        (await HookCommands.HookAsync(socket, new MemoryStream("{}"u8.ToArray()), output)).ShouldBe(0);
        (await HookCommands.HookAsync(null, new MemoryStream("not json"u8.ToArray()), output)).ShouldBe(0);
        // A Stop with no node to ask is let through: nothing printed, so nothing blocks it.
        (await HookCommands.HookAsync(socket, new MemoryStream(Encoding.UTF8.GetBytes(
            $$"""{"session_id":"{{AgentRows.SessionA}}","hook_event_name":"Stop","cwd":"/work","stop_hook_active":false}""")), output)).ShouldBe(0);
        output.ToString().ShouldBeEmpty();
    }
}
