using LAN.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>When the others of the fleet are told who is in it: at the start, on news, when the network is back, and after a while; and that nothing that goes wrong with one round ends that.</summary>
public sealed class FleetTalkTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "ft-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero));
    private readonly NodeLan _lan;

    public FleetTalkTests() => _lan = new NodeLan(new NodeState(new InMemoryJournal(), _time), new NodeOptions("/s", _data, MachinePrefix: "DE1"), _time);

    public void Dispose()
    {
        _lan.Dispose();
        TestDirs.DeleteTree(_data);
    }

    private sealed class Network : IWakeSignal, IDisposable
    {
        public Action? Back { get; private set; }

        public IDisposable Subscribe(Action onWake)
        {
            Back = onWake;
            return this;
        }

        public void Dispose() => Back = null;
    }

    private sealed class Peer(string held) : IFleetPeer, IFleet
    {
        private readonly SemaphoreSlim _told = new(0);

        public Exception? Fails { get; set; }

        public string Name => "SE1";

        public string Endpoint => "10.0.0.5:47731";

        public bool HasGrant => true;

        public string? HeldAs => held;

        public IReadOnlyList<IFleetPeer> Peers() => [this];

        /// <summary>Waits until it is told once more.</summary>
        public async Task ToldAsync(string when) => (await _told.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBeTrue(when);

        public Task<FleetWord?> TellFleetAsync(FleetWord word, CancellationToken cancellationToken)
        {
            _told.Release();
            return Fails is { } fails ? Task.FromException<FleetWord?>(fails) : Task.FromResult<FleetWord?>(null);
        }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    [Fact]
    public async Task TheOthersAreToldAtTheStartOnNewsWithTheNetworkAndEveryMinuteWhateverWentWrongBefore()
    {
        var held = PairedTestMachine.PairingWithSomebody();
        PairedNode.TryRead(held, out var key).ShouldBeTrue();
        await DeviceKeys.For(_data).ReadOrMakeAsync(Ct);
        await _lan.LetInBothWaysAsync(new HeldGrants(Path.Combine(_data, "client-grants.json")), "SE1", "10.0.0.2:47731", held, "SE1-HOST", key.ShouldNotBeNull(), Ct);
        var (peer, network) = (new Peer(held), new Network());
        using var talk = new FleetTalk(_lan, new PresenceFleet(peer, new PeerPresence(_time, () => TimeSpan.FromHours(1))), _time, network, NullLogger<FleetTalk>.Instance);

        await talk.StartAsync(Ct);
        await peer.ToldAsync("at the start");
        peer.Fails = new InvalidOperationException("nobody expected that");
        _lan.TellFleetSoon();
        await peer.ToldAsync("on news");
        network.Back.ShouldNotBeNull()();
        await peer.ToldAsync("when the network is back");
        _time.Advance(FleetTalk.Every);
        await peer.ToldAsync("after a minute");

        await talk.StopAsync(Ct);
        network.Back.ShouldBeNull();
    }
}
