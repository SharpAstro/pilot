using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// A resume of a session Claude Code has no respawn flags for (a compaction's continuation) carries the options the node
/// started it with, so it wakes on its own model and not the person's default; one with flags on file is resumed plainly.
/// Run on an in-memory node, a fake delivery and a temp profile, never the live node.
/// </summary>
public sealed class ResumeOptionsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly SessionTracker _tracker;
    private readonly FakeSessionDelivery _delivery;
    private readonly StartOptionsBook _book = new StartOptionsBook();
    private readonly SessionMessenger _messenger;

    public ResumeOptionsTests()
    {
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);
        _delivery = new FakeSessionDelivery(_agents);
        _messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book);
    }

    public void Dispose() => _profile.Dispose();

    private const string McpFile = "/d/mcp.json";

    private const string Off = "--settings {\"remoteControlAtStartup\":false}";

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    public static TheoryData<string, WorkerStart, string> Roles => new()
    {
        { "watchtower", new WorkerStart("de1-watchtower", "/data/watchtower", null, "b", "sonnet", "low", RemoteControl: true, DisallowedTools: ["AskUserQuestion"], McpConfig: McpFile),
            "--remote-control -n de1-watchtower --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort low --disallowedTools AskUserQuestion" },
        { "worker, attempt 1", new WorkerStart("de1-pil1-worker", "/r/pilot", "pil1", "b", "sonnet", "medium", McpConfig: McpFile),
            "-n de1-pil1-worker --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort medium " + Off },
        { "worker, ladder step", new WorkerStart("de1-pil1-worker", "/r/pilot", "pil1", "b", "opus", "high", McpConfig: McpFile),
            "-n de1-pil1-worker --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model opus --effort high " + Off },
        { "planner", new WorkerStart("de1-pil1-planner", "/r/pilot", "pil1", "b", "opus", "high", McpConfig: McpFile),
            "-n de1-pil1-planner --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model opus --effort high " + Off },
        { "reviewer, standard", new WorkerStart("de1-pil1-review", "/r/pilot", "pil1", "b", "sonnet", "medium", McpConfig: McpFile),
            "-n de1-pil1-review --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort medium " + Off },
        { "reviewer, deep", new WorkerStart("de1-pil1-review", "/r/pilot", "pil1", "b", "opus", "xhigh", McpConfig: McpFile),
            "-n de1-pil1-review --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model opus --effort xhigh " + Off },
        { "validator", new WorkerStart("de1-pil1-validator", "/r/pilot", "pil1", "b", "sonnet", "low", McpConfig: McpFile),
            "-n de1-pil1-validator --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort low " + Off },
        { "fixer", new WorkerStart("de1-pr7-fix-1", "/r/pilot", "pr7", "b", "sonnet", "high", McpConfig: McpFile),
            "-n de1-pr7-fix-1 --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort high " + Off },
        { "investigator", new WorkerStart("de1-investigator", "/data/investigator", null, "b", "opus", "high", McpConfig: McpFile),
            "-n de1-investigator --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model opus --effort high " + Off },
        { "designer, inline settings", new WorkerStart("de1-dsn1-designer", "/d/designs/DSN-1", null, "b", "sonnet", "medium", McpConfig: McpFile, Settings: """{"hooks":{}}"""),
            "-n de1-dsn1-designer --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort medium --settings {\"hooks\":{},\"remoteControlAtStartup\":false}" },
        { "designer, settings file", new WorkerStart("de1-dsn1-designer", "/d/designs/DSN-1", null, "b", "sonnet", "medium", McpConfig: McpFile, Settings: "/d/designer-settings.json"),
            "-n de1-dsn1-designer --permission-mode auto --strict-mcp-config --mcp-config /d/mcp.json --autocompact auto --model sonnet --effort medium --settings /d/designer-settings.json" },
    };

    private async Task<ResumeRequest> ResumeAsync(string sessionId, string name)
    {
        _agents.Json = AgentRows.List(AgentRows.Background(sessionId, name, "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        var row = _state.Sessions().Single();
        var result = await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = ["go on"], Who = "tests" }, Ct);
        result.Ok.ShouldBeTrue(result.Error);
        return _delivery.Resumes.ShouldHaveSingleItem();
    }

    private void Started(WorkerStart start, string sessionId) =>
        _book.Record(new SessionStartOptions(start.Name, sessionId[..8], [.. ClaudeWorkerLauncher.SessionArguments(start)]));

    private void RespawnFlags(string sessionId, string json)
    {
        var folder = Path.Combine(_profile.Profile.Root, "jobs", sessionId[..8]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "state.json"), json);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task ASessionWithNoRespawnFlagsIsResumedWithTheOptionsItWasStartedWith(string role, WorkerStart start, string flags)
    {
        role.ShouldNotBeEmpty();
        Started(start, AgentRows.SessionB);
        RespawnFlags(AgentRows.SessionB, """{"status":"idle"}""");

        var request = await ResumeAsync(AgentRows.SessionB, start.Name);

        ClaudeCliDelivery.ResumeArguments(request).ShouldBe(["--bg", "--resume", AgentRows.SessionB, .. flags.Split(' ')]);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public async Task ASessionWithRespawnFlagsIsResumedPlainly(string role, WorkerStart start, string flags)
    {
        role.ShouldNotBeEmpty();
        Started(start, AgentRows.SessionB);
        RespawnFlags(AgentRows.SessionB, $$"""{"respawnFlags":[{{string.Join(',', flags.Split(' ').Select(f => JsonSerializer.Serialize(f)))}}]}""");

        var request = await ResumeAsync(AgentRows.SessionB, start.Name);

        ClaudeCliDelivery.ResumeArguments(request).ShouldBe(["--bg", "--resume", AgentRows.SessionB]);
    }

    /// <summary>
    /// Flags on file that lost the name or model the session was started with are not its options: SE1's watchtower, resumed
    /// plainly, came back as a copy whose flags were only <c>--model opus[1m]</c>, unnamed (2026-10-31). It is resumed with the
    /// options it was started with.
    /// </summary>
    [Theory]
    [MemberData(nameof(Roles))]
    public async Task ASessionWhoseFlagsOnFileLostItsNameOrModelIsResumedWithTheOptionsItWasStartedWith(string role, WorkerStart start, string flags)
    {
        role.ShouldNotBeEmpty();
        Started(start, AgentRows.SessionB);
        RespawnFlags(AgentRows.SessionB, """{"respawnFlags":["--model","opus[1m]"]}""");

        var request = await ResumeAsync(AgentRows.SessionB, start.Name);

        ClaudeCliDelivery.ResumeArguments(request).ShouldBe(["--bg", "--resume", AgentRows.SessionB, .. flags.Split(' ')]);
    }

    [Theory]
    [MemberData(nameof(Roles))]
    public void EveryStartHasOneSettingsWithRemoteControlOffUnlessItAskedForIt(string role, WorkerStart start, string flags)
    {
        role.ShouldNotBeEmpty();
        var args = ClaudeWorkerLauncher.SessionArguments(start);

        args.ShouldBe(flags.Split(' '));
        args.Count(a => a == "--settings").ShouldBe(start.RemoteControl ? 0 : 1);
    }

    /// <summary>Flags on file that keep the name, model and MCP config but lost <c>--settings</c> would resume a session with the person's own Remote Control setting.</summary>
    [Theory]
    [MemberData(nameof(Roles))]
    public async Task ASessionWhoseFlagsOnFileLostItsSettingsIsResumedWithThem(string role, WorkerStart start, string flags)
    {
        role.ShouldNotBeEmpty();
        Started(start, AgentRows.SessionB);
        var kept = flags.Split(' ').ToList();
        var at = kept.IndexOf("--settings");
        if (at >= 0)
        {
            kept.RemoveRange(at, 2);
        }
        RespawnFlags(AgentRows.SessionB, JsonSerializer.Serialize(new Dictionary<string, List<string>> { ["respawnFlags"] = kept }));

        var args = ClaudeCliDelivery.ResumeArguments(await ResumeAsync(AgentRows.SessionB, start.Name));

        // The watchtower has no --settings to lose.
        args.ShouldBe(at < 0 ? ["--bg", "--resume", AgentRows.SessionB] : ["--bg", "--resume", AgentRows.SessionB, .. flags.Split(' ')]);
    }

    /// <summary>Flags on file from before the lean MCP config (no strict config, or no config file) are not the options: it is resumed with the full ones.</summary>
    [Theory]
    [InlineData("""{"respawnFlags":["-n","de1-pil1-worker","--model","sonnet","--permission-mode","auto"]}""")]
    [InlineData("""{"respawnFlags":["-n","de1-pil1-worker","--model","sonnet","--strict-mcp-config"]}""")]
    public async Task ASessionWhoseFlagsOnFilePredateTheMcpConfigIsResumedWithTheFullOptions(string state)
    {
        var start = new WorkerStart("de1-pil1-worker", "/r/pilot", "pil1", "b", "sonnet", "medium", McpConfig: McpFile);
        Started(start, AgentRows.SessionB);
        RespawnFlags(AgentRows.SessionB, state);

        var request = await ResumeAsync(AgentRows.SessionB, start.Name);

        var args = ClaudeCliDelivery.ResumeArguments(request);
        args.ShouldContain("--strict-mcp-config");
        args.SkipWhile(a => a != "--mcp-config").Skip(1).First().ShouldBe(McpFile);
        args.SkipWhile(a => a != "--autocompact").Skip(1).First().ShouldBe("auto");
    }

    /// <summary>
    /// A designer's guard hook comes in <c>--settings</c> (PIL1151): flags on file without it would resume the designer unguarded, so it is
    /// resumed with the options it was started with; flags that keep it resume plainly.
    /// </summary>
    [Fact]
    public async Task ADesignerWhoseFlagsOnFileLostItsGuardSettingsIsResumedWithThem()
    {
        const string settings = """{"hooks":{}}""";
        var start = new WorkerStart("de1-dsn1-designer", "/d/designs/DSN-1", null, "b", "sonnet", "medium", McpConfig: McpFile) { Settings = settings };
        Started(start, AgentRows.SessionB);
        RespawnFlags(AgentRows.SessionB, """{"respawnFlags":["-n","de1-dsn1-designer","--model","sonnet","--strict-mcp-config","--mcp-config","/d/mcp.json"]}""");

        var args = ClaudeCliDelivery.ResumeArguments(await ResumeAsync(AgentRows.SessionB, start.Name));

        args.SkipWhile(a => a != "--settings").Skip(1).First().ShouldBe("""{"hooks":{},"remoteControlAtStartup":false}""");
    }

    [Fact]
    public async Task ACompactionsContinuationFindsTheOptionsOfTheSessionItContinues()
    {
        var start = new WorkerStart("de1-watchtower", "/data/watchtower", null, "b", "sonnet", "low", RemoteControl: true, McpConfig: McpFile);
        Started(start, AgentRows.SessionA);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "de1-watchtower", "done", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        _state.PutSession(_state.Sessions().Single() with { EarlierSessionIds = [AgentRows.SessionA] });

        var result = await _messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(AgentRows.SessionB[..8]), Args = ["go on"], Who = "tests" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        var request = _delivery.Resumes.ShouldHaveSingleItem();
        request.SessionId.ShouldBe(AgentRows.SessionB);
        ClaudeCliDelivery.ResumeArguments(request).ShouldBe(
            ["--bg", "--resume", AgentRows.SessionB, "--remote-control", "-n", "de1-watchtower", "--permission-mode", "auto", "--strict-mcp-config", "--mcp-config", "/d/mcp.json", "--autocompact", "auto", "--model", "sonnet", "--effort", "low"]);
    }

    [Fact]
    public async Task ASessionTheNodeDidNotStartIsResumedPlainly()
    {
        var request = await ResumeAsync(AgentRows.SessionC, "someone-elses");

        ClaudeCliDelivery.ResumeArguments(request).ShouldBe(["--bg", "--resume", AgentRows.SessionC]);
    }

    [Fact]
    public void ARespawnFlagsReadIsNoneForAMissingFileBrokenJsonOrNoFlags()
    {
        _profile.Profile.HasRespawnFlags(AgentRows.SessionA).ShouldBeFalse();
        RespawnFlags(AgentRows.SessionA, "{ not json");
        _profile.Profile.HasRespawnFlags(AgentRows.SessionA).ShouldBeFalse();
        RespawnFlags(AgentRows.SessionA, """{"respawnFlags":[]}""");
        _profile.Profile.HasRespawnFlags(AgentRows.SessionA).ShouldBeFalse();
        RespawnFlags(AgentRows.SessionA, """{"respawnFlags":["--model","opus"]}""");
        _profile.Profile.HasRespawnFlags(AgentRows.SessionA).ShouldBeTrue();
    }

    [Fact]
    public void TheBookKeepsItsStartsInItsFileAcrossARestart()
    {
        var file = Path.Combine(_profile.Folder, "start-options.json");
        new StartOptionsBook(file).Record(new SessionStartOptions("de1-x", "a1b2c3d4", ["-n", "de1-x", "--model", "sonnet"]));

        var found = new StartOptionsBook(file).Find([AgentRows.SessionA], []).ShouldNotBeNull();

        found.Arguments.ShouldBe(["-n", "de1-x", "--model", "sonnet"]);
        new StartOptionsBook(file).Find([], ["de1-x"]).ShouldNotBeNull().JobId.ShouldBe("a1b2c3d4");
    }
}
