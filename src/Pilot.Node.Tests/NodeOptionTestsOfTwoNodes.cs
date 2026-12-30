using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The commands about one machine against two nodes in memory (#2023): SE1 stands for this machine's and DE1 is paired with it. A <c>--node</c> naming DE1 changes nothing on either.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class NodeOptionTestsOfTwoNodes : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NodeHarness? _se1OrNull;
    private NodeHarness? _de1OrNull;
    private int _port;
    private int _listened;
    private string _held = "";
    private string _ssh = "";
    private readonly Dictionary<string, string?> _before = [];
    private NodeTargets.PeerDiscovery? _discovery;

    private NodeHarness Se1 => _se1OrNull ?? throw new InvalidOperationException("SE1 has not started");

    private NodeHarness De1 => _de1OrNull ?? throw new InvalidOperationException("DE1 has not started");

    private void Set(string name, string? value)
    {
        _before.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public async ValueTask InitializeAsync()
    {
        _se1OrNull = await NodeHarness.StartAsync(Ct, machine: "SE1");
        _port = PairedTestMachine.FreePort();
        _de1OrNull = await NodeHarness.StartAsync(Ct, lanPort: _port, machine: "DE1");
        var machine = new PairedTestMachine(Path.Combine(De1.Folder, "se1"));
        new HeldGrants(machine.Held).SavePaired("DE1", $"127.0.0.1:{_port}", await machine.PairWithAsync(De1, "SE1"));
        _held = machine.Held;
        _ssh = Path.Combine(Se1.Folder, "ssh-nodes.json");
        new SshNodeFile(_ssh).Update(entries =>
        {
            entries.Add(new SshNode("VM1", "me@vm1", 47731, 47741));
            return true;
        });
        Set("PILOT_CLIENT_GRANTS", _held);
        Set(SshNodeFile.EnvironmentVariable, _ssh);
        Set(NodeTargets.EnvironmentVariable, null);
        _discovery = PilotCommand.PeerDiscoveryOverride;
        PilotCommand.PeerDiscoveryOverride = (_, _, _) =>
        {
            _listened++;
            return Task.FromResult<IReadOnlyList<LanPeer>>([]);
        };
    }

    public async ValueTask DisposeAsync()
    {
        PilotCommand.PeerDiscoveryOverride = _discovery;
        foreach (var (name, value) in _before)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
        if (_se1OrNull is { } se1)
        {
            await se1.DisposeAsync();
        }
        if (_de1OrNull is { } de1)
        {
            await de1.DisposeAsync();
        }
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", Se1.SocketPath, .. args], Se1.Folder, output, error, Ct, agent: false);
        return (exit, output.ToString(), error.ToString());
    }

    // An inspector registry with no GUI in it, never this user's.
    private string[] Overlaps() => ["gui", "overlaps", "--dry-run", "--registry", Path.Combine(Se1.Folder, "no-gui")];

    [Theory]
    [InlineData("nodes")]
    [InlineData("nodes add", "VM2", "--ssh", "me@vm2")]
    [InlineData("nodes remove", "VM1")]
    [InlineData("connect", "127.0.0.1:1")]
    [InlineData("connect", "--code", "123456")]
    [InlineData("gui overlaps")]
    public async Task AnotherNodeIsRefusedAndNothingIsDone(string command, params string[] rest)
    {
        var (held, ssh) = (await File.ReadAllTextAsync(_held, Ct), await File.ReadAllTextAsync(_ssh, Ct));
        var (se1, de1) = (Se1.Sent.All.Count, De1.Sent.All.Count);
        string[] args = command == "gui overlaps" ? Overlaps() : [.. command.Split(' '), .. rest];

        var (exit, output, error) = await RunAsync(["--node", "DE1", .. args]);

        exit.ShouldBe(2, output + error);
        output.ShouldBeEmpty();
        error.ShouldContain($"pilot {command} is about this machine only: run it on DE1");
        (Se1.Sent.All.Count, De1.Sent.All.Count).ShouldBe((se1, de1));
        (await File.ReadAllTextAsync(_held, Ct)).ShouldBe(held);
        (await File.ReadAllTextAsync(_ssh, Ct)).ShouldBe(ssh);
        _listened.ShouldBe(0);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("SE1", null)]
    [InlineData(null, "DE1")]
    public async Task WithThisMachinesNameOrThePilotNodeVariableTheyRunHere(string? node, string? variable)
    {
        Set(NodeTargets.EnvironmentVariable, variable);
        string[] named = node is null ? [] : ["--node", node];

        var (exit, output, error) = await RunAsync([.. named, "nodes"]);
        exit.ShouldBe(0, output + error);
        output.ShouldContain("VM1  via ssh me@vm1");

        // The window is this machine's: with no GUI registered it says so, having asked no node.
        (exit, output, error) = await RunAsync([.. named, .. Overlaps()]);
        exit.ShouldBe(1, output + error);
        error.ShouldContain("no running 'pilot' GUI");

        (exit, output, error) = await RunAsync([.. named, "connect"]);
        exit.ShouldBe(2, output + error);
        error.ShouldContain("connect takes the node to pair with");
    }

    [Theory]
    [InlineData("label", "gpu=rtx4090")]
    [InlineData("taint", "gpu=1:NoSchedule")]
    public async Task ALabelOrTaintWithTwoDifferentNodesIsRefusedNamingBoth(string verb, string text)
    {
        var (se1, de1) = (Se1.Sent.All.Count, De1.Sent.All.Count);

        var (exit, output, error) = await RunAsync("--node", "SE1", "node", verb, "DE1", text);

        exit.ShouldBe(2, output + error);
        error.ShouldContain($"pilot node {verb} names DE1 and --node names SE1");
        (Se1.Sent.All.Count, De1.Sent.All.Count).ShouldBe((se1, de1));
    }

    [Theory]
    [InlineData("label", "gpu=rtx4090")]
    [InlineData("taint", "gpu=1:NoSchedule")]
    public async Task ALabelOrTaintOnANodeThatDoesNotAnswerSaysSoAsEveryCommandDoes(string verb, string text)
    {
        var dead = $"127.0.0.1:{PairedTestMachine.FreePort()}";
        var output = new StringWriter();
        var error = new StringWriter();

        var exit = await PilotCommand.RunAsync(["--node-socket", Se1.SocketPath, "node", verb, dead, text], Se1.Folder, output, error, Ct, agent: false, nodeWait: TimeSpan.Zero);

        exit.ShouldBe(3, $"{output}{error}");
        error.ToString().ShouldContain("no node answers");
    }

    [Theory]
    [InlineData("label", "gpu=rtx4090")]
    [InlineData("taint", "gpu=1:NoSchedule")]
    public async Task ALabelOrTaintOnANodeThisMachineIsNotPairedWithSaysToPair(string verb, string text)
    {
        Set("PILOT_CLIENT_GRANTS", Path.Combine(Se1.Folder, "no-grants.json"));

        var (exit, output, error) = await RunAsync("node", verb, $"127.0.0.1:{_port}", text);

        exit.ShouldBe(3, output + error);
        error.ShouldContain("To pair: pilot connect");
        De1.Sent.All.ShouldNotContain(c => c.Verb == Verbs.LabelNode || c.Verb == Verbs.TaintNode);
    }

    [Theory]
    [InlineData("DE1")]
    [InlineData("127.0.0.1")]
    public async Task TheSameNodeNamedTwiceByNameOrAddressIsFine(string asked)
    {
        var node = asked == "DE1" ? asked : $"{asked}:{_port}";

        var (exit, output, error) = await RunAsync("--node", node, "node", "label", "DE1", "gpu=rtx4090");

        exit.ShouldBe(0, output + error);
        De1.Sent.All.ShouldContain(c => c.Verb == Verbs.LabelNode);
        Se1.Sent.All.ShouldNotContain(c => c.Verb == Verbs.LabelNode);
    }

    [Fact]
    public async Task AnMcpServerStartedWithANodeStillRunsTheseOnItsOwnMachine()
    {
        var calls = new List<string[]>();
        var server = new McpServer(Se1.Folder, node: $"127.0.0.1:{_port}", socket: Se1.SocketPath)
        {
            Invoker = (args, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(0);
            },
        };

        var replies = await McpTests.Serve(server, McpTests.Initialize,
            McpTests.Call(2, "nodes", "{}"),
            McpTests.Call(3, "node_label", """{"target":"SE1","label":["a=b"]}"""),
            McpTests.Call(4, "nodes", """{"node":"DE1"}"""));

        calls.Count.ShouldBe(2);
        foreach (var args in calls)
        {
            args[..2].ShouldBe(["--node-socket", Se1.SocketPath]);
            args.ShouldNotContain("--node");
        }
        var refused = McpTests.Result(replies[3]);
        refused.IsError.ShouldBeTrue();
        refused.Text.ShouldContain("takes no node");
    }
}
