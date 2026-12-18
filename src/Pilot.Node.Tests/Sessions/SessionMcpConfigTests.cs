using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Flights;
using Shouldly;
using System.Text.Json.Nodes;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>The lean MCP config of every session: pilot's server only, a repo's declared extras, auto-compaction kept in the options.</summary>
public sealed class SessionMcpConfigTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "mcp-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => TestDirs.DeleteTree(_root);

    private string Repo(string? pilotMd, string? mcpJson)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        if (pilotMd is not null)
        {
            File.WriteAllText(Path.Combine(repo, "PILOT.md"), pilotMd);
        }
        if (mcpJson is not null)
        {
            File.WriteAllText(Path.Combine(repo, ".mcp.json"), mcpJson);
        }
        return repo;
    }

    private static string[] ServerNames(string file) => [.. ((JsonObject)JsonNode.Parse(File.ReadAllText(file)).ShouldNotBeNull()["mcpServers"].ShouldNotBeNull()).Select(s => s.Key)];

    [Fact]
    public void AStartCarriesTheStrictConfigWithPilotsServerOnly()
    {
        var repo = Repo("# PILOT.md\n", """{"mcpServers":{"inspector":{"command":"x"}}}""");
        var file = SessionMcpConfig.Ensure(Path.Combine(_root, "data"), "/opt/pilot", "/run/node.sock", repo);

        ServerNames(file).ShouldBe(["pilot"]);
        var pilot = JsonNode.Parse(File.ReadAllText(file)).ShouldNotBeNull()["mcpServers"].ShouldNotBeNull()["pilot"].ShouldNotBeNull();
        pilot["command"].ShouldNotBeNull().GetValue<string>().ShouldBe("/opt/pilot");
        pilot["args"].ShouldNotBeNull().AsArray().Select(a => a.ShouldNotBeNull().GetValue<string>()).ShouldBe(["--node-socket", "/run/node.sock", "mcp"]);

        var args = ClaudeWorkerLauncher.SessionArguments(new WorkerStart("de1-pil1-worker", repo, "pil1", "b", "sonnet", "low", McpConfig: file));
        args.ShouldContain("--strict-mcp-config");
        args.SkipWhile(a => a != "--mcp-config").Skip(1).First().ShouldBe(file);
        args.SkipWhile(a => a != "--autocompact").Skip(1).First().ShouldBe("auto");
    }

    [Fact]
    public void TheLauncherWritesTheConfigForAStartAndNamesItInTheStart()
    {
        var repo = Repo("# PILOT.md\n", null);
        var launcher = new ClaudeWorkerLauncher(new ClaudeTrust(Path.Combine(_root, "claude.json")), options: new NodeOptions("/run/node.sock", Path.Combine(_root, "data")));

        var start = launcher.WithMcp(new WorkerStart("de1-pil1-worker", repo, "pil1", "b", "sonnet", "low"));

        start.McpConfig.ShouldNotBeNull();
        File.Exists(start.McpConfig).ShouldBeTrue();
        ServerNames(start.McpConfig).ShouldBe(["pilot"]);
        ClaudeWorkerLauncher.Arguments(start).ShouldContain("--strict-mcp-config");
    }

    [Fact]
    public void ARepoDeclaringAnExtraGetsItFromItsMcpJson()
    {
        var repo = Repo("# PILOT.md\n\n## MCP servers for legs\n\n- `inspector`: the debug inspector\n- missing\n\n## Next\n- other\n",
            """{"mcpServers":{"inspector":{"command":"x"},"other":{"command":"y"}}}""");

        SessionMcpConfig.Declared(repo).ShouldBe(["inspector", "missing"]);
        ServerNames(SessionMcpConfig.Ensure(Path.Combine(_root, "data"), "/opt/pilot", null, repo)).ShouldBe(["pilot", "inspector"]);
    }

    [Fact]
    public void TheWatchtowersConfigHoldsTheBuddyServerInAFileOfItsOwn()
    {
        var repo = Repo(null, null);
        var data = Path.Combine(_root, "data");
        var worker = SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo);
        var watchtower = SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo, buddyExe: "/opt/pilot-buddy");

        watchtower.ShouldNotBe(worker);
        ServerNames(worker).ShouldBe(["pilot"]);
        ServerNames(watchtower).ShouldBe(["pilot", "buddy"]);
        var buddy = JsonNode.Parse(File.ReadAllText(watchtower)).ShouldNotBeNull()["mcpServers"].ShouldNotBeNull()["buddy"].ShouldNotBeNull();
        buddy["command"].ShouldNotBeNull().GetValue<string>().ShouldBe("/opt/pilot-buddy");
        buddy["args"].ShouldNotBeNull().AsArray().Select(a => a.ShouldNotBeNull().GetValue<string>()).ShouldBe(["mcp"]);
    }

    [Fact]
    public void WithHttpTheWatchtowersConfigNamesTheBuddyAsAnHttpEntryAtTheBuddyRouteAndAWorkersHasNone()
    {
        var repo = Repo(null, null);
        var data = Path.Combine(_root, "data");
        var entry = new McpHttpEntry("http://127.0.0.1:47732/mcp", "se1-watchtower", "tok.en", "http://127.0.0.1:47732/mcp/buddy");

        var watchtower = SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo, buddyExe: "/opt/pilot-buddy", http: entry);
        var worker = SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo, http: entry with { Session = "se1-worker" });
        // No cat installed beside the node: no buddy entry at all, whatever the route.
        var noCat = SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo, http: entry with { Session = "se1-other" });

        ServerNames(watchtower).ShouldBe(["pilot", "buddy"]);
        var buddy = JsonNode.Parse(File.ReadAllText(watchtower)).ShouldNotBeNull()["mcpServers"].ShouldNotBeNull()["buddy"].ShouldNotBeNull();
        buddy["type"].ShouldNotBeNull().GetValue<string>().ShouldBe("http");
        buddy["url"].ShouldNotBeNull().GetValue<string>().ShouldBe("http://127.0.0.1:47732/mcp/buddy");
        buddy["headers"].ShouldNotBeNull()["Authorization"].ShouldNotBeNull().GetValue<string>().ShouldBe("Bearer tok.en");
        buddy["command"].ShouldBeNull();
        ServerNames(worker).ShouldBe(["pilot"]);
        ServerNames(noCat).ShouldBe(["pilot"]);
    }

    [Fact]
    public void TheBuddyIsFoundOnlyWhenItsBinaryIsBesideTheNode()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        SessionMcpConfig.BuddyBeside(folder).ShouldBeNull();

        var exe = Path.Combine(folder, OperatingSystem.IsWindows() ? "pilot-buddy.exe" : "pilot-buddy");
        File.WriteAllText(exe, "");

        SessionMcpConfig.BuddyBeside(folder).ShouldBe(exe);
    }

    [Fact]
    public void AWorkersStartNeverGetsTheBuddyAndAWatchtowerStartGetsNoneWithTheBinaryAbsent()
    {
        var repo = Repo("# PILOT.md\n", null);
        var launcher = new ClaudeWorkerLauncher(new ClaudeTrust(Path.Combine(_root, "claude.json")), options: new NodeOptions("/run/node.sock", Path.Combine(_root, "data")));

        var worker = launcher.WithMcp(new WorkerStart("de1-pil1-worker", repo, "pil1", "b", "sonnet", "low"));
        var watchtower = launcher.WithMcp(new WorkerStart("de1-watchtower", repo, null, "b", "sonnet", "low", Reason: SessionStartReasons.WatchtowerStart));

        ServerNames(worker.McpConfig.ShouldNotBeNull()).ShouldBe(["pilot"]);
        // No pilot-buddy beside the test host, so the watchtower's config leaves the server out.
        ServerNames(watchtower.McpConfig.ShouldNotBeNull()).ShouldBe(["pilot"]);
    }

    [Fact]
    public void TheFileIsRewrittenOnlyWhenItsContentsChange()
    {
        var repo = Repo(null, null);
        var data = Path.Combine(_root, "data");
        var file = SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo);
        var old = DateTime.UtcNow.AddMinutes(-5);
        File.SetLastWriteTimeUtc(file, old);

        SessionMcpConfig.Ensure(data, "/opt/pilot", null, repo).ShouldBe(file);
        File.GetLastWriteTimeUtc(file).ShouldBe(old);

        SessionMcpConfig.Ensure(data, "/opt/pilot2", null, repo);
        File.GetLastWriteTimeUtc(file).ShouldBeGreaterThan(old);
    }
}
