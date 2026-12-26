using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The end of a pairing on the asked node, SE1: once DE1's code was typed here, DE1 says that SE1's was typed there and where its own node is, and SE1 lets it in and keeps that as if its person had asked from there.
/// </summary>
public sealed class WayBackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "wb-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly MovedTime _time = new();
    private readonly NodeLan _lan;
    private readonly LanDeviceKey _asker = LanDeviceKey.Create();
    private readonly NodeState _state;

    private sealed class MovedTime : TimeProvider
    {
        private TimeSpan _since;

        public void Advance(TimeSpan by) => _since += by;

        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero) + _since;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _since.Ticks;
    }

    public WayBackTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _lan = new NodeLan(_state, new NodeOptions("/s", _data, MachinePrefix: "SE1"), _time);
        Answers("DE1");
    }

    public void Dispose()
    {
        _lan.Dispose();
        _asker.Dispose();
        TestDirs.DeleteTree(_data);
    }

    private HeldGrant[] Held => [.. new HeldGrants(Path.Combine(_data, "client-grants.json")).Entries];

    /// <summary>What answers where DE1 comes from.</summary>
    private void Answers(string name) => _lan.AskBack = (_, _) => Task.FromResult(new NodeInfo
    {
        WireVersion = NodeWire.Version, Version = "3", MachineName = "HOST-1", MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UnixEpoch, DataFolder = "/d", SocketPath = "/s", Stream = "s",
    });

    private string _ask = "";

    /// <summary>DE1 asks, both ways or one, and SE1's person types its code.</summary>
    private async Task TypeAsync(bool bothWays = true)
    {
        var ticket = (await _lan.AskPairingAsync("DE1", bothWays, Ct)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(_asker, new LanPairingLimit(_time));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        asker.TryFinish(_lan.ShowKey(ticket.Id, key.ShouldNotBeNull()).Response.ShouldNotBeNull().Reveal.ShouldNotBeNull(), out var who, out _).ShouldBeTrue();
        (await _lan.TypeAsync(ticket.Id, who.ShouldNotBeNull().Code, byPerson: true, Ct)).Error.ShouldBeNull();
        _ask = ticket.Id;
    }

    private async Task<string[]> GrantedAsync() => [.. (await _lan.GrantsAsync(Ct)).Select(g => g.Name)];

    private Task<ResponseEnvelope<PairedBack>> KeepAsync(string name = "DE1", string from = "10.0.0.7", int? port = 47731) =>
        _lan.FinishAsync(_asker.Public, IPAddress.Parse(from), new PairBack { Id = _ask, Name = name, Host = "HOST-1", Port = port }, Ct);

    [Fact]
    public async Task ItIsLetInAndKeptWhereTheMachineComesFrom()
    {
        await TypeAsync();
        (await GrantedAsync()).ShouldBeEmpty();

        (await KeepAsync(from: "::ffff:10.0.0.7")).Response.ShouldNotBeNull().Unreached.ShouldBeNull();

        (await GrantedAsync()).ShouldBe(["DE1"]);
        Held.ShouldHaveSingleItem().ShouldSatisfyAllConditions(h => h.Name.ShouldBe("DE1"), h => h.Address.ShouldBe("10.0.0.7:47731"), h => h.Host.ShouldBe("HOST-1"), h => HeldGrants.IsOf(h, _asker.Public).ShouldBeTrue());
        // Said again it is answered again, and changes nothing.
        (await KeepAsync(from: "10.0.0.8")).Success.ShouldBeTrue();
        Held.ShouldHaveSingleItem().Address.ShouldBe("10.0.0.7:47731");
    }

    [Fact]
    public async Task OnePairedOneWayCommandsThisNodeAndIsNotHeldHere()
    {
        (await KeepAsync()).ShouldSatisfyAllConditions(r => r.StatusCode.ShouldBe(409), r => r.Error.ShouldBe("it was stopped here, or nobody here has just typed that machine's code"));
        await TypeAsync(bothWays: false);

        (await _lan.FinishAsync(null, IPAddress.Parse("10.0.0.7"), new PairBack { Id = _ask, Name = "DE1", Host = "HOST-1" }, Ct)).StatusCode.ShouldBe(409);
        (await GrantedAsync()).ShouldBeEmpty();
        // Where its node is changes nothing about that: nobody here was told that this machine would command it.
        (await KeepAsync()).Success.ShouldBeTrue();
        (await GrantedAsync()).ShouldBe(["DE1"]);
        Held.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("LE1", 47731, "it asked as DE1, and now it says LE1, port 47731")]
    [InlineData("DE1", 0, "it asked as DE1, and now it says DE1, port 0")]
    [InlineData("DE1", null, "it asked as DE1, and now it says DE1")]
    [InlineData("me@de1", 47731, "it asked as DE1, and now it says nothing that is a name, port 47731")]
    public async Task WhatItDidNotAskAsIsRefusedAndLetsNobodyIn(string name, int? port, string why)
    {
        await TypeAsync();

        (await KeepAsync(name, port: port)).Error.ShouldBe(why);

        (await GrantedAsync()).ShouldBeEmpty();
        Held.ShouldBeEmpty();
        await ShouldBeOverAsync(why);
    }

    /// <summary>DE1 ends the pairing with a refusal, so it is over on this machine too, and the card with the code for DE1 says why.</summary>
    private async Task ShouldBeOverAsync(string why)
    {
        var card = _state.Cards().Where(c => c.Kind == CardKinds.PairReply).MaxBy(c => c.At).ShouldNotBeNull();
        (card.State, card.Outcome).ShouldBe((CardState.Closed, $"the codes were right, and this machine let nobody in: {why}. Start it again from DE1"));
        (await KeepAsync()).Error.ShouldBe("it was stopped here, or nobody here has just typed that machine's code");
    }

    [Fact]
    public async Task ACodeFromLongAgoCountsNoMore()
    {
        await TypeAsync();
        _time.Advance(NodeLan.CodeLifetime + TimeSpan.FromSeconds(1));

        (await KeepAsync()).StatusCode.ShouldBe(409);
        (await GrantedAsync()).ShouldBeEmpty();
        Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANodeThatDoesNotAnswerIsKeptAllTheSameAndSaidSo()
    {
        await TypeAsync();
        var noRoute = new SocketException((int)SocketError.HostUnreachable);
        _lan.AskBack = (_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "what a request says of it", noRoute);

        (await KeepAsync()).Response.ShouldNotBeNull().Unreached.ShouldBe(noRoute.Message);
        Held.ShouldHaveSingleItem().Address.ShouldBe("10.0.0.7:47731");
    }

    /// <summary>Looking for the machine's own node takes seconds, in which the person here can still change their mind.</summary>
    [Fact]
    public async Task APairingThatIsStoppedWhileTheOtherNodeIsLookedForLetsNobodyIn()
    {
        await TypeAsync();
        var there = _lan.AskBack;
        string? stopped = "not yet";
        _lan.AskBack = async (client, ct) =>
        {
            stopped = await _lan.AnswerAsync(_ask, allow: false, ct);
            return await there(client, ct);
        };

        (await KeepAsync()).StatusCode.ShouldBe(409);

        stopped.ShouldBeNull("it was stopped, and said so");
        (await GrantedAsync()).ShouldBeEmpty();
        Held.ShouldBeEmpty();
    }

    /// <summary>The two are paired once the fleet's book has it, and the other machine is told so. What cannot be written beside that is with the next round.</summary>
    [Fact]
    public async Task AMachineThatCouldNotBeKeptAtOnceIsWithTheNextRound()
    {
        await TypeAsync();
        var file = Path.Combine(_data, "client-grants.json");
        Directory.CreateDirectory(file);

        (await KeepAsync()).Success.ShouldBeTrue();
        Directory.Delete(file);
        Held.ShouldBeEmpty();
        _lan.Fleet = new NobodyThere();
        await _lan.TellFleetAsync(Ct);

        Held.ShouldHaveSingleItem().Name.ShouldBe("DE1");
        (await GrantedAsync()).ShouldBe(["DE1"]);
    }

    private sealed class NobodyThere : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [];
    }

    [Fact]
    public async Task OneThatOnlyCommandsAndCouldNotBeWrittenIsRefusedAndTheCardSaysWhy()
    {
        await TypeAsync(bothWays: false);
        Directory.CreateDirectory(Path.Combine(_data, "grants.json"));

        var refused = await KeepAsync(port: null);

        refused.StatusCode.ShouldBe(409);
        refused.Error.ShouldNotBeNull().ShouldStartWith("that could not be written here (");
        await ShouldBeOverAsync(refused.Error);
    }

    [Fact]
    public async Task AnotherNodeThereOrNoneOnThisMachinesLoopbackIsRefused()
    {
        await TypeAsync();
        Answers("LE1");
        (await KeepAsync()).Error.ShouldBe("its node is not at 10.0.0.7:47731, where it comes from (the one there is called LE1)");
        await ShouldBeOverAsync("its node is not at 10.0.0.7:47731, where it comes from (the one there is called LE1)");

        // As over a forward of SSH, which ends on this machine.
        _time.Advance(TimeSpan.FromMinutes(1));
        await TypeAsync();
        _lan.AskBack = (_, _) => throw new HttpRequestException("refused");
        (await KeepAsync(from: "127.0.0.1")).StatusCode.ShouldBe(409);
        Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyAMachinesNameThatIsNotThisOnesGoesOnTheCard()
    {
        foreach (var name in new[] { null, "", "DE 1", "DE1:1", "DE1234", "DE1 code 123 456", "me@de1" })
        {
            (await _lan.AskPairingAsync(name, bothWays: true, Ct)).Error.ShouldBe(NodeLan.SaysNoName, name);
        }
        (await _lan.AskPairingAsync("se1", bothWays: true, Ct)).ShouldSatisfyAllConditions(r => r.StatusCode.ShouldBe(409),
            r => r.Error.ShouldBe("This machine is called SE1 as well, and a machine is known by its name: give one of the two another (pilot settings set machine)"));
        (await _lan.AskPairingAsync("de1", bothWays: true, Ct)).Success.ShouldBeTrue();
    }
}
