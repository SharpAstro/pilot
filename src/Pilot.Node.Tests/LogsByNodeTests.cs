using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>pilot logs --node</c> prints that node's logs, headed with its name (#2023). Two nodes in memory, SE1 standing for this machine's and DE1 paired with it, each with lines of its own, so an
/// answer from the wrong one fails. The CLI and the MCP server run in process against them.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class LogsByNodeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // Whether DE1 stands for a node without the route: it answers as a LAN node's gate does, or as a router with nothing mapped there does.
    private sealed class WithoutRoute : IStartupFilter
    {
        public int? Status { get; set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                if (Status is { } status && context.Request.Path.Value == NodeWire.LogsRoute)
                {
                    context.Response.StatusCode = status;
                    if (status == StatusCodes.Status403Forbidden)
                    {
                        await context.Response.WriteAsJsonAsync(ResponseEnvelope<CommandResult>.Fail(NodeWire.HereOnly, 403), PilotJsonContext.Default.ResponseEnvelopeCommandResult, cancellationToken: context.RequestAborted);
                    }
                    return;
                }
                await rest(context);
            });
            next(app);
        };
    }

    private readonly WithoutRoute _older = new();
    private NodeHarness? _se1OrNull;
    private NodeHarness? _de1OrNull;
    private PairedTestMachine? _machine;
    private int _port;
    private string? _grantsBefore;
    private string? _folderBefore;
    private string? _nodeBefore;

    private NodeHarness Se1 => _se1OrNull ?? throw new InvalidOperationException("SE1 has not started");

    private NodeHarness De1 => _de1OrNull ?? throw new InvalidOperationException("DE1 has not started");

    private static string Logs(NodeHarness node) => Path.Combine(node.Options.DataFolder, "logs");

    public async ValueTask InitializeAsync()
    {
        _se1OrNull = await NodeHarness.StartAsync(Ct, machine: "SE1");
        _port = PairedTestMachine.FreePort();
        _de1OrNull = await NodeHarness.StartAsync(Ct, lanPort: _port, machine: "DE1", services: services => services.AddSingleton<IStartupFilter>(_older));
        _machine = new PairedTestMachine(Path.Combine(De1.Folder, "se1"));
        new HeldGrants(_machine.Held).SavePaired("DE1", $"127.0.0.1:{_port}", await _machine.PairWithAsync(De1, "SE1"));
        _grantsBefore = Environment.GetEnvironmentVariable("PILOT_CLIENT_GRANTS");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _machine.Held);
        _nodeBefore = Environment.GetEnvironmentVariable(NodeTargets.EnvironmentVariable);
        Environment.SetEnvironmentVariable(NodeTargets.EnvironmentVariable, null);
        // This machine's log files are SE1's own, as they are where one node runs on one machine.
        _folderBefore = RollingLog.FolderOverride;
        RollingLog.FolderOverride = Logs(Se1);

        NodeApp.NodeLog(Se1.Options).Write("marker of SE1's node").ShouldBeTrue();
        new RollingLog("gui", folder: Logs(Se1)).Write("marker of SE1's window").ShouldBeTrue();
        NodeApp.NodeLog(De1.Options).Write("marker of DE1's node").ShouldBeTrue();
    }

    public async ValueTask DisposeAsync()
    {
        RollingLog.FolderOverride = _folderBefore;
        Environment.SetEnvironmentVariable(NodeTargets.EnvironmentVariable, _nodeBefore);
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _grantsBefore);
        if (_se1OrNull is { } se1)
        {
            await se1.DisposeAsync();
        }
        if (_de1OrNull is { } de1)
        {
            await de1.DisposeAsync();
        }
    }

    private static async Task<(int Exit, string Output, string Error)> RunAsync(string cwd, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(args, cwd, output, error, Ct, agent: false);
        return (exit, output.ToString().ReplaceLineEndings("\n"), error.ToString());
    }

    private Task<(int Exit, string Output, string Error)> OnAsync(string? node, params string[] args) =>
        RunAsync(Se1.Folder, ["--node-socket", Se1.SocketPath, .. node is null ? [] : new[] { "--node", node }, "logs", .. args]);

    private void SeedDe1Window(string file, int from, int count)
    {
        Directory.CreateDirectory(Logs(De1));
        File.WriteAllLines(Path.Combine(Logs(De1), file), Enumerable.Range(from, count).Select(i => $"DE1 window line {i}"));
    }

    private static void ShouldBeDe1s(string output, NodeHarness de1)
    {
        output.ShouldContain($"== DE1 gui: {Path.Combine(Logs(de1), "gui.log")} ==");
        output.ShouldContain($"== DE1 node: {Path.Combine(Logs(de1), "node.log")} ==");
        output.ShouldContain("DE1 window line 1");
        output.ShouldContain("marker of DE1's node");
        output.ShouldNotContain("SE1");
    }

    // Said by what only DE1's logs hold, never by the bare name: "de1" is also hex, and this machine's own lines name a commit hash (the version) and a random folder.
    private static void ShouldHoldNothingOfDe1s(string output)
    {
        output.ShouldNotContain("== DE1 ");
        output.ShouldNotContain("DE1 window line");
        output.ShouldNotContain("marker of DE1's node");
    }

    [Fact]
    public async Task AnotherNodesLogsAreItsOwnAndHeadedWithItsName()
    {
        SeedDe1Window("gui.log", 1, 2);

        var (exit, output, error) = await OnAsync("DE1");

        exit.ShouldBe(0, output + error);
        ShouldBeDe1s(output, De1);
    }

    [Fact]
    public async Task OneLogIsAskedByNameAndAMissingOneSaysWhereItWouldBe()
    {
        var (exit, output, error) = await OnAsync("DE1", "gui");

        exit.ShouldBe(0, output + error);
        output.ShouldBe($"no gui log yet on DE1 at {Path.Combine(Logs(De1), "gui.log")}\n");
    }

    [Fact]
    public async Task TheTailReachesIntoTheRolledFileOnBothWays()
    {
        SeedDe1Window("gui.log", 6, 6);
        SeedDe1Window("gui.1.log", 1, 5);

        var (_, there, _) = await OnAsync("DE1", "gui", "--tail", "7");
        there.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ShouldBe(Enumerable.Range(5, 7).Select(i => $"DE1 window line {i}"));

        RollingLog.FolderOverride = Logs(De1);
        var (_, here, _) = await OnAsync(null, "gui", "--tail", "7");
        here.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).ShouldBe(there.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1));
    }

    [Fact]
    public async Task PilotNodeIsFollowedAndANamedSocketWinsOverIt()
    {
        SeedDe1Window("gui.log", 1, 2);
        Environment.SetEnvironmentVariable(NodeTargets.EnvironmentVariable, "DE1");

        var (exit, output, error) = await RunAsync(Se1.Folder, "logs");
        exit.ShouldBe(0, output + error);
        ShouldBeDe1s(output, De1);

        var (_, here, _) = await OnAsync(null);
        here.ShouldContain("== SE1 node: ");
        ShouldHoldNothingOfDe1s(here);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("SE1")]
    public async Task WithoutANodeOrWithThisMachinesOwnNameTheFilesHereAreRead(string? node)
    {
        var (exit, output, error) = await OnAsync(node);

        exit.ShouldBe(0, output + error);
        output.ShouldContain($"== SE1 gui: {Path.Combine(Logs(Se1), "gui.log")} ==");
        output.ShouldContain("marker of SE1's node");
        ShouldHoldNothingOfDe1s(output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithNoNodeRunningTheFilesHereAreStillReadUnderThisMachinesName(bool named)
    {
        var before = Environment.GetEnvironmentVariable("PILOT_MACHINE");
        Environment.SetEnvironmentVariable("PILOT_MACHINE", "ZZ9");
        try
        {
            var nowhere = Path.Combine(Se1.Folder, "no-node.sock");

            var (exit, output, error) = await RunAsync(Se1.Folder, ["--node-socket", nowhere, .. named ? ["--node", "ZZ9"] : Array.Empty<string>(), "logs"]);

            exit.ShouldBe(0, output + error);
            output.ShouldContain($"== ZZ9 node: {Path.Combine(Logs(Se1), "node.log")} ==");
            output.ShouldContain("marker of SE1's window");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_MACHINE", before);
        }
    }

    [Theory]
    [InlineData(StatusCodes.Status403Forbidden)]
    [InlineData(StatusCodes.Status404NotFound)]
    public async Task ANodeWithoutTheRouteIsSaidToBeOlderAndNothingOfThisMachinesIsPrinted(int status)
    {
        _older.Status = status;

        var (exit, output, _) = await OnAsync("DE1");

        exit.ShouldBe(1);
        output.ShouldStartWith("refused: the node DE1 is older than this command (it runs pilot ");
        output.ShouldContain("update it with pilot update --node DE1");
        output.ShouldNotContain("marker");
        output.ShouldNotContain("==");
    }

    [Fact]
    public async Task ANodeThatNoLongerLetsThisMachineInPrintsNothingOfEither()
    {
        var grant = (await De1.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        var revoked = await De1.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct);
        revoked.Success.ShouldBeTrue(revoked.Error);

        var (exit, output, _) = await OnAsync("DE1");

        exit.ShouldNotBe(0, output);
        output.ShouldNotContain("marker");
        output.ShouldStartWith($"refused: {NodeClient.RefusedHeldGrant("DE1")}");
    }

    [Fact]
    public async Task TheRouteRefusesAnUnknownLogAndATailBelowOneInWords()
    {
        var which = await De1.Client.GetLogsAsync("buddy", 5, Ct);
        (which.StatusCode, which.Error).ShouldBe((400, "which is gui or node, not buddy"));

        var tail = await De1.Client.GetLogsAsync(null, 0, Ct);
        (tail.StatusCode, tail.Error).ShouldBe((400, "tail is a number of lines, 1 or more, not 0"));
    }

    [Fact]
    public async Task TheMcpToolWithANodeGivesThatNodesLogs()
    {
        SeedDe1Window("gui.log", 1, 2);
        var server = new McpServer(Se1.Folder, node: null, socket: Se1.SocketPath, discover: (_, _, _) => Task.FromResult<IReadOnlyList<LAN.Lib.LanPeer>>([]));

        var replies = await McpTests.Serve(server, McpTests.Initialize, McpTests.Call(2, "logs", """{"node":"DE1"}"""));

        var reply = McpTests.Result(replies[1]);
        reply.IsError.ShouldBeFalse(reply.Text);
        ShouldBeDe1s(reply.Text.ReplaceLineEndings("\n"), De1);
    }
}
