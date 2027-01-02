using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The command line on a computer that is not on the network of the one it is to talk to (#774): <c>--node</c> reaches that one all the same, within what is open remotely.</summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class RemoteCommandLineTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Dictionary<string, string?> _before = [];
    private readonly NodeTargets.PeerDiscovery? _discovery = PilotCommand.PeerDiscoveryOverride;
    private readonly IRemoteWay? _way = NodeTargets.Remotely;

    private void Set(string name, string? value)
    {
        _before.TryAdd(name, Environment.GetEnvironmentVariable(name));
        Environment.SetEnvironmentVariable(name, value);
    }

    public void Dispose()
    {
        (PilotCommand.PeerDiscoveryOverride, NodeTargets.Remotely) = (_discovery, _way);
        foreach (var (name, value) in _before)
        {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    // As a person types it on that computer, where nothing is heard of the other one.
    private async Task<(int Exit, string Said)> TypeAsync(AwayComputer away, params string[] args)
    {
        Set("PILOT_CLIENT_GRANTS", away.Held);
        Set(SshNodeFile.EnvironmentVariable, Path.Combine(away.Node.Folder, "no-ssh-nodes.json"));
        Set(NodeTargets.EnvironmentVariable, null);
        PilotCommand.PeerDiscoveryOverride = (_, _, _) => Task.FromResult<IReadOnlyList<LanPeer>>([]);
        NodeTargets.Remotely = new OwnNodeWay(away.Node.SocketPath);
        var said = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", away.Node.SocketPath, .. args], away.Node.Folder, said, said, Ct, agent: false);
        return (exit, said.ToString());
    }

    [Fact]
    public async Task AComputerThatIsNotOnThisNetworkIsNamedAsEver()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        // Where it is at home, and nobody is here.
        away.Window($"127.0.0.1:{TestPorts.Free()}");
        world.Node.State.RaiseCard(CardBin.Ring, "a-kind", "flight/TIA1", "Which name for the release?");

        var (listed, nodes) = await TypeAsync(away, "nodes");
        listed.ShouldBe(0, nodes);
        nodes.ShouldContain("connected remotely, through the relay");

        var (read, cards) = await TypeAsync(away, "--node", "DU1", "cards");
        read.ShouldBe(0, cards);
        cards.ShouldContain("Which name for the release?");

        var (refused, why) = await TypeAsync(away, "--node", "DU1", "settings");
        refused.ShouldBe(1, why);
        why.ShouldContain("remotely");

        // Nothing came of any of it that the log does not say.
        world.Audit.Count(line => line.StartsWith("LE1: Connected", StringComparison.Ordinal)).ShouldBe(3);
    }

    [Fact]
    public async Task WhyItIsNotReachedStandsInTheList()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        await using var away = await AwayComputer.StartAsync(world);
        away.Window($"127.0.0.1:{TestPorts.Free()}");

        var (exit, nodes) = await TypeAsync(away, "nodes");

        exit.ShouldBe(0, nodes);
        nodes.ShouldContain("DU1  not on this network, and not reached remotely: DU1 is not connected to the relay: it is off, or remote connections are not allowed there");
    }
}
