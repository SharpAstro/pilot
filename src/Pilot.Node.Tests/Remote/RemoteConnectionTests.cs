using System.Security.Cryptography;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>A device on another network that reaches a node through the relay: who gets in and who does not, what ends a connection, and that all of it is in the audit log.</summary>
public sealed class RemoteConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task APairedDeviceSeesTheNodeFromAnotherNetworkAndTheRelaySeesNothing()
    {
        // The time stands still: how long a connection lasted is in the log.
        await using var world = await RemoteWorld.StartAsync(time: new RemoteTime(DateTimeOffset.UtcNow));
        var device = await world.PairAsync("LE1");

        using (var client = await device.ConnectAsync())
        {
            client.Answer.Until.ShouldNotBeNull();
            var (status, body) = await client.SeeAsync(NodeWire.NodeRoute);
            status.ShouldBe(200, body);
            body.ShouldContain("\"machinePrefix\":\"DU1\"");
            (await client.SeeAsync(NodeWire.SessionsRoute)).Status.ShouldBe(200);
        }
        await world.AuditSaysAsync("Disconnected");

        world.Audit.ShouldBe(
        [
            "-: pilot started, with remote connections on (changed, no device may connect yet; signed in with GitHub as ada)",
            "-: LE1 paired, so it may connect (changed)",
            "LE1: Connected (allowed)",
            "LE1: Asked which computer this is (allowed)",
            "LE1: Viewed the sessions (allowed)",
            "LE1: Disconnected (allowed, after 0 s, 2 requests)",
        ]);
        world.Relay.Passed.Length.ShouldBeGreaterThan(500);
        // No short ones: three letters come up in encrypted bytes by chance.
        foreach (var plain in new[] { "HTTP/1.1", NodeWire.NodeRoute, "machinePrefix" })
        {
            world.Relay.Passed.ShouldNotContain(plain);
        }
    }

    [Fact]
    public async Task ADeviceThatWasNeverPairedHearsWhyAndNothingElse()
    {
        await using var world = await RemoteWorld.StartAsync();
        var stranger = await world.StrangerAsync();

        var (connection, answer) = await stranger.AskAsync();

        answer.Refused.ShouldBe("it is not paired with DU1: pair the two in person first");
        answer.Until.ShouldBeNull();
        // Whatever it sends then, nobody is there any more.
        (await connection.ReadAsync(new byte[1], Ct)).ShouldBe(0);
        world.Audit.ShouldContain($"?: Tried to connect (refused, {answer.Refused})");
        world.Get<RemoteAudit>().Read().Entries[0].Key.ShouldBe(RemoteAccess.ShortOf(stranger.Key));
    }

    [Fact]
    public async Task ALoginThatDoesNotCountLetsNobodyIn()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync();
        using var other = RSA.Create(2048);

        var tries = new (string Login, string Why)[]
        {
            (world.Google.Of("4712"), "its login is of another GitHub account than DU1 is signed in as"),
            (world.Google.Of(goodFor: TimeSpan.FromSeconds(-1)), "its login is over"),
            (world.Google.Of(by: other), "its login is not signed by Google"),
            ("no login at all", "what it showed is no login"),
        };
        foreach (var (login, why) in tries)
        {
            device.Login = login;
            (await device.RefusedAsync()).ShouldBe(why);
            world.Audit[^1].ShouldBe($"LE1: Tried to connect (refused, {why})");
        }

        device.Login = null;
        (await device.RefusedAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task WhoeverAsksForAnotherComputerOrSaysNothingThatIsKnownGetsNoAnswer()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync();
        using var another = LanDeviceKey.Create();

        await Should.ThrowAsync<SealedRefusedException>(() => device.AskAsync(another.Public));
        await world.AuditSaysAsync("it asked for another computer, or did not say who it is");

        await using (var plain = await device.JoinAsync())
        {
            await plain.WriteAsync("GET /api/v1/node HTTP/1.1\r\nHost: du1\r\n\r\n"u8.ToArray(), Ct);
            (await plain.ReadAsync(new byte[1], Ct)).ShouldBe(0);
        }

        world.Audit.Count(e => e.Contains("did not say who it is", StringComparison.Ordinal)).ShouldBe(2);
        // The node waits again, and whoever may come still does.
        (await device.RefusedAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task WhatThePersonEndsIsOverAtOnce()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync("LE1");

        // This one device, which may come again.
        using (var client = await device.ConnectAsync())
        {
            (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
            (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Disconnect, "le1")).ShouldSatisfyAllConditions(r => r.Error.ShouldBeNull(), r => r.Way.ShouldBe("le1 is disconnected; it may connect again"));
            (await client.IsOverAsync()).ShouldBeTrue();
        }
        await world.AuditSaysAsync("1 request; ended at this computer");

        // Until it is switched off.
        using (var client = await device.ConnectAsync())
        {
            (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
            (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Block, "LE1")).Error.ShouldBeNull();
            (await client.IsOverAsync()).ShouldBeTrue();
        }
        await world.AuditSaysAsync("LE1 was switched off for remote connections");
        world.Audit.ShouldContain("-: LE1 switched off (changed)");
        (await device.RefusedAsync()).ShouldBe("LE1 is switched off for remote connections on DU1");
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Disconnect, "LE1")).Error.ShouldBe("LE1 is not connected");

        // It stays paired, and may connect once it is switched on again.
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Allow, "LE1")).Error.ShouldBeNull();
        world.Audit[^1].ShouldBe("-: LE1 switched on (changed)");
        (await device.RefusedAsync()).ShouldBeNull();
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Allow, "XX9")).Error.ShouldBe("no device called XX9 is paired with DU1");
    }

    [Fact]
    public async Task ADeviceThatIsUnpairedIsGoneAtOnce()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync("LE1");
        using var client = await device.ConnectAsync();
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);

        var grant = (await world.Node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (await world.AtNodeAsync(Verbs.RevokeGrant, grant.Id)).Error.ShouldBeNull();

        (await client.IsOverAsync()).ShouldBeTrue();
        await world.AuditSaysAsync("its pairing was taken back");
        (await device.RefusedAsync()).ShouldBe("it is not paired with DU1: pair the two in person first");
    }

    [Fact]
    public async Task AConnectionLastsNoLongerThanItsLogin()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync();
        device.Login = world.Google.Of(goodFor: TimeSpan.FromSeconds(2));

        using var client = await device.ConnectAsync();
        client.Answer.Until.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow + TimeSpan.FromSeconds(2));

        await world.AuditSaysAsync("its login is over");
        (await client.IsOverAsync()).ShouldBeTrue();
    }

    // A millisecond less than nothing would be no end at all to a timer.
    [Theory]
    [InlineData(90, 90)]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(-2, 0)]
    public void ALoginThatEndedWhileTheDeviceWasLetInIsGoodForNothingMore(int left, int rest)
    {
        var now = new DateTimeOffset(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);

        RemoteAccess.Rest(now.AddMilliseconds(left), now).ShouldBe(TimeSpan.FromMilliseconds(rest));
    }

    [Fact]
    public async Task ALoginThatIsGoodForLongerLetsNobodyStayForMoreThanAnHour()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync();
        device.Login = world.Google.Of(goodFor: TimeSpan.FromHours(20));

        using var client = await device.ConnectAsync();

        client.Answer.Until.ShouldNotBeNull().ShouldBeLessThanOrEqualTo(DateTimeOffset.UtcNow + TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task ADeviceHasOnlySoManyConnectionsAtOnce()
    {
        await using var world = await RemoteWorld.StartAsync();
        var device = await world.PairAsync();
        var open = new List<RemoteTestClient>();
        try
        {
            for (var i = 0; i < 8; i++)
            {
                open.Add(await device.ConnectAsync());
            }

            (await device.RefusedAsync()).ShouldBe("it connects too often: wait a minute");
            (await open[0].SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        }
        finally
        {
            open.ForEach(c => c.Dispose());
        }
    }

    [Fact]
    public async Task WhoeverKeepsTryingDoesNotFillTheLog()
    {
        // One more line is let in every five seconds, so the time only passes where the test says so.
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        var stranger = await world.StrangerAsync();
        const int Lines = 30;

        for (var i = 0; i < Lines + 5; i++)
        {
            (await stranger.RefusedAsync()).ShouldNotBeNull();
        }

        // The others are counted only, and the next line says how many.
        world.Audit.Count(e => e.Contains("Tried to connect", StringComparison.Ordinal)).ShouldBe(Lines);
        time.Pass(TimeSpan.FromSeconds(5));
        (await stranger.RefusedAsync()).ShouldNotBeNull();
        world.Audit.Count(e => e.Contains("Tried to connect", StringComparison.Ordinal)).ShouldBe(Lines + 1);
        world.Audit[^1].ShouldContain("; 5 more tries were only counted since the line before");
    }

    [Fact]
    public async Task WhileTheLogCannotBeWrittenNobodyIsConnectedAndNobodyGetsIn()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        var device = await world.PairAsync();
        using var client = await device.ConnectAsync();
        using var second = await device.ConnectAsync();
        var file = Directory.EnumerateFiles(world.Get<RemoteAudit>().Folder).ShouldHaveSingleItem();

        await using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (status, body) = await client.SeeAsync(NodeWire.SessionsRoute);
            status.ShouldBe(503);
            body.ShouldContain("the audit log of DU1 cannot be written, so there are no remote connections");
            // The other one is ended too, though it asked for nothing.
            (await second.IsOverAsync()).ShouldBeTrue();
            (await world.PageAsync()).ShouldSatisfyAllConditions(p => p.On.ShouldBeTrue(), p => p.State.ShouldBe(RemoteStates.NoLog));
        }

        // It is tried again by itself, and says that there was a gap.
        time.Pass(TimeSpan.FromSeconds(31));
        (await world.PageAsync()).State.ShouldNotBe(RemoteStates.NoLog);
        world.Audit.ShouldContain("-: The audit log can be written again (changed, every remote connection was ended when it could not be; LE1 may connect; signed in with GitHub as ada)");
        // Each of the two has its end, wherever it was by then.
        await RemoteWorld.UntilAsync(() => world.Get<RemoteAudit>().WithoutEnd.Length == 0, () => string.Join('\n', world.Audit));
        world.Audit.Count(l => l.StartsWith("LE1: Disconnected", StringComparison.Ordinal)).ShouldBe(2);
        (await device.RefusedAsync()).ShouldBeNull();
    }

    [Fact]
    public async Task ThePageSaysWhoIsConnectedAndWhoWas()
    {
        await using var world = await RemoteWorld.StartAsync();
        var (laptop, _) = (await world.PairAsync("LE1"), await world.PairAsync("SE1"));
        await world.WaitsAsync();
        (await world.PageAsync()).ShouldSatisfyAllConditions(
            p => p.State.ShouldBe(RemoteStates.Ready),
            p => p.Devices.Select(d => (d.Name, d.Allowed, d.LastConnected)).ShouldBe([("LE1", true, null), ("SE1", true, null)]));

        using (var client = await laptop.ConnectAsync())
        {
            (await client.SeeAsync(NodeWire.SessionsRoute)).Status.ShouldBe(200);
            var now = await world.PageAsync();
            now.State.ShouldBe(RemoteStates.Connected);
            now.Devices[0].ShouldSatisfyAllConditions(d => d.ConnectedSince.ShouldNotBeNull(), d => d.LastRequest.ShouldNotBeNull(), d => d.Key.ShouldBe(RemoteAccess.ShortOf(laptop.Key)));
            now.Audit[0].What.ShouldBe("Viewed the sessions");
            now.AuditCount.ShouldBe(world.Audit.Length);
        }

        await world.AuditSaysAsync("Disconnected");
        (await world.PageAsync()).Devices[0].ShouldSatisfyAllConditions(d => d.ConnectedSince.ShouldBeNull(), d => d.LastConnected.ShouldNotBeNull(), d => d.LastEnded.ShouldNotBeNull());
    }

}
