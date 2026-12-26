using System.Text.Json.Nodes;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The optional <c>mcp</c> setup check: whether Claude Code has pilot's MCP server at user scope for this node's pilot binary, and its fix
/// through <c>claude mcp add</c>. Every run goes through a fake that edits a temp <c>.claude.json</c> as claude would; no real claude starts and
/// the real <c>~/.claude.json</c> is never touched.
/// </summary>
public sealed class McpCheckTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2mcp-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    private string NodePath => Path.Combine(_root, "bin", "pilot-node");

    private string Cli => Path.Combine(_root, "bin", "pilot");

    private string ClaudeJson => Path.Combine(_root, ".claude.json");

    private sealed class FakeClaude(string file)
    {
        public List<string> Calls { get; } = [];

        public bool OnPath { get; set; } = true;

        public bool AddFails { get; set; }

        public (int Exit, string Output) Run(string program, IReadOnlyList<string> args, TimeSpan budget)
        {
            if (program != "claude")
            {
                // Checks() probes netsh, dotnet, pwsh and gh through the same seam; they are none of this check's business.
                return (-1, "not found");
            }
            Calls.Add($"{program} {string.Join(' ', args)}");
            if (!OnPath)
            {
                return (-1, "not found");
            }
            var root = File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) as JsonObject ?? new JsonObject() : new JsonObject();
            var servers = root["mcpServers"] as JsonObject ?? new JsonObject();
            root["mcpServers"] = servers;
            var list = args.ToList();
            if (list is ["mcp", "remove", "--scope", "user", var name])
            {
                servers.Remove(name);
            }
            else if (list is ["mcp", "add", "--transport", "http", "--scope", "user", var httpName, var url, "--header", var header])
            {
                if (AddFails)
                {
                    // As a claude that echoed its arguments would: the setup must not pass the token on.
                    return (1, $"boom: {header}");
                }
                servers[httpName] = new JsonObject { ["type"] = "http", ["url"] = url, ["headers"] = new JsonObject { ["Authorization"] = header["Authorization: ".Length..] } };
            }
            else if (list.Count >= 8 && list[..6].SequenceEqual(["mcp", "add", "--scope", "user", list[4], "--"]))
            {
                if (AddFails)
                {
                    return (1, "boom");
                }
                var rest = new JsonArray();
                foreach (var a in list.Skip(7))
                {
                    rest.Add(a);
                }
                servers[list[4]] = new JsonObject { ["type"] = "stdio", ["command"] = list[6], ["args"] = rest, ["env"] = new JsonObject() };
            }
            else
            {
                return (2, "unknown");
            }
            File.WriteAllText(file, root.ToJsonString());
            return (0, "");
        }
    }

    private const string EndpointUrl = "http://127.0.0.1:47740/mcp";

    private const string PersonToken = "~person.0123456789abcdef";

    private NodeSetup Setup(FakeClaude claude, string? socket = null, bool cliThere = true, bool http = false) =>
        new(new NodeOptions(socket ?? NodeSocket.Resolve(null), _root), NodePath, Path.Combine(_root, ".claude"))
        {
            SettingsFile = Path.Combine(_root, ".claude", "settings.json"),
            FindRunawayAgent = () => null,
            ProgramExists = _ => cliThere,
            Run = claude.Run,
            McpEndpoint = http ? () => (EndpointUrl, PersonToken) : () => null,
        };

    /// <summary>A data folder holding the secret the node signs its tokens with, so setup reads the person's token as the node would sign it.</summary>
    private string DataWithSecret()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "data")).FullName;
        File.WriteAllText(Path.Combine(data, McpHttp.SecretFile), new string('a', 64));
        return data;
    }

    private Task<int> SetupAsync(string data, FakeClaude claude, StringWriter output, bool serves, bool check = false, string? transport = null, bool shared = false)
    {
        if (transport is not null)
        {
            File.WriteAllText(NodeSettings.PathIn(data), $$"""{ "mcp-transport": "{{transport}}" }""");
        }
        return NodeSetupCommand.RunAsync(Path.Combine(_root, "n.sock"), data, null, null, null, firewall: false, NodePath, output, TextWriter.Null, Ct, checkOnly: check,
            setupFor: (options, endpoint) => new NodeSetup(options, NodePath, Path.Combine(_root, ".claude"))
            {
                SettingsFile = Path.Combine(_root, ".claude", "settings.json"),
                SkillsFolder = Path.Combine(_root, "skills"),
                MachineFolder = Path.Combine(_root, "home"),
                FindRunawayAgent = () => null,
                AutostartEntry = () => null,
                Runs = new AutostartTests.FakeRuns(),
                RunKeyApplies = true,
                StartsNodeNow = false,
                BuddyBesideNode = () => null,
                UnitText = () => null,
                ShortcutToken = () => null,
                DefenderFolders = () => [],
                ProgramExists = _ => true,
                Run = claude.Run,
                RunElevated = (_, _) => true,
                OpenWindow = (_, _) => true,
                McpEndpoint = endpoint,
            },
            servesEndpoint: (_, _, _) => Task.FromResult(serves), shared: shared);
    }

    [Fact]
    public async Task PilotNodeSetupRegistersTheHttpEntryWithThePersonTokenAndItsCheckAgrees()
    {
        var data = DataWithSecret();
        var token = McpHttp.PersonTokenIn(data).ShouldNotBeNull();
        var claude = new FakeClaude(ClaudeJson);
        var output = new StringWriter();

        (await SetupAsync(data, claude, output, serves: true)).ShouldBe(0);

        claude.Calls.ShouldContain(c => c.StartsWith("claude mcp add --transport http --scope user pilot http://127.0.0.1:") && c.EndsWith($"--header Authorization: Bearer {token}"));
        output.ToString().ShouldNotContain(token, Case.Sensitive, "no line setup prints holds the token");
        File.ReadAllText(ClaudeJson).ShouldContain($"Bearer {token}");

        var check = new StringWriter();
        (await SetupAsync(data, claude, check, serves: true, check: true)).ShouldBe(0);
        check.ToString().ShouldContain("an http server at http://127.0.0.1:");
        check.ToString().ShouldNotContain("TODO Claude Code MCP server");
        check.ToString().ShouldNotContain(token);
    }

    [Fact]
    public async Task PilotNodeSetupKeepsTheStdioEntryWhenTheNodeServesNoEndpointOrTheSettingSaysStdioOrOthersHaveAnAccount()
    {
        var data = DataWithSecret();
        foreach (var (serves, transport, shared) in new[] { (false, (string?)null, false), (true, null, true), (true, "stdio", false) })
        {
            if (File.Exists(ClaudeJson))
            {
                File.Delete(ClaudeJson);
            }
            var claude = new FakeClaude(ClaudeJson);
            (await SetupAsync(data, claude, new StringWriter(), serves, transport: transport, shared: shared)).ShouldBe(0);

            claude.Calls.ShouldContain(c => c.StartsWith("claude mcp add --scope user pilot -- "));
            claude.Calls.ShouldNotContain(c => c.Contains("--transport http"));
        }
    }

    // What the person's settings pointed at the node's two ports before goes by its socket where others have an account, each part as its own fix writes it. The
    // settings are the default node's: one on a socket of its own leaves them.
    [Theory]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(true, "own.sock", false)]
    public async Task WhereOthersHaveAnAccountWhatNamesTheNodesPortsGoesByItsSocket(bool shared, string? socket, bool goes)
    {
        const string Token = "0123456789abcdef0123456789abcdef";
        var claude = new FakeClaude(ClaudeJson);
        var settings = Path.Combine(Directory.CreateDirectory(Path.Combine(_root, ".claude")).FullName, "settings.json");
        File.WriteAllText(settings, MergeGuard.Install(HookCommands.Install("{}", NodePath, null, NodeWire.DefaultHooksPort, Token), NodePath, NodeWire.DefaultHooksPort, Token));
        File.WriteAllText(ClaudeJson, $$"""{ "mcpServers": { "pilot": { "type": "http", "url": "{{McpHttp.UrlFor(NodeWire.DefaultMcpPort)}}", "headers": { "Authorization": "Bearer {{PersonToken}}" } } } }""");
        var before = (File.ReadAllText(settings), File.ReadAllText(ClaudeJson));
        var setup = new NodeSetup(new NodeOptions(socket is null ? NodeSocket.Resolve(null) : Path.Combine(_root, socket), _root, HooksPort: NodeWire.DefaultHooksPort, Shared: shared), NodePath, Path.Combine(_root, ".claude"))
        {
            SettingsFile = settings, ProgramExists = _ => true, Run = claude.Run, McpEndpoint = () => null, HooksServing = () => false,
        };

        var said = await setup.LeavePortsAsync(Ct);

        if (!goes)
        {
            said.ShouldBeEmpty();
            (File.ReadAllText(settings), File.ReadAllText(ClaudeJson)).ShouldBe(before);
            claude.Calls.ShouldBeEmpty();
            return;
        }
        said.Count.ShouldBe(3);
        said.ShouldAllBe(line => line.EndsWith(" go by the node's socket now"));
        File.ReadAllText(settings).ShouldNotContain("127.0.0.1");
        File.ReadAllText(settings).ShouldNotContain(Token);
        setup.HooksInstalled().ShouldBeTrue();
        setup.Checks().Single(c => c.Key == NodeSetup.MergeGuardKey).Ok.ShouldBeTrue();
        JsonNode.Parse(File.ReadAllText(ClaudeJson)).ShouldNotBeNull()["mcpServers"].ShouldNotBeNull()["pilot"].ShouldNotBeNull()["command"].ShouldNotBeNull().GetValue<string>().ShouldBe(Cli);
        (await setup.LeavePortsAsync(Ct)).ShouldBeEmpty("a second start has nothing to do");
    }

    [Fact]
    public async Task APartThatCannotGoByTheSocketIsSaid()
    {
        var claude = new FakeClaude(ClaudeJson) { OnPath = false };
        File.WriteAllText(ClaudeJson, $$"""{ "mcpServers": { "pilot": { "type": "http", "url": "{{McpHttp.UrlFor(NodeWire.DefaultMcpPort)}}" } } }""");
        var setup = new NodeSetup(new NodeOptions(NodeSocket.Resolve(null), _root, HooksPort: NodeWire.DefaultHooksPort, Shared: true), NodePath, Path.Combine(_root, ".claude"))
        {
            SettingsFile = Path.Combine(_root, ".claude", "settings.json"), ProgramExists = _ => true, Run = claude.Run, McpEndpoint = () => null,
        };

        var line = (await setup.LeavePortsAsync(Ct)).ShouldHaveSingleItem();

        line.ShouldContain("still name a loopback port: claude is not on PATH");
        File.Exists(setup.SettingsFile).ShouldBeFalse("hooks that were not there are not added");
    }

    [Fact]
    public async Task TheEndpointIsNullWithNoSecretAStdioSettingOrANodeThatDoesNotAnswer()
    {
        var data = DataWithSecret();
        var empty = Directory.CreateDirectory(Path.Combine(_root, "nosecret")).FullName;
        Task<bool> Yes(string _, string __, CancellationToken ___) => Task.FromResult(true);
        Task<bool> No(string _, string __, CancellationToken ___) => Task.FromResult(false);

        (await NodeSetupCommand.EndpointAsync(new NodeSettings(), data, Yes, Ct)).ShouldNotBeNull().Token.ShouldBe(McpHttp.PersonTokenIn(data));
        (await NodeSetupCommand.EndpointAsync(new NodeSettings(), empty, Yes, Ct)).ShouldBeNull();
        (await NodeSetupCommand.EndpointAsync(new NodeSettings { McpTransport = "stdio" }, data, Yes, Ct)).ShouldBeNull();
        (await NodeSetupCommand.EndpointAsync(new NodeSettings(), data, No, Ct)).ShouldBeNull();
    }

    private static SetupCheck McpOf(NodeSetup setup) => setup.Checks().Single(c => c.Key == NodeSetup.McpKey);

    private void WriteEntry(string json) => File.WriteAllText(ClaudeJson, $$"""{ "mcpServers": { "pilot": {{json}} } }""");

    private static string Json(string text) => System.Text.Json.JsonSerializer.Serialize(text);

    [Fact]
    public void WithNoEntryItIsOptionalNotOkAndOffersARegistration()
    {
        var check = McpOf(Setup(new FakeClaude(ClaudeJson)));
        check.Ok.ShouldBeFalse();
        check.Optional.ShouldBeTrue();
        check.Fix.ShouldBe("Register pilot's MCP server");
        check.Line.ShouldContain("not registered");
    }

    [Fact]
    public void TheRightEntryIsOk()
    {
        WriteEntry($$"""{ "type": "stdio", "command": {{Json(Cli)}}, "args": ["mcp"] }""");
        var check = McpOf(Setup(new FakeClaude(ClaudeJson)));
        check.Ok.ShouldBeTrue();
        check.Fix.ShouldBeNull();
    }

    [Fact]
    public void AnEntryForAnotherPathNamesWhatItRunsAndOffersAReplacement()
    {
        var other = Path.Combine(_root, "elsewhere", "pilot");
        WriteEntry($$"""{ "command": {{Json(other)}}, "args": ["mcp"] }""");
        var check = McpOf(Setup(new FakeClaude(ClaudeJson)));
        check.Ok.ShouldBeFalse();
        check.Fix.ShouldBe("Replace the registration");
        check.Line.ShouldContain(other);
    }

    [Fact]
    public void AnHttpEntryIsNamedAsAnotherTransport()
    {
        WriteEntry("""{ "type": "http", "url": "http://127.0.0.1:9/mcp" }""");
        var check = McpOf(Setup(new FakeClaude(ClaudeJson)));
        check.Ok.ShouldBeFalse();
        check.Line.ShouldContain("http server at http://127.0.0.1:9/mcp");
        check.Fix.ShouldBe("Replace the registration");
    }

    [Fact]
    public async Task ANodeOffTheDefaultSocketWantsTheNodeSocketArgsAndTheFixRegistersThem()
    {
        var socket = Path.Combine(_root, "other.sock");
        var claude = new FakeClaude(ClaudeJson);
        var setup = Setup(claude, socket);
        // The plain entry is not right for this node.
        WriteEntry($$"""{ "command": {{Json(Cli)}}, "args": ["mcp"] }""");
        McpOf(setup).Ok.ShouldBeFalse();

        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();

        claude.Calls.ShouldBe([
            "claude mcp remove --scope user pilot",
            $"claude mcp add --scope user pilot -- {Cli} --node-socket {socket} mcp",
        ]);
        McpOf(setup).Ok.ShouldBeTrue();
    }

    [Fact]
    public void AnUnreadableFileHasItsOwnLineAndNoFix()
    {
        File.WriteAllText(ClaudeJson, "{ not json");
        var check = McpOf(Setup(new FakeClaude(ClaudeJson)));
        check.Ok.ShouldBeFalse();
        check.Fix.ShouldBeNull();
        check.Line.ShouldContain("cannot be read");
    }

    [Fact]
    public async Task TheFixAddsWithNoRemoveWhenNothingIsThereThenASecondFixStartsNothing()
    {
        var claude = new FakeClaude(ClaudeJson);
        var setup = Setup(claude);

        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();
        claude.Calls.ShouldBe([$"claude mcp add --scope user pilot -- {Cli} mcp"]);
        McpOf(setup).Ok.ShouldBeTrue();

        claude.Calls.Clear();
        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();
        claude.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheFixReplacesAnEntryForAnotherPathRemovingItFirst()
    {
        WriteEntry($$"""{ "command": {{Json(Path.Combine(_root, "old", "pilot"))}}, "args": ["mcp"] }""");
        var claude = new FakeClaude(ClaudeJson);
        var setup = Setup(claude);

        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();

        claude.Calls.Count.ShouldBe(2);
        claude.Calls[0].ShouldBe("claude mcp remove --scope user pilot");
        McpOf(setup).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task WithClaudeMissingTheFixSaysSoAndGivesTheCommand()
    {
        var setup = Setup(new FakeClaude(ClaudeJson) { OnPath = false });
        var refusal = await setup.FixAsync(NodeSetup.McpKey, Ct);
        refusal.ShouldNotBeNull().ShouldContain("claude is not on PATH");
        refusal.ShouldContain($"claude mcp add --scope user pilot -- {Cli} mcp");
    }

    [Fact]
    public async Task WithNoPilotBinaryBesideTheNodeTheFixStartsNothing()
    {
        var claude = new FakeClaude(ClaudeJson);
        var refusal = await Setup(claude, cliThere: false).FixAsync(NodeSetup.McpKey, Ct);
        refusal.ShouldNotBeNull().ShouldContain("no pilot binary beside the node");
        claude.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAddThatFailsAfterTheRemoveSaysTheOldEntryIsGoneAndGivesTheCommand()
    {
        WriteEntry($$"""{ "command": {{Json(Path.Combine(_root, "old", "pilot"))}}, "args": ["mcp"] }""");
        var claude = new FakeClaude(ClaudeJson) { AddFails = true };
        var setup = Setup(claude);

        var refusal = await setup.FixAsync(NodeSetup.McpKey, Ct);

        refusal.ShouldNotBeNull().ShouldContain("claude mcp add failed");
        refusal.ShouldContain("already removed");
        refusal.ShouldContain($"claude mcp add --scope user pilot -- {Cli} mcp");
        McpOf(setup).Ok.ShouldBeFalse();
    }

    [Fact]
    public async Task AnUnreadableFileIsNotTouchedByTheFix()
    {
        File.WriteAllText(ClaudeJson, "{ not json");
        var claude = new FakeClaude(ClaudeJson);
        (await Setup(claude).FixAsync(NodeSetup.McpKey, Ct)).ShouldNotBeNull().ShouldContain("cannot be read");
        claude.Calls.ShouldBeEmpty();
        File.ReadAllText(ClaudeJson).ShouldBe("{ not json");
    }

    private void WriteHttpEntry(string url, string authorization) =>
        WriteEntry($$"""{ "type": "http", "url": {{Json(url)}}, "headers": { "Authorization": {{Json(authorization)}} } }""");

    [Fact]
    public void WhileTheNodeServesTheEndpointTheHttpEntryWithThePersonTokenIsTheRightOne()
    {
        WriteHttpEntry(EndpointUrl, $"Bearer {PersonToken}");
        var check = McpOf(Setup(new FakeClaude(ClaudeJson), http: true));
        check.Ok.ShouldBeTrue();
        check.Fix.ShouldBeNull();
        check.Line.ShouldContain(EndpointUrl);
        check.Line.ShouldNotContain(PersonToken);
    }

    [Fact]
    public void WhenTheNodeServesNoEndpointOrTheSettingIsStdioTheStdioEntryIsTheRightOneAndAnHttpOneIsNot()
    {
        // The default seam answers null: --local-only, a port taken, or mcp-transport stdio.
        WriteEntry($$"""{ "type": "stdio", "command": {{Json(Cli)}}, "args": ["mcp"] }""");
        McpOf(Setup(new FakeClaude(ClaudeJson))).Ok.ShouldBeTrue();
        WriteHttpEntry(EndpointUrl, $"Bearer {PersonToken}");
        var check = McpOf(Setup(new FakeClaude(ClaudeJson)));
        check.Ok.ShouldBeFalse();
        check.Fix.ShouldBe("Replace the registration");
    }

    [Fact]
    public void AStdioEntryWhenHttpIsWantedIsReplacedAndSoIsAnHttpOneWithAnotherTokenOrUrl()
    {
        WriteEntry($$"""{ "type": "stdio", "command": {{Json(Cli)}}, "args": ["mcp"] }""");
        McpOf(Setup(new FakeClaude(ClaudeJson), http: true)).Fix.ShouldBe("Replace the registration");
        WriteHttpEntry(EndpointUrl, "Bearer ~person.ffff");
        var stale = McpOf(Setup(new FakeClaude(ClaudeJson), http: true));
        stale.Fix.ShouldBe("Replace the registration");
        stale.Line.ShouldNotContain("ffff");
        WriteHttpEntry("http://127.0.0.1:1/mcp", $"Bearer {PersonToken}");
        McpOf(Setup(new FakeClaude(ClaudeJson), http: true)).Ok.ShouldBeFalse();
    }

    [Fact]
    public async Task TheHttpFixAddsTheEntryWithTheAuthorizationHeaderAndReadsTheFileAgain()
    {
        var claude = new FakeClaude(ClaudeJson);
        var setup = Setup(claude, http: true);
        McpOf(setup).Fix.ShouldBe("Register pilot's MCP server");

        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();

        claude.Calls.ShouldBe([$"claude mcp add --transport http --scope user pilot {EndpointUrl} --header Authorization: Bearer {PersonToken}"]);
        McpOf(setup).Ok.ShouldBeTrue();
        // A second fix starts nothing.
        claude.Calls.Clear();
        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();
        claude.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheHttpFixRemovesAStdioEntryFirstAndNeedsNoPilotBinary()
    {
        WriteEntry($$"""{ "type": "stdio", "command": {{Json(Cli)}}, "args": ["mcp"] }""");
        var claude = new FakeClaude(ClaudeJson);
        var setup = Setup(claude, cliThere: false, http: true);

        (await setup.FixAsync(NodeSetup.McpKey, Ct)).ShouldBeNull();

        claude.Calls.Count.ShouldBe(2);
        claude.Calls[0].ShouldBe("claude mcp remove --scope user pilot");
        claude.Calls[1].ShouldStartWith("claude mcp add --transport http --scope user pilot");
        McpOf(setup).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task NoRefusalOrLineOfTheHttpFixPrintsTheToken()
    {
        var missing = await Setup(new FakeClaude(ClaudeJson) { OnPath = false }, http: true).FixAsync(NodeSetup.McpKey, Ct);
        missing.ShouldNotBeNull().ShouldContain("pilot-node setup");
        missing.ShouldNotContain(PersonToken);
        missing.ShouldNotContain("~person");

        WriteEntry($$"""{ "type": "stdio", "command": {{Json(Cli)}}, "args": ["mcp"] }""");
        var failed = await Setup(new FakeClaude(ClaudeJson) { AddFails = true }, http: true).FixAsync(NodeSetup.McpKey, Ct);
        failed.ShouldNotBeNull().ShouldContain("claude mcp add failed");
        failed.ShouldContain("pilot-node setup");
        failed.ShouldNotContain(PersonToken);
        failed.ShouldNotContain("~person");
        // The check's own lines, whatever the entry holds, never print it either.
        WriteHttpEntry(EndpointUrl, $"Bearer {PersonToken}");
        McpOf(Setup(new FakeClaude(ClaudeJson), http: true)).Line.ShouldNotContain("~person");
    }

    [Fact]
    public async Task TheRefusalForAnUnknownKeyNamesMcp()
    {
        (await Setup(new FakeClaude(ClaudeJson)).FixAsync("nonsense", Ct)).ShouldNotBeNull().ShouldContain(NodeSetup.McpKey);
    }
}
