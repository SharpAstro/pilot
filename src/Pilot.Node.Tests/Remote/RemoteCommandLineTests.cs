using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The command line on a computer that is not on the network of the one it is to talk to (#774): <c>--node</c> reaches that one all the same, within what is open remotely.</summary>
[Collection(ClientGrantsCollection.Name)]
// Two nodes, and four commands that each start as a program of their own does.
[Trait("Category", "Slow")]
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
        var exit = await PilotCommand.RunAsync(["--node-socket", away.Node.SocketPath, .. args], away.Node.Folder, said, said, Ct, agent: false, nodeWait: TimeSpan.FromSeconds(0.6));
        return (exit, said.ToString());
    }

    // Its address is not on record here either, as of one that came with the fleet.
    [Fact]
    public async Task AComputerThatIsNotOnThisNetworkIsNamedAsEver()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        away.Window();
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

        var (queued, restart) = await TypeAsync(away, "--node", "DU1", "node", "restart");
        queued.ShouldBe(PilotCommand.ExitQueued, restart);
        restart.Trim().ShouldStartWith("queued: restart-node node: it waits for your approval at DU1 until ");
        restart.ShouldNotContain("it runs when that is done");

        // The log at home has all of it. Who the sender is, the command reads from the live view.
        world.Audit.Where(line => line.StartsWith("LE1: ", StringComparison.Ordinal) && !line.Contains("onnected (", StringComparison.Ordinal)).Distinct().ShouldBe(
        [
            "LE1: Asked which computer this is (allowed)",
            "LE1: Opened the live view of flights, cards and sessions (allowed)",
            "LE1: GET /api/v1/settings (refused, this is not possible remotely)",
            "LE1: restart-node node (waiting)",
        ]);
    }

    // The same computer before it is signed in or registered: nothing of this is there for it.
    [Fact]
    public async Task AComputerThatIsNotSetUpForItAnswersAsBeforeForOneWithNoAddress()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world, isSetUp: false);
        away.Window();

        var (exit, said) = await TypeAsync(away, "--node", "DU1", "cards");

        exit.ShouldBe(2, said);
        said.ShouldContain("no node named DU1 announced itself on the LAN");
        world.Relay.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhyItIsNotReachedStandsInTheList()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        await using var away = await AwayComputer.StartAsync(world);
        away.Window();

        var (exit, nodes) = await TypeAsync(away, "nodes");

        exit.ShouldBe(0, nodes);
        nodes.ShouldContain("DU1  not on this network, and not reached remotely: DU1 is off, or does not allow remote connections");

        // A command waits as for any that does not answer, which may be restarting, and says why at once. It gives no advice to start a node here.
        const string Why = "pilot: DU1 is not on this network, and cannot be reached remotely: DU1 is off, or does not allow remote connections";
        var (none, cards) = await TypeAsync(away, "--node", "DU1", "cards");
        none.ShouldBe(3, cards);
        cards.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ShouldBe([$"{Why}; waiting for it (up to 1 s)", Why]);
    }
}
