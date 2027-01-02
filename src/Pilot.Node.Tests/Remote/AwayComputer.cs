using LAN.Lib;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>
/// A computer of the same person's that is paired with the node of a <see cref="RemoteWorld"/> and is not on its network: with its own node, and with what its windows and its command line connect through. The way
/// through the relay is the real one from end to end, but for the relay and the sign-in.
/// </summary>
internal sealed class AwayComputer : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly RemoteWorld _world;
    private readonly PairedTestMachine _machine;
    private readonly List<NodeClient> _clients = [];
    private readonly string _held;

    private AwayComputer(RemoteWorld world, PairedTestMachine machine, NodeHarness node, string held, FakeWake wake) => (_world, _machine, Node, _held, Wake) = (world, machine, node, held, wake);

    /// <summary>Its own node.</summary>
    public NodeHarness Node { get; }

    /// <summary>Says that its network changed.</summary>
    public FakeWake Wake { get; }

    public RemoteCaller Caller => Node.App.Services.GetRequiredService<RemoteCaller>();

    /// <summary>The key of the node at home.</summary>
    public LanPeerKey Home => PairedNode.TryRead(_held, out var key) ? key : throw new InvalidOperationException("it is paired with nobody");

    /// <param name="isSetUp">Whether it is signed in with GitHub: this relay asks for no certificate.</param>
    /// <param name="time">The clock of its node.</param>
    public static async Task<AwayComputer> StartAsync(RemoteWorld world, string name = "LE1", bool isSetUp = true, TimeProvider? time = null)
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        // Its windows have the key that its node has: both are this user's.
        var machine = new PairedTestMachine(Path.Combine(folder, "data"));
        var held = await machine.PairWithAsync(world.Node, name);
        var (servers, secrets, wake) = (new FakeSignInServers { Account = RemoteWorld.Account }, new MemoryCredentialStore(), new FakeWake());
        if (isSetUp)
        {
            secrets.Kept[GitHubSignIn.KeyEntry] = "AIza-the-key";
            secrets.Kept[GitHubSignIn.LoginEntry] = $$"""{"token":"{{servers.RefreshToken}}","number":"{{RemoteWorld.Account}}","name":"ada","since":"2026-12-31T00:00:00+00:00"}""";
        }
        servers.Signed = () => world.Google.Of();
        var node = await NodeHarness.StartAsync(Ct, machine: name, folder: folder, time: time, services: services =>
        {
            services.AddSingleton(FakeSignIn.With(secrets, servers, time ?? TimeProvider.System));
            services.AddSingleton<IWakeSignal>(wake);
            services.AddSingleton(provider => new RelayDoor(world.Relay.Address, provider.GetRequiredService<NodeOptions>(), provider.GetRequiredService<GitHubSignIn>(), provider.GetRequiredService<RelayPass>()));
        });
        return new AwayComputer(world, machine, node, held, wake);
    }

    /// <summary>What a window of it talks to the node at home with.</summary>
    /// <param name="at">Where that one is looked for: nowhere, unless the test gives its address.</param>
    /// <param name="hears">What the window hears on its network; nothing, unless the test says so.</param>
    /// <param name="network">Which network this is.</param>
    public NodeClient Window(string? at = null, Func<CancellationToken, Task<LanPeer[]>>? hears = null, Func<string>? network = null)
    {
        var store = new HeldGrants(_machine.Held);
        store.SavePaired("DU1", at ?? "", _held);
        var client = new Whereabouts(store, async (_, cancellationToken, _) => hears is null ? [] : await hears(cancellationToken), remotely: new OwnNodeWay(Node.SocketPath), network: network)
            .Connect(store.ByName("DU1").ShouldNotBeNull());
        _clients.Add(client);
        return client;
    }

    /// <summary>The file with what it holds for the node at home, once it has a window (<see cref="Window"/>).</summary>
    public string Held => _machine.Held;

    /// <summary>It is at home now, where its windows find the node on the network.</summary>
    public void ComesHome()
    {
        new HeldGrants(_machine.Held).SavePaired("DU1", AtHome, _held);
        Wake.Change();
    }

    /// <summary>What the node at home announces itself as, on its network.</summary>
    public LanPeer HomeAnnounced => new("p-DU1", NodeWire.LanService, "DU1 DESKTOP-1", new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, _world.Node.Options.LanPort), "n-DU1", "DESKTOP-1", 1,
        new Dictionary<string, string> { ["machine"] = "DU1" }, DateTimeOffset.UnixEpoch);

    /// <summary>The address of the node at home, for a computer that is there too.</summary>
    public string AtHome => $"127.0.0.1:{_world.Node.Options.LanPort}";

    public async ValueTask DisposeAsync()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
        await Node.DisposeAsync();
        _machine.Dispose();
    }
}

/// <summary>A network that changes at a test's word.</summary>
internal sealed class FakeWake : IWakeSignal
{
    private readonly Lock _gate = new();
    private readonly List<Action> _told = [];

    public IDisposable Subscribe(Action onWake)
    {
        lock (_gate)
        {
            _told.Add(onWake);
        }
        return new Subscription(this, onWake);
    }

    public void Change()
    {
        Action[] all;
        lock (_gate)
        {
            all = [.. _told];
        }
        foreach (var told in all)
        {
            told();
        }
    }

    private sealed class Subscription(FakeWake of, Action told) : IDisposable
    {
        public void Dispose()
        {
            lock (of._gate)
            {
                of._told.Remove(told);
            }
        }
    }
}
