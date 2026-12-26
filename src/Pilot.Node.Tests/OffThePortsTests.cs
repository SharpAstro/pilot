using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The files in a node's data folder that name its loopback ports, and what becomes of them as it starts where others have an account on the computer
/// (<see cref="OffThePorts"/>). The person's own settings are in <see cref="McpCheckTests"/>.
/// </summary>
public sealed class OffThePortsTests
{
    private const string Token = "0123456789abcdef0123456789abcdef";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SessionsAndDesignersOfBeforeGoByTheSocketWhereOthersHaveAnAccountAndStayElsewhere(bool shared)
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        var data = Path.Combine(folder, "data");
        var worker = SessionMcpConfig.Ensure(data, "/opt/pilot", null, folder, http: Entry("du1-worker"));
        var watchtower = SessionMcpConfig.Ensure(data, "/opt/pilot", null, folder, buddyExe: "/opt/pilot-buddy", http: Entry("du1-watchtower"));
        var root = Servers(worker);
        root["own"] = new JsonObject { ["type"] = "http", ["url"] = "http://127.0.0.1:9000/mcp/other" };
        File.WriteAllText(worker, new JsonObject { ["mcpServers"] = root.DeepClone() }.ToJsonString());
        var designer = HookCommands.DesignerSettingsArgument(data, "/opt/pilot-node", null, NodeWire.DefaultHooksPort, Token);
        string[] files = [worker, watchtower, designer];
        var before = files.Select(File.ReadAllText).ToArray();
        before.ShouldAllBe(text => text.Contains("http://127.0.0.1:"));

        await using var node = await NodeHarness.StartAsync(Ct, folder: folder, shared: shared);

        if (!shared)
        {
            // The designer's guard is written at every start, for the port the node has.
            files[..2].Select(File.ReadAllText).ShouldBe(before[..2]);
            return;
        }
        var ofWorker = Servers(worker);
        ofWorker["pilot"].ShouldNotBeNull()["args"].ShouldNotBeNull().AsArray().Select(a => a.ShouldNotBeNull().GetValue<string>()).ShouldBe(["--node-socket", node.Options.SocketPath, "mcp"]);
        ofWorker["own"].ShouldNotBeNull()["url"].ShouldNotBeNull().GetValue<string>().ShouldBe("http://127.0.0.1:9000/mcp/other", "the repo's own server is not the node's");
        ofWorker.ContainsKey("buddy").ShouldBeFalse();
        // No cat stands beside the node of a test, so the watchtower's file has none either.
        Servers(watchtower).Select(p => p.Key).ShouldBe(["pilot"]);
        foreach (var file in files)
        {
            File.ReadAllText(file).ShouldNotContain($":{NodeWire.DefaultHooksPort}/");
            File.ReadAllText(file).ShouldNotContain($":{NodeWire.DefaultMcpPort}/");
            File.ReadAllText(file).ShouldNotContain(Token);
        }
    }

    [Fact]
    public void AConfigThatCannotBeReadIsNamedAndTheOthersAreWritten()
    {
        var data = Directory.CreateTempSubdirectory("p2off-").FullName;
        try
        {
            var file = SessionMcpConfig.Ensure(data, "/opt/pilot", null, data, buddyExe: "/opt/pilot-buddy", http: Entry("du1-watchtower"));
            var broken = Path.Combine(data, SessionMcpConfig.SessionsFolder, "a-mcp.json");
            File.WriteAllText(broken, "{");

            var (written, left) = SessionMcpConfig.OffThePort(data, "/opt/pilot", null, "/opt/pilot-buddy");

            (written, left.ShouldHaveSingleItem()).ShouldBe((1, broken));
            Servers(file)["buddy"].ShouldNotBeNull()["command"].ShouldNotBeNull().GetValue<string>().ShouldBe("/opt/pilot-buddy");
            SessionMcpConfig.OffThePort(data, "/opt/pilot", null, "/opt/pilot-buddy").Written.ShouldBe(0, "a second time there is nothing to write");
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    private static McpHttpEntry Entry(string session) =>
        new(McpHttp.UrlFor(NodeWire.DefaultMcpPort), session, Token, $"http://127.0.0.1:{NodeWire.DefaultMcpPort}{NodeWire.McpBuddyRoute}");

    private static JsonObject Servers(string file) => JsonNode.Parse(File.ReadAllText(file)).ShouldNotBeNull()["mcpServers"].ShouldNotBeNull().AsObject();
}
