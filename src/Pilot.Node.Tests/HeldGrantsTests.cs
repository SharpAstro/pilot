using System.Net;
using System.Net.Sockets;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A held grant follows the node by its machine name, not the address it was connected at: a node that changes network keeps its
/// grant. A token stays on this machine's loopback, where its node's SSH forward starts. Nodes on temporary loopback ports stand in
/// for the machines; each test keeps its own client-grants.json.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class HeldGrantsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _tokens = Path.Combine(Path.GetTempPath(), "p2t", "hg-" + Guid.NewGuid().ToString("N")[..8], "client-grants.json");

    public HeldGrantsTests() => HeldGrants.ForgetNames();

    public void Dispose()
    {
        HeldGrants.ForgetNames();
        try
        {
            Directory.Delete(Path.GetDirectoryName(_tokens).ShouldNotBeNull(), recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    /// <summary>Asks the node for control and has its person Allow it, as a card there; the token.</summary>
    private static async Task<string> GrantTokenAsync(NodeHarness node, int port)
    {
        using var asking = NodeClient.Remote($"127.0.0.1:{port}");
        var ticket = (await asking.AskGrantAsync("tests@held", Ct)).Response.ShouldNotBeNull();
        var card = node.State.Cards(openOnly: true).First(c => c.Kind == NodeLan.AskedKind);
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [card.Choices[0].Label], Who = "controller" }, Ct)).Success.ShouldBeTrue();
        var token = (await asking.GrantTicketAsync(ticket.Id, Ct)).Response.ShouldNotBeNull().Token;
        token.ShouldNotBeNullOrEmpty();
        return token.ShouldNotBeNull();
    }

    private async Task<CommandResult?> NoteAtAsync(string endpoint)
    {
        using var client = await NodeTargets.ConnectAsync(endpoint, null, Ct, _tokens);
        return (await client.SendAsync(Note("hi"), Ct)).Response;
    }

    [Fact]
    public async Task ANodeThatMovedAddressIsReachedWithItsHeldTokenAndNoNewConnect()
    {
        var (portA, portB) = (FreePort(), FreePort());
        var first = await NodeHarness.StartAsync(Ct, lanPort: portA, machine: "SE7");
        string folder = first.Folder;
        var token = await GrantTokenAsync(first, portA);
        NodeTargets.Held(_tokens).SaveNamed("SE7", $"127.0.0.1:{portA}", token);
        await first.StopKeepingFolderAsync();

        // The same node, on the same data, answering at another address.
        await using var second = await NodeHarness.StartAsync(Ct, lanPort: portB, machine: "SE7", folder: folder);
        HeldGrants.ForgetNames();

        var reached = await NoteAtAsync($"127.0.0.1:{portB}");
        reached.ShouldNotBeNull().Ok.ShouldBeTrue();
        second.State.Snapshot().Notes.ShouldHaveSingleItem();

        var held = NodeTargets.Held(_tokens).Entries.ShouldHaveSingleItem();
        (held.Name, held.Address, held.Token).ShouldBe(("SE7", $"127.0.0.1:{portB}", token));
    }

    [Fact]
    public async Task APairedNodeIsFoundAtANewAddressOnlyOnceItHasProvedItselfThere()
    {
        var (portA, portB, portC) = (FreePort(), FreePort(), FreePort());
        using var machine = new PairedTestMachine();
        var node = await NodeHarness.StartAsync(Ct, lanPort: portA, machine: "SE7");
        var held = NodeTargets.Held(machine.Held);
        held.SavePaired("SE7", $"127.0.0.1:{portA}", await machine.PairWithAsync(node, "laptop"));
        await node.StopKeepingFolderAsync();
        await using var moved = await NodeHarness.StartAsync(Ct, lanPort: portB, machine: "SE7", folder: node.Folder);
        // Another machine that says it is called SE7 too.
        await using var other = await NodeHarness.StartAsync(Ct, lanPort: portC, machine: "SE7");
        HeldGrants.ForgetNames();

        using (var wrong = await NodeTargets.ConnectAsync($"127.0.0.1:{portC}", null, Ct, machine.Held))
        {
            (await Should.ThrowAsync<HttpRequestException>(() => wrong.SendAsync(Note("hi"), Ct))).GetBaseException().ShouldBeOfType<SealedRefusedException>();
        }
        held.Entries.ShouldHaveSingleItem().Address.ShouldBe($"127.0.0.1:{portA}");
        other.State.Snapshot().Notes.ShouldBeEmpty();

        using (var right = await NodeTargets.ConnectAsync($"127.0.0.1:{portB}", null, Ct, machine.Held))
        {
            (await right.SendAsync(Note("hi"), Ct)).Success.ShouldBeTrue();
        }
        held.Entries.ShouldHaveSingleItem().Address.ShouldBe($"127.0.0.1:{portB}");
        moved.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("laptop/tests");
    }

    [Fact]
    public async Task AnOldAddressKeyedFileIsRekeyedByNameTheFirstTimeTheAddressAnswersAndStillWorks()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        var token = await GrantTokenAsync(node, port);
        Directory.CreateDirectory(Path.GetDirectoryName(_tokens).ShouldNotBeNull());
        File.WriteAllText(_tokens, $$"""{ "127.0.0.1:{{port}}": "{{token}}" }""");
        NodeTargets.TokenFor($"127.0.0.1:{port}", _tokens).ShouldBe(token);

        (await NoteAtAsync($"127.0.0.1:{port}")).ShouldNotBeNull().Ok.ShouldBeTrue();

        var held = NodeTargets.Held(_tokens).Entries.ShouldHaveSingleItem();
        (held.Name, held.Address, held.Token).ShouldBe(("SE7", $"127.0.0.1:{port}", token));
        File.ReadAllText(_tokens).ShouldContain("\"SE7\"");
        (await NoteAtAsync($"127.0.0.1:{port}")).ShouldNotBeNull().Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task ATokenForANodeAlreadyHeldUnderItsNameReplacesTheOneBeforeWithoutASecondEntry()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port, machine: "SE7");
        var held = NodeTargets.Held(_tokens);
        held.SaveNamed("SE7", $"127.0.0.1:{FreePort()}", "stale-token");

        held.SaveNamed("se7", $"127.0.0.1:{port}", await GrantTokenAsync(node, port));

        var after = NodeTargets.Held(_tokens).Entries.ShouldHaveSingleItem();
        (after.Name, after.Address).ShouldBe(("se7", $"127.0.0.1:{port}"));
        after.Token.ShouldNotBe("stale-token");
        (await NoteAtAsync($"127.0.0.1:{port}")).ShouldNotBeNull().Ok.ShouldBeTrue();
    }

    [Fact]
    public void ATokenThatWentOverTheNetworkIsOutOfUseUntilThePairingWithItsNodeHandsItBack()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_tokens).ShouldNotBeNull());
        File.WriteAllText(_tokens, $$"""
            {
              "LE1": { "token": "{{PairedTestMachine.PairingWithSomebody()}}", "address": "192.168.1.30:47731" },
              "SE1": { "token": "sent-in-the-clear", "address": "192.168.1.20:47731" },
              "VM1": { "token": "over-ssh", "address": "127.0.0.1:50123" },
              "VM2": { "token": "over-ssh-too", "address": "", "forwarded": true },
              "NA2": { "token": "blanked-from-the-network", "address": "" },
              "192.168.1.40:47731": "sent-in-the-clear-too",
              "127.0.0.1:50124": "over-ssh-as-well"
            }
            """);
        var held = NodeTargets.Held(_tokens);

        held.Entries.Select(e => e.Key).ShouldBe(["LE1", "VM1", "VM2", "127.0.0.1:50124"]);
        held.TokenFor("192.168.1.20:47731").ShouldBeNull();
        held.ByName("SE1").ShouldBeNull();
        // One an older pilot blanked is not known to have been over SSH.
        held.ByName("NA2").ShouldBeNull();
        held.OutOfUse.Select(e => e.Key).ShouldBe(["NA2", "SE1", "192.168.1.40:47731"], ignoreOrder: true);

        // Another write leaves it where it is, and brings it back into use neither when its address is another node's now.
        held.SavePaired("NA1", "192.168.1.20:47731", PairedTestMachine.PairingWithSomebody()).ShouldBeNull("what SE1 had is not NA1's");
        held.Entries.Select(e => e.Key).ShouldBe(["LE1", "NA1", "VM1", "VM2", "127.0.0.1:50124"]);
        File.ReadAllText(_tokens).ShouldContain("\"sent-in-the-clear\"");

        held.SavePaired("SE1", "192.168.1.21:47731", PairedTestMachine.PairingWithSomebody()).ShouldBe("sent-in-the-clear");
        held.SavePaired("SE2", "192.168.1.40:47731", PairedTestMachine.PairingWithSomebody()).ShouldBe("sent-in-the-clear-too");

        held.Entries.Select(e => e.Key).ShouldBe(["LE1", "NA1", "SE1", "SE2", "VM1", "VM2", "127.0.0.1:50124"]);
        File.ReadAllText(_tokens).ShouldNotContain("sent-in-the-clear");
    }

    [Fact]
    public void ATokenOverSshTakesThePlaceOfOneOutOfUse()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_tokens).ShouldNotBeNull());
        File.WriteAllText(_tokens, """{ "VM1": { "token": "sent-in-the-clear", "address": "10.0.0.8:47731" } }""");
        var held = NodeTargets.Held(_tokens);

        held.SaveNamed("vm1", "127.0.0.1:50123", "over-ssh");

        held.Entries.ShouldHaveSingleItem().Token.ShouldBe("over-ssh");
        File.ReadAllText(_tokens).ShouldNotContain("sent-in-the-clear");
    }

    [Fact]
    public void ATokenWhoseForwardsPortAnotherNodeHasNowStaysInUse()
    {
        var held = NodeTargets.Held(_tokens);
        held.SaveNamed("VM1", "127.0.0.1:50123", "over-ssh");

        held.SaveNamed("VM2", "127.0.0.1:50123", "over-ssh-too");

        // Read from the file afresh.
        var moved = NodeTargets.Held(_tokens).ByName("VM1").ShouldNotBeNull();
        (moved.Address, moved.Token).ShouldBe(("", "over-ssh"));
    }

    [Fact]
    public void ForgetDropsATokenThatIsOutOfUse()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_tokens).ShouldNotBeNull());
        File.WriteAllText(_tokens, """{ "SE1": { "token": "sent-in-the-clear", "address": "10.0.0.8:47731" } }""");
        var held = NodeTargets.Held(_tokens);

        held.Forget("se1").ShouldBeTrue();

        held.OutOfUse.ShouldBeEmpty();
        File.ReadAllText(_tokens).ShouldNotContain("sent-in-the-clear");
    }

    [Fact]
    public void AMachineHasOneNameHereAndIsForgottenByItsKey()
    {
        var held = new HeldGrants(_tokens);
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
        var held = new HeldGrants(_tokens);
        held.EntriesOrNull().ShouldNotBeNull().ShouldBeEmpty();
        held.SavePaired("SE1", "10.0.0.5:47731", PairedTestMachine.PairingWithSomebody());
        using (new System.IO.FileStream(held.FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            held.EntriesOrNull().ShouldBeNull();
        }
        held.EntriesOrNull().ShouldNotBeNull().ShouldHaveSingleItem().Name.ShouldBe("SE1");
    }

    [Fact]
    public async Task ATokenStaysAtItsForwardWhateverSaysElsewhereThatItIsItsNode()
    {
        var held = NodeTargets.Held(_tokens);
        held.SaveNamed("VM1", "127.0.0.1:50123", "over-ssh");
        // Who is at an address is asked once, and this one has said it.
        HeldGrants.Names["10.0.0.4:47731"] = "VM1";

        var found = await held.FindAsync("10.0.0.4:47731", Ct);

        (found.Name, found.Token).ShouldBe(("VM1", (string?)null));
        held.Entries.ShouldHaveSingleItem().Address.ShouldBe("127.0.0.1:50123");
    }

    [Fact]
    public async Task ANameHeldByATokenIsFoundAtItsForwardWithoutListeningOnTheLan()
    {
        NodeTargets.Held(_tokens).SaveNamed("VM1", "127.0.0.1:50123", "over-ssh");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _tokens);
        try
        {
            var found = await NodeTargets.ResolveAsync("vm1", Ct, ssh: new SshNodeFile(Path.Combine(Path.GetDirectoryName(_tokens).ShouldNotBeNull(), "ssh-nodes.json")),
                discover: (_, _, _) => throw new InvalidOperationException("the LAN was listened to for a node held by a token"));

            found.ShouldBe(("VM1@127.0.0.1:50123", false, (string?)null));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
        }
    }

    [Fact]
    public async Task ANodeAnsweringUnderAHeldNameButRefusingTheTokenIsReportedAndNoOtherEntrysTokenIsSent()
    {
        var (portA, portB) = (FreePort(), FreePort());
        await using var a = await NodeHarness.StartAsync(Ct, lanPort: portA, machine: "SE7");
        await using var b = await NodeHarness.StartAsync(Ct, lanPort: portB, machine: "SE8");
        var tokenA = await GrantTokenAsync(a, portA);
        var held = NodeTargets.Held(_tokens);
        held.SaveNamed("SE7", $"127.0.0.1:{portA}", tokenA);
        held.SaveNamed("SE8", $"127.0.0.1:{portB}", "revoked-token");

        using var client = await NodeTargets.ConnectAsync($"127.0.0.1:{portB}", null, Ct, _tokens);
        var refused = await client.SendAsync(Note("hi"), Ct);
        refused.Success.ShouldBeFalse();
        refused.Error.ShouldBe("SE8 no longer lets this machine in: pair the two again");
        b.State.Snapshot().Notes.ShouldBeEmpty();

        // A node whose name nothing holds is sent no token, not SE7's.
        var portC = FreePort();
        await using var c = await NodeHarness.StartAsync(Ct, lanPort: portC, machine: "SE9");
        var lookup = await held.FindAsync($"127.0.0.1:{portC}", Ct);
        (lookup.Name, lookup.Token).ShouldBe(("SE9", (string?)null));
        NodeTargets.Held(_tokens).Entries.Count.ShouldBe(2);
    }
}
