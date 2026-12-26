using System.Net;
using System.Net.Sockets;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What is held follows the node by its machine name, not the address the two were paired at: a node that changes network keeps its
/// pairing, and proves it wherever it is found. Nodes on temporary loopback ports stand in for the machines; each test keeps its own client-grants.json.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class HeldGrantsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PairedTestMachine _machine = new();

    private string HeldFile => _machine.Held;

    public HeldGrantsTests() => HeldGrants.ForgetNames();

    public void Dispose()
    {
        HeldGrants.ForgetNames();
        _machine.Dispose();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    [Fact]
    public async Task APairedNodeIsFoundAtANewAddressOnlyOnceItHasProvedItselfThere()
    {
        var (portA, portB, portC) = (FreePort(), FreePort(), FreePort());
        var node = await NodeHarness.StartAsync(Ct, lanPort: portA, machine: "SE7");
        var held = NodeTargets.Held(HeldFile);
        held.SavePaired("SE7", $"127.0.0.1:{portA}", await _machine.PairWithAsync(node, "LE2"));
        await node.StopKeepingFolderAsync();
        await using var moved = await NodeHarness.StartAsync(Ct, lanPort: portB, machine: "SE7", folder: node.Folder);
        // Another machine that says it is called SE7 too.
        await using var other = await NodeHarness.StartAsync(Ct, lanPort: portC, machine: "SE7");
        HeldGrants.ForgetNames();

        using (var wrong = await NodeTargets.ConnectAsync($"127.0.0.1:{portC}", null, Ct, HeldFile))
        {
            (await Should.ThrowAsync<HttpRequestException>(() => wrong.SendAsync(Note("hi"), Ct))).GetBaseException().ShouldBeOfType<SealedRefusedException>();
        }
        held.Entries.ShouldHaveSingleItem().Address.ShouldBe($"127.0.0.1:{portA}");
        other.State.Snapshot().Notes.ShouldBeEmpty();

        using (var right = await NodeTargets.ConnectAsync($"127.0.0.1:{portB}", null, Ct, HeldFile))
        {
            (await right.SendAsync(Note("hi"), Ct)).Success.ShouldBeTrue();
        }
        held.Entries.ShouldHaveSingleItem().Address.ShouldBe($"127.0.0.1:{portB}");
        moved.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("LE2/tests");
    }

    /// <summary>One that is on the network, and was added over SSH as well, is reached through its forward when that is what is given. Where it is on the network stays the address on record.</summary>
    [Fact]
    public async Task TheForwardOfANodeTakesNotThePlaceOfItsAddress()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        var held = NodeTargets.Held(HeldFile);
        held.SavePaired("SE7", "192.168.1.20:47731", await _machine.PairWithAsync(node, "LE2"));
        SshNodeFile.In(Path.GetDirectoryName(Path.GetFullPath(HeldFile)) ?? "").Update(e => { e.Add(new SshNode("SE7", "me@far", port)); return true; });
        HeldGrants.ForgetNames();

        using (var there = await NodeTargets.ConnectAsync($"127.0.0.1:{port}", null, Ct, HeldFile))
        {
            (await there.SendAsync(Note("through ssh"), Ct)).Success.ShouldBeTrue();
        }

        node.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("through ssh");
        held.Entries.ShouldHaveSingleItem().ShouldSatisfyAllConditions(e => e.Address.ShouldBe("192.168.1.20:47731"), e => e.Before.ShouldBe(""));
    }

    /// <summary>A file as releases wrote it: tokens by address and by name, for nodes on the network and over SSH, beside pairings.</summary>
    private void WriteAsOlderPilotsDid(string pairing) => File.WriteAllText(HeldFile, $$"""
        {
          "LE1": { "token": "{{pairing}}", "address": "192.168.1.30:47731", "host": "DESKTOP-LE1" },
          "SE1": { "token": "of-the-network", "address": "192.168.1.20:47731" },
          "VM1": { "token": "over-ssh", "address": "127.0.0.1:50123" },
          "VM2": { "token": "over-ssh-too", "address": "", "forwarded": true },
          "192.168.1.40:47731": "of-the-network-too",
          "127.0.0.1:50124": "over-ssh-as-well"
        }
        """);

    [Fact]
    public async Task WhatIsNoPairingIsHeldForNobody()
    {
        var pairing = PairedTestMachine.PairingWithSomebody();
        WriteAsOlderPilotsDid(pairing);
        var held = NodeTargets.Held(HeldFile);

        held.Entries.ShouldHaveSingleItem().ShouldBe(new HeldGrant("LE1", "192.168.1.30:47731", pairing) { Host = "DESKTOP-LE1" });
        foreach (var name in new[] { "SE1", "VM1", "VM2" })
        {
            held.ByName(name).ShouldBeNull(name);
        }
        foreach (var address in new[] { "192.168.1.20:47731", "127.0.0.1:50123", "127.0.0.1:50124" })
        {
            held.At(address).ShouldBeNull(address);
        }
        // Who is at an address is asked once, and this one has said it.
        HeldGrants.Names["127.0.0.1:50124"] = "VM1";
        (await held.FindAsync("127.0.0.1:50124", Ct)).ShouldBe(new HeldLookup("VM1", null));
    }

    /// <summary>Any program of this user's may write the file before the node has started for the first time after its update, and the person is to read of each node all the same.</summary>
    [Fact]
    public void WhatOlderPilotsHeldStaysInTheFileUntilTheNodeTakesItOut()
    {
        WriteAsOlderPilotsDid(PairedTestMachine.PairingWithSomebody());
        var held = NodeTargets.Held(HeldFile);

        held.SavePaired("NA1", "192.168.1.50:47731", PairedTestMachine.PairingWithSomebody());
        // One that was paired since has its place in the file.
        held.SavePaired("se1", "192.168.1.20:47731", PairedTestMachine.PairingWithSomebody());

        var file = new HeldGrantFile(HeldFile);
        file.DropTokens().ShouldBe(
            [new HeldToken("VM1", "127.0.0.1:50123"), new HeldToken("VM2", ""), new HeldToken(null, "192.168.1.40:47731"), new HeldToken(null, "127.0.0.1:50124")], ignoreOrder: true);
        held.Entries.Select(e => e.Name).ShouldBe(["LE1", "NA1", "se1"]);
        File.ReadAllText(HeldFile).ShouldNotContain("over-ssh");
        File.ReadAllText(HeldFile).ShouldNotContain("of-the-network");
        file.DropTokens().ShouldBeEmpty("each is said once");
    }

    [Fact]
    public void AnAddressIsTheMachinesThatWasPairedThereLast()
    {
        var held = NodeTargets.Held(HeldFile);
        var (first, second) = (PairedTestMachine.PairingWithSomebody(), PairedTestMachine.PairingWithSomebody());
        held.SavePaired("VM1", "127.0.0.1:50123", first);

        held.SavePaired("VM2", "127.0.0.1:50123", second);

        // Read from the file afresh.
        NodeTargets.Held(HeldFile).Entries.ShouldBe([new HeldGrant("VM1", "", first), new HeldGrant("VM2", "127.0.0.1:50123", second)]);

        // One that was somewhere else before is looked for there from then on.
        held.SavePaired("VM1", "192.168.1.30:47731", first);
        held.KeepProved(held.ByName("VM1").ShouldNotBeNull(), "192.168.1.31:47731");
        held.KeepProved(held.ByName("VM2").ShouldNotBeNull(), "192.168.1.31:47731");

        NodeTargets.Held(HeldFile).Entries.ShouldBe([new HeldGrant("VM1", "192.168.1.30:47731", first), new HeldGrant("VM2", "192.168.1.31:47731", second) { Before = "127.0.0.1:50123" }]);
    }

    /// <summary>That goes for where it was before, too: whoever is proved there is there, and the one from before is somewhere else.</summary>
    [Fact]
    public void NoTwoMachinesHaveOneAddressHoweverTheyMove()
    {
        var held = NodeTargets.Held(HeldFile);
        var (de1, le1, se1) = (PairedTestMachine.PairingWithSomebody(), PairedTestMachine.PairingWithSomebody(), PairedTestMachine.PairingWithSomebody());
        const string A = "192.168.1.30:47731", B = "192.168.1.31:47731";
        held.SavePaired("DE1", B, de1);
        held.KeepProved(held.ByName("DE1").ShouldNotBeNull(), A);
        held.ByName("DE1").ShouldBe(new HeldGrant("DE1", A, de1) { Before = B });

        held.SavePaired("LE1", B, le1);
        held.ByName("DE1").ShouldBe(new HeldGrant("DE1", A, de1));

        held.SavePaired("SE1", "", se1);
        held.KeepProved(held.ByName("SE1").ShouldNotBeNull(), A);
        NodeTargets.Held(HeldFile).Entries.ShouldBe([new HeldGrant("DE1", "", de1), new HeldGrant("LE1", B, le1), new HeldGrant("SE1", A, se1)]);
    }

    /// <summary>What it is found at may have been announced by anybody. So where it was stays on record beside that, for however many addresses it is found at, until it answers there again or a person pairs with it.</summary>
    [Fact]
    public void WhereAMachineIsFoundTakesThePlaceOfNoAddressOnRecord()
    {
        var pairing = PairedTestMachine.PairingWithSomebody();
        new HeldGrants(HeldFile).SavePaired("SE1", "192.168.1.20:47731", pairing, "HOST");
        // Each time read from the file afresh, as another program does.
        HeldGrant Found(string at)
        {
            var held = new HeldGrants(HeldFile);
            held.KeepProved(held.Entries.ShouldHaveSingleItem(), at);
            return new HeldGrants(HeldFile).Entries.ShouldHaveSingleItem();
        }

        Found("10.0.0.7:47731").ShouldBe(new HeldGrant("SE1", "10.0.0.7:47731", pairing) { Host = "HOST", Before = "192.168.1.20:47731" });
        Found("10.0.0.8:47731").ShouldBe(new HeldGrant("SE1", "10.0.0.8:47731", pairing) { Host = "HOST", Before = "192.168.1.20:47731" });
        Found("192.168.1.20:47731").ShouldBe(new HeldGrant("SE1", "192.168.1.20:47731", pairing) { Host = "HOST" });
        File.ReadAllText(HeldFile).ShouldNotContain("before");

        Found("10.0.0.7:47731");
        new HeldGrants(HeldFile).SavePaired("SE1", "192.168.1.30:47731", pairing, "HOST");
        new HeldGrants(HeldFile).Entries.ShouldBe([new HeldGrant("SE1", "192.168.1.30:47731", pairing) { Host = "HOST" }]);
    }

    [Fact]
    public void AMachineHasOneNameHereAndIsForgottenByItsKey()
    {
        var held = new HeldGrants(HeldFile);
        var (one, other) = (PairedTestMachine.PairingWithSomebody(), PairedTestMachine.PairingWithSomebody());
        held.SavePaired("LE1", "10.0.0.6:47731", one);
        held.SavePaired("SE1", "10.0.0.5:47731", other);

        // It was given another name, and is not reached for now.
        held.SavePaired("LE2", "", one);

        held.Entries.Select(e => $"{e.Name} {e.Address}").Order().ShouldBe(["LE2 ", "SE1 10.0.0.5:47731"]);
        PairedNode.TryRead(one, out var peer).ShouldBeTrue();
        held.ForgetPeer(peer.ShouldNotBeNull()).ShouldBeTrue();
        held.ForgetPeer(peer).ShouldBeFalse();
        held.Entries.ShouldHaveSingleItem().Name.ShouldBe("SE1");
    }

    [Fact]
    public void AFileThatCannotBeOpenedIsNotTakenForAnEmptyOne()
    {
        var held = new HeldGrants(HeldFile);
        held.EntriesOrNull().ShouldNotBeNull().ShouldBeEmpty();
        held.SavePaired("SE1", "10.0.0.5:47731", PairedTestMachine.PairingWithSomebody());
        using (new FileStream(held.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            held.EntriesOrNull().ShouldBeNull();
        }
        held.EntriesOrNull().ShouldNotBeNull().ShouldHaveSingleItem().Name.ShouldBe("SE1");
    }

    [Fact]
    public async Task ANodeThatLetsThisMachineInNoMoreIsReportedAndNothingElseIsTried()
    {
        var (portA, portB, portC) = (FreePort(), FreePort(), FreePort());
        await using var a = await NodeHarness.StartAsync(Ct, lanPort: portA, machine: "SE7");
        await using var b = await NodeHarness.StartAsync(Ct, lanPort: portB, machine: "SE8");
        var held = NodeTargets.Held(HeldFile);
        held.SavePaired("SE7", $"127.0.0.1:{portA}", await _machine.PairWithAsync(a, "TE2"));
        held.SavePaired("SE8", $"127.0.0.1:{portB}", await _machine.PairWithAsync(b, "TE2"));
        var grant = (await b.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (await b.Client.SendAsync(new CommandRequest { Verb = Verbs.RevokeGrant, Target = Verbs.NodeTarget, Args = [grant.Id], Who = "gui" }, Ct)).Success.ShouldBeTrue();

        using var client = await NodeTargets.ConnectAsync($"127.0.0.1:{portB}", null, Ct, HeldFile);
        var refused = await client.SendAsync(Note("hi"), Ct);
        refused.Success.ShouldBeFalse();
        refused.Error.ShouldBe("SE8 no longer lets this machine in: pair the two again");
        b.State.Snapshot().Notes.ShouldBeEmpty();

        // For a node whose name nothing is held under there is nothing, SE7's neither.
        await using var c = await NodeHarness.StartAsync(Ct, lanPort: portC, machine: "SE9");
        (await held.FindAsync($"127.0.0.1:{portC}", Ct)).ShouldBe(new HeldLookup("SE9", null));
        held.Entries.Count.ShouldBe(2);
    }
}
