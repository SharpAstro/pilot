using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Sessions;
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
        JsonNode.Parse(text).ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsObject().SelectMany(e => e.Value.ShouldNotBeNull().AsArray())
            .SelectMany(e => e.ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsArray()).Select(h => h.ShouldNotBeNull().AsObject());

    private static string Url(string route, int port = Port) => $"http://127.0.0.1:{port}{route}";

    [Fact]
    public void AfterAnInstallTheOnlyCommandHandlerIsSessionStartsAndTheRestAreHttpWithTheTokenAndNoAsync()
    {
        var installed = Both(Theirs);
        var hooks = JsonNode.Parse(installed).ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsObject();

        var commands = hooks.SelectMany(e => e.Value.ShouldNotBeNull().AsArray().SelectMany(x => x.ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsArray().Select(h => (Event: e.Key, Handler: h.ShouldNotBeNull().AsObject()))))
            .Where(p => p.Handler["type"].ShouldNotBeNull().GetValue<string>() == "command").ToList();
        commands.Select(c => c.Event).ShouldBe(["Stop", "SessionStart"], ignoreOrder: true);
        commands.Single(c => c.Event == "SessionStart").Handler["args"].ShouldNotBeNull()[0].ShouldNotBeNull().GetValue<string>().ShouldBe("hook");

        foreach (var name in HookCommands.Events.Where(n => n != "SessionStart"))
        {
            var http = hooks[name].ShouldNotBeNull().AsArray().SelectMany(e => e.ShouldNotBeNull()["hooks"].ShouldNotBeNull().AsArray()).Select(h => h.ShouldNotBeNull().AsObject())
                .Single(h => h["type"].ShouldNotBeNull().GetValue<string>() == "http" && h["url"].ShouldNotBeNull().GetValue<string>() == Url(NodeWire.HooksRoute));
            http["headers"].ShouldNotBeNull()["Authorization"].ShouldNotBeNull().GetValue<string>().ShouldBe("Bearer " + Token);
            // The node holds a PermissionRequest until the person answers its card (pilot #2243), so that entry alone may run for the hold.
            http["timeout"].ShouldNotBeNull().GetValue<int>().ShouldBe(name == "PermissionRequest" ? 12 * 60 * 60 : 2);
            http.ContainsKey("async").ShouldBeFalse();
        }

        var guard = hooks["PreToolUse"].ShouldNotBeNull().AsArray().Single(e => e.ShouldNotBeNull()["matcher"].ShouldNotBeNull().GetValue<string>() == "Bash|PowerShell|Monitor|Grep|Glob|Read").ShouldNotBeNull()["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull().AsObject();
        guard["url"].ShouldNotBeNull().GetValue<string>().ShouldBe(Url(NodeWire.HooksGuardRoute));
        guard["headers"].ShouldNotBeNull()["X-Pilot-Session"].ShouldNotBeNull().GetValue<string>().ShouldBe("$PILOT_SESSION");
        guard["allowedEnvVars"].ShouldNotBeNull()[0].ShouldNotBeNull().GetValue<string>().ShouldBe("PILOT_SESSION");
        guard["timeout"].ShouldNotBeNull().GetValue<int>().ShouldBe(5);
    }

    [Fact]
    public void AnOlderCommandInstallIsReplacedInPlaceAndASecondInstallChangesNothing()
    {
        var older = MergeGuard.Install(HookCommands.Install(Theirs, Node, null), Node);

        var updated = Both(older);

        Handlers(updated).Count(h => h["type"].ShouldNotBeNull().GetValue<string>() == "command" && h["command"].ShouldNotBeNull().GetValue<string>() == Node).ShouldBe(1);
        Handlers(updated).Count(h => h["args"]?[0]?.GetValue<string>() == "merge-guard").ShouldBe(0);
        Both(updated).ShouldBeSameAs(updated);
        HookCommands.Install(updated, Node, null, Port, Token).ShouldBe(updated);
    }

    /// <summary>The guard of a node that read fewer tools: the same handler under an older matcher, which the checklist reports and an install widens where it stands.</summary>
    [Fact]
    public void AnOlderHttpGuardOnFewerToolsIsReplacedByOneForEveryToolItReads()
    {
        var older = Both(Theirs).Replace("\"Bash|PowerShell|Monitor|Grep|Glob|Read\"", "\"Bash|PowerShell|Monitor\"");
        MergeGuard.Installed(older, Node, Port, Token).ShouldBeFalse();
        var check = Check(Setup(older).Setup, "Merge guard");
        check.Fix.ShouldBe("Install merge guard");
        check.Line.ShouldContain("wide searches by Grep, Glob and Read are not refused");

        var updated = MergeGuard.Install(older, Node, Port, Token);

        MergeGuard.Installed(updated, Node, Port, Token).ShouldBeTrue();
        Handlers(updated).Count(h => h["url"]?.GetValue<string>() == Url(NodeWire.HooksGuardRoute)).ShouldBe(1);
        updated.ShouldContain("\"Bash|PowerShell|Monitor|Grep|Glob|Read\"");
        updated.ShouldNotContain("\"Bash|PowerShell|Monitor\"");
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

    private (NodeSetup Setup, string Settings) Setup(string text, Func<bool>? serving = null, bool shared = false)
    {
        var settings = Path.Combine(_root, ".claude", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings).ShouldNotBeNull());
        File.WriteAllText(settings, text);
        var setup = new NodeSetup(new NodeOptions(NodeSocket.Resolve(null), _root, HooksPort: Port, Shared: shared), Node, Path.Combine(_root, ".claude"))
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
    public async Task AnOlderPilotsShortPermissionRequestHookIsSaidAsThatAndReplaced()
    {
        var (setup, settings) = Setup(Both(Theirs));
        var held = $"\"timeout\": {(int)SessionAsks.HookTimeout.TotalSeconds}";
        var text = File.ReadAllText(settings);
        text.ShouldContain(held);
        File.WriteAllText(settings, text.Replace(held, "\"timeout\": 2", StringComparison.Ordinal));

        var hooks = Check(setup, "Claude Code hooks");
        (hooks.Ok, hooks.Fix).ShouldBe((false, "Replace hooks"));
        hooks.Line.ShouldContain("PermissionRequest");
        hooks.Line.ShouldNotContain("are not in");

        (await setup.FixAsync(NodeSetup.HooksKey, TestContext.Current.CancellationToken)).ShouldBeNull();
        Check(setup, "Claude Code hooks").Ok.ShouldBeTrue();

        File.WriteAllText(settings, HookCommands.Remove(File.ReadAllText(settings)));
        Check(setup, "Claude Code hooks").Line.ShouldContain("are not in");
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
    public async Task WhereOthersHaveAnAccountTheHooksAreCommandsAndHttpOnesAreReported()
    {
        var (setup, settings) = Setup(Both(Theirs), shared: true);

        var held = Check(setup, "Claude Code hooks");
        (held.Ok, held.Fix).ShouldBe((false, "Replace hooks"));
        held.Line.ShouldContain("others have an account on this computer");
        var guard = Check(setup, "Merge guard");
        (guard.Ok, guard.Fix).ShouldBe((false, "Install merge guard"));
        guard.Line.ShouldContain("others have an account on this computer");

        (await setup.FixAsync(NodeSetup.HooksKey, TestContext.Current.CancellationToken)).ShouldBeNull();
        (await setup.FixAsync(NodeSetup.MergeGuardKey, TestContext.Current.CancellationToken)).ShouldBeNull();

        (Check(setup, "Claude Code hooks").Ok, Check(setup, "Merge guard").Ok).ShouldBe((true, true));
        var text = File.ReadAllText(settings);
        text.ShouldNotContain($"127.0.0.1:{Port}");
        text.ShouldNotContain(Token);
    }

    [Fact]
    public void TheDesignerSettingsAreAnHttpEntryToTheHooksRoute()
    {
        var settings = JsonNode.Parse(HookCommands.DesignerSettings(Node, null, Port, Token)).ShouldNotBeNull();
        settings["remoteControlAtStartup"].ShouldNotBeNull().GetValue<bool>().ShouldBeFalse();
        var entry = settings["hooks"].ShouldNotBeNull()["PreToolUse"].ShouldNotBeNull()[0].ShouldNotBeNull();
        var handler = entry["hooks"].ShouldNotBeNull()[0].ShouldNotBeNull();
        handler["type"].ShouldNotBeNull().GetValue<string>().ShouldBe("http");
        handler["url"].ShouldNotBeNull().GetValue<string>().ShouldBe(Url(NodeWire.HooksRoute));
        handler["headers"].ShouldNotBeNull()["Authorization"].ShouldNotBeNull().GetValue<string>().ShouldBe("Bearer " + Token);
        handler.AsObject().ContainsKey("async").ShouldBeFalse();
    }
}
