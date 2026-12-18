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
