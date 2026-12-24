using System.Net;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The asked node's half of a pairing both ways, on SE1: once its person said yes to DE1, DE1's program says where its own node is, and SE1 keeps that as if its person had asked from there.
/// </summary>
public sealed class WayBackTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _data = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "wb-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly MovedTime _time = new();
    private readonly NodeLan _lan;
    private readonly LanDeviceKey _asker = LanDeviceKey.Create();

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
        _lan = new NodeLan(new NodeState(new InMemoryJournal(), _time), new NodeOptions("/s", _data, MachinePrefix: "SE1"), _time);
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

    /// <summary>DE1 asks, and SE1's person says yes: to a pairing both ways when it named its node.</summary>
    private async Task AllowAsync(string? node = "DE1")
    {
        var ticket = (await _lan.AskPairingAsync("me@de1", Ct, node)).Response.ShouldNotBeNull();
        var asker = new LanPairingAsker(_asker, new LanPairingLimit(_time));
        asker.TryShowKey(ticket.Commitment.ShouldNotBeNull(), out var key, out _).ShouldBeTrue();
        _lan.ShowKey(ticket.Id, key.ShouldNotBeNull()).Success.ShouldBeTrue();
        (await _lan.AnswerAsync(ticket.Id, allow: true, byPerson: true, Ct)).ShouldBeNull();
    }

    private Task<ResponseEnvelope<PairedBack>> KeepAsync(string name = "DE1", string from = "10.0.0.7", int port = 47731) =>
        _lan.KeepWayBackAsync(_asker.Public, IPAddress.Parse(from), new PairBack { Name = name, Host = "HOST-1", Port = port }, Ct);

    [Fact]
    public async Task ItIsKeptOnceForEachYesWhereTheMachineComesFrom()
    {
        await AllowAsync();

        (await KeepAsync(from: "::ffff:10.0.0.7")).Response.ShouldNotBeNull().Unreached.ShouldBeNull();

        Held.ShouldHaveSingleItem().ShouldSatisfyAllConditions(h => h.Name.ShouldBe("DE1"), h => h.Address.ShouldBe("10.0.0.7:47731"), h => h.Host.ShouldBe("HOST-1"), h => HeldGrants.IsOf(h, _asker.Public).ShouldBeTrue());
        (await KeepAsync(from: "10.0.0.8")).StatusCode.ShouldBe(409);
        Held.ShouldHaveSingleItem().Address.ShouldBe("10.0.0.7:47731");
    }

    [Fact]
    public async Task OneThatWasNotAllowedBothWaysOrNotAtAllHasNone()
    {
        (await KeepAsync()).ShouldSatisfyAllConditions(r => r.StatusCode.ShouldBe(409), r => r.Error.ShouldBe("nobody here has just allowed that machine a pairing both ways"));
        await AllowAsync(node: null);
        (await KeepAsync()).StatusCode.ShouldBe(409);
        (await _lan.KeepWayBackAsync(null, IPAddress.Parse("10.0.0.7"), new PairBack { Name = "DE1", Host = "HOST-1", Port = 47731 }, Ct)).StatusCode.ShouldBe(409);
        Held.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("LE1", 47731)]
    [InlineData("DE1", 0)]
    public async Task WhatWasNotOnTheCardIsRefusedAndTheYesIsUsedUp(string name, int port)
    {
        await AllowAsync();

        (await KeepAsync(name, port: port)).Error.ShouldBe($"the card here said that it is DE1, and now it says {name}, port {port}");
        (await KeepAsync()).StatusCode.ShouldBe(409);
        Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task AYesFromLongAgoCountsNoMore()
    {
        await AllowAsync();
        _time.Advance(NodeLan.CodeLifetime + TimeSpan.FromSeconds(1));

        (await KeepAsync()).StatusCode.ShouldBe(409);
        Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task ANodeThatDoesNotAnswerIsKeptAllTheSameAndSaidSo()
    {
        await AllowAsync();
        _lan.AskBack = (_, _) => throw new HttpRequestException("no route to it");

        (await KeepAsync()).Response.ShouldNotBeNull().Unreached.ShouldBe("no route to it");
        Held.ShouldHaveSingleItem().Address.ShouldBe("10.0.0.7:47731");
    }

    [Fact]
    public async Task AnotherNodeThereOrNoneOnThisMachinesLoopbackIsRefused()
    {
        await AllowAsync();
        Answers("LE1");
        (await KeepAsync()).Error.ShouldBe("its node is not at 10.0.0.7:47731, where it comes from (the one there is called LE1)");

        // As over a forward of SSH, which ends on this machine.
        await AllowAsync();
        _lan.AskBack = (_, _) => throw new HttpRequestException("refused");
        (await KeepAsync(from: "127.0.0.1")).StatusCode.ShouldBe(409);
        Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyAPlainNameThatIsNotThisNodesOwnGoesOnTheCard()
    {
        foreach (var name in new[] { "", "a b", "x:1", new string('x', 61) })
        {
            (await _lan.AskPairingAsync("me@de1", Ct, name)).Success.ShouldBeFalse(name);
        }
        (await _lan.AskPairingAsync("me@se1", Ct, "se1")).ShouldSatisfyAllConditions(r => r.StatusCode.ShouldBe(409),
            r => r.Error.ShouldBe("This node is called SE1 as well, and one commands the other by its name: give one of the two another (pilot settings set machine)"));
        (await _lan.AskPairingAsync("me@de1", Ct, "DE1")).Success.ShouldBeTrue();
    }
}
