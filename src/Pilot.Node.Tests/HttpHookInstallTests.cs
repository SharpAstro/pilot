using System.Text.Json.Nodes;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Claude Code's hooks as HTTP hooks to the node (#1811): what an install writes, replaces and removes, and what the checks say.</summary>
public sealed class HttpHookInstallTests : IDisposable
{
    private const string Node = "/opt/pilot/pilot-node";
    private const int Port = NodeWire.DefaultHooksPort;
    private const string Token = "0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string Theirs = """
        { "model": "opus", "hooks": { "Stop": [ { "hooks": [ { "type": "command", "command": "notify-send done" } ] } ] } }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "http-hooks-" + Guid.NewGuid().ToString("N"));

    public HttpHookInstallTests()
    {
        Directory.CreateDirectory(_root);
        // The node's own token, so the setup checks compare against the one the installs here write.
        File.WriteAllText(Path.Combine(_root, HookHttp.TokenFile), Token);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private static string Both(string text, int port = Port, string token = Token) =>
        MergeGuard.Install(HookCommands.Install(text, Node, null, port, token), Node, port, token);

    private static IEnumerable<JsonObject> Handlers(string text) =>
        JsonNode.Parse(text)!["hooks"]!.AsObject().SelectMany(e => e.Value!.AsArray())
            .SelectMany(e => e!["hooks"]!.AsArray()).Select(h => h!.AsObject());

    private static string Url(string route, int port = Port) => $"http://127.0.0.1:{port}{route}";

    [Fact]
    public void AfterAnInstallTheOnlyCommandHandlerIsSessionStartsAndTheRestAreHttpWithTheTokenAndNoAsync()
    {
        var installed = Both(Theirs);
        var hooks = JsonNode.Parse(installed)!["hooks"]!.AsObject();

        var commands = hooks.SelectMany(e => e.Value!.AsArray().SelectMany(x => x!["hooks"]!.AsArray().Select(h => (Event: e.Key, Handler: h!.AsObject()))))
            .Where(p => p.Handler["type"]!.GetValue<string>() == "command").ToList();
        commands.Select(c => c.Event).ShouldBe(["Stop", "SessionStart"], ignoreOrder: true);
        commands.Single(c => c.Event == "SessionStart").Handler["args"]![0]!.GetValue<string>().ShouldBe("hook");

        foreach (var name in HookCommands.Events.Where(n => n != "SessionStart"))
        {
            var http = hooks[name]!.AsArray().SelectMany(e => e!["hooks"]!.AsArray()).Select(h => h!.AsObject())
                .Single(h => h["type"]!.GetValue<string>() == "http" && h["url"]!.GetValue<string>() == Url(NodeWire.HooksRoute));
            http["headers"]!["Authorization"]!.GetValue<string>().ShouldBe("Bearer " + Token);
            http["timeout"]!.GetValue<int>().ShouldBe(2);
            http.ContainsKey("async").ShouldBeFalse();
        }

        var guard = hooks["PreToolUse"]!.AsArray().Single(e => e!["matcher"]!.GetValue<string>() == "Bash|PowerShell")!["hooks"]![0]!.AsObject();
        guard["url"]!.GetValue<string>().ShouldBe(Url(NodeWire.HooksGuardRoute));
        guard["headers"]!["X-Pilot-Session"]!.GetValue<string>().ShouldBe("$PILOT_SESSION");
        guard["allowedEnvVars"]![0]!.GetValue<string>().ShouldBe("PILOT_SESSION");
        guard["timeout"]!.GetValue<int>().ShouldBe(5);
    }

    [Fact]
    public void AnOlderCommandInstallIsReplacedInPlaceAndASecondInstallChangesNothing()
    {
        var older = MergeGuard.Install(HookCommands.Install(Theirs, Node, null), Node);

        var updated = Both(older);

        Handlers(updated).Count(h => h["type"]!.GetValue<string>() == "command" && h["command"]!.GetValue<string>() == Node).ShouldBe(1);
        Handlers(updated).Count(h => h["args"]?[0]?.GetValue<string>() == "merge-guard").ShouldBe(0);
        Both(updated).ShouldBeSameAs(updated);
        HookCommands.Install(updated, Node, null, Port, Token).ShouldBe(updated);
    }

    [Fact]
    public void RemoveTakesOutBothKindsAndLeavesOtherToolsHooks()
    {
        JsonNode.DeepEquals(JsonNode.Parse(MergeGuard.Remove(HookCommands.Remove(Both(Theirs)))), JsonNode.Parse(Theirs)).ShouldBeTrue();
        var older = MergeGuard.Install(HookCommands.Install(Theirs, Node, null), Node);
        JsonNode.DeepEquals(JsonNode.Parse(MergeGuard.Remove(HookCommands.Remove(older))), JsonNode.Parse(Theirs)).ShouldBeTrue();
        // Another tool's hook on a loopback URL of its own path stays.
        var other = """{ "hooks": { "Stop": [ { "hooks": [ { "type": "http", "url": "http://127.0.0.1:9000/other" } ] } ] } }""";
        JsonNode.DeepEquals(JsonNode.Parse(MergeGuard.Remove(HookCommands.Remove(Both(other)))), JsonNode.Parse(other)).ShouldBeTrue();
    }

    [Fact]
    public void ANewTokenOrPortReplacesTheOldEntry()
    {
        var once = Both(Theirs);
        var token = new string('f', 40);

        var newToken = Both(once, Port, token);
        Handlers(newToken).Count(h => h["url"]?.GetValue<string>() == Url(NodeWire.HooksRoute)).ShouldBe(HookCommands.Events.Count - 1);
        newToken.ShouldNotContain(Token);

        var newPort = Both(once, 47999);
        newPort.ShouldNotContain($":{Port}/");
        Handlers(newPort).Count(h => h["url"]?.GetValue<string>() == Url(NodeWire.HooksGuardRoute, 47999)).ShouldBe(1);
    }

    private (NodeSetup Setup, string Settings) Setup(string text, Func<bool>? serving = null)
    {
        var settings = Path.Combine(_root, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        File.WriteAllText(settings, text);
        var setup = new NodeSetup(new NodeOptions(NodeSocket.Resolve(null), _root, HooksPort: Port), Node, Path.Combine(_root, ".claude"))
        {
            SettingsFile = settings,
            FindRunawayAgent = () => null,
            Run = (_, _, _) => (1, ""),
            HooksServing = serving ?? (() => true),
            // Its checklist reads the start at logon: from fake Run values, so no registry or systemd unit of this machine is read or written.
            Runs = new AutostartTests.FakeRuns(),
            RunKeyApplies = true,
            StartsNodeNow = false,
        };
        return (setup, settings);
    }

    private static SetupCheck Check(NodeSetup setup, string title) => setup.Checks().Single(c => c.Title == title);

    [Fact]
    public async Task TheChecksReportCommandHooksAsOnesToReplaceAndPassAfterTheirFix()
    {
        var (setup, settings) = Setup(MergeGuard.Install(HookCommands.Install(Theirs, Node, null), Node));

        var hooks = Check(setup, "Claude Code hooks");
        (hooks.Ok, hooks.Fix).ShouldBe((false, "Replace hooks"));
        hooks.Line.ShouldContain("every tool call");
        var guard = Check(setup, "Merge guard");
        (guard.Ok, guard.Fix).ShouldBe((false, "Install merge guard"));

        (await setup.FixAsync(NodeSetup.HooksKey, TestContext.Current.CancellationToken)).ShouldBeNull();
        (await setup.FixAsync(NodeSetup.MergeGuardKey, TestContext.Current.CancellationToken)).ShouldBeNull();

        Check(setup, "Claude Code hooks").Ok.ShouldBeTrue();
        Check(setup, "Merge guard").Ok.ShouldBeTrue();
        File.ReadAllText(settings).ShouldContain(Url(NodeWire.HooksRoute));
    }

    [Fact]
    public void AllowedHttpHookUrlsWithoutTheHooksUrlIsReportedAndWithItIsNot()
    {
        var (blocked, _) = Setup("""{ "allowedHttpHookUrls": ["https://example.com/*"] }""");
        Check(blocked, "Claude Code hooks").Line.ShouldContain("allowedHttpHookUrls");
        Check(blocked, "Claude Code hooks").Ok.ShouldBeFalse();
        Check(blocked, "Merge guard").Line.ShouldContain("allowedHttpHookUrls");

        var allowed = Both("""{ "allowedHttpHookUrls": ["http://127.0.0.1:47733/*"] }""");
        var (setup, _) = Setup(allowed);
        Check(setup, "Claude Code hooks").Ok.ShouldBeTrue();
        Check(setup, "Merge guard").Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task WhenTheNodeCouldNotBindItsPortTheHooksStayCommandsAndHttpOnesAreReported()
    {
        var (setup, settings) = Setup(Both(Theirs), serving: () => false);

        var stuck = Check(setup, "Claude Code hooks");
        (stuck.Ok, stuck.Fix).ShouldBe((false, "Replace hooks"));
        stuck.Line.ShouldContain("another program holds it");

        (await setup.FixAsync(NodeSetup.HooksKey, TestContext.Current.CancellationToken)).ShouldBeNull();

        Check(setup, "Claude Code hooks").Ok.ShouldBeTrue();
        Handlers(File.ReadAllText(settings)).Count(h => h["url"]?.GetValue<string>() == Url(NodeWire.HooksRoute)).ShouldBe(0);
    }

    [Fact]
    public void TheDesignerSettingsAreAnHttpEntryToTheHooksRoute()
    {
        var entry = JsonNode.Parse(HookCommands.DesignerSettings(Node, null, Port, Token))!["hooks"]!["PreToolUse"]![0]!;
        var handler = entry["hooks"]![0]!;
        handler["type"]!.GetValue<string>().ShouldBe("http");
        handler["url"]!.GetValue<string>().ShouldBe(Url(NodeWire.HooksRoute));
        handler["headers"]!["Authorization"]!.GetValue<string>().ShouldBe("Bearer " + Token);
        handler.AsObject().ContainsKey("async").ShouldBeFalse();
    }
}
