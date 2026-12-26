using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A token goes along with every request, and on a network anybody could read it there and use it. So a node on the network gives out none and takes none, whatever it gave
/// before; a node that listens on its own loopback only, and so is reached over SSH, still does. And no machine sends one anywhere but to its own loopback, where an SSH forward starts.
/// </summary>
public sealed class NoTokensOnTheNetworkTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CommandRequest Note(string text) => new() { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = [text], Who = "tests" };

    private static string At(NodeHarness node) => $"127.0.0.1:{node.Options.LanPort}";

    [Fact]
    public async Task AnAskForATokenIsRefusedWithWhatToDoInsteadAndNobodyIsAsked()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", onTheNetwork: true);
        // As an older pilot asks, which knows no other way and shows what it is told.
        using var asking = new HttpClient { BaseAddress = new Uri($"http://{At(node)}/") };

        using var answer = await asking.PostAsJsonAsync(NodeWire.GrantsRoute, new GrantRequest { Name = "NA2" }, PilotJsonContext.Default.GrantRequest, Ct);
        var refused = (await answer.Content.ReadFromJsonAsync(PilotJsonContext.Default.ResponseEnvelopeGrantTicket, Ct)).ShouldNotBeNull();

        (refused.Success, refused.StatusCode, refused.Error).ShouldBe((false, 403, NodeLan.PairInstead));
        node.State.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheTokensGivenBeforeEndAndThePairingsStay()
    {
        using var laptop = new PairedTestMachine();
        var before = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7");
        var token = await PairedTestMachine.TokenAsync(before, "NA2");
        var pairing = await laptop.PairWithAsync(before, "LE2");
        (await before.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().Length.ShouldBe(2);
        await before.StopKeepingFolderAsync();

        var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", folder: before.Folder, onTheNetwork: true);

        // Ended at the start, with nobody having asked for anything yet.
        var kept = await File.ReadAllTextAsync(Path.Combine(node.Options.DataFolder, "grants.json"), Ct);
        kept.ShouldNotContain("NA2");
        kept.ShouldContain("LE2");

        // As an older pilot sends it, which knows nothing of where a token may go.
        using (var older = new HttpClient { BaseAddress = new Uri($"http://{At(node)}/") })
        {
            older.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var answer = await older.PostAsJsonAsync(NodeWire.CommandsRoute, Note("with the old token"), PilotJsonContext.Default.CommandRequest, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await answer.Content.ReadFromJsonAsync(PilotJsonContext.Default.ResponseEnvelopeCommandResult, Ct)).ShouldNotBeNull().Error.ShouldBe(NodeLan.PairInstead);
        }
        var left = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        (left.Name, left.Paired).ShouldBe(("LE2", true));
        using var paired = NodeClient.Remote(At(node), pairing, "SE7", laptop.Keys);
        (await paired.SendAsync(Note("encrypted"), Ct)).Success.ShouldBeTrue();
        node.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("LE2/tests");

        // They are gone for good: a node that goes back to its loopback takes none of them again.
        await node.StopKeepingFolderAsync();
        await using var after = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", folder: before.Folder);
        (await after.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem().Name.ShouldBe("LE2");
    }

    // The node looks into a file that it could not read again and again, and for that moment nobody can write it.
    private static async Task WriteOnceFreeAsync(string file, string text)
    {
        for (var left = 100; ; left--)
        {
            try
            {
                await File.WriteAllTextAsync(file, text, Ct);
                return;
            }
            catch (IOException) when (left > 0)
            {
                await Task.Delay(20, Ct);
            }
        }
    }

    [Fact]
    public async Task ADamagedGrantsFileDoesNotStopTheNodeAndIsReadAgain()
    {
        using var laptop = new PairedTestMachine();
        var before = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", onTheNetwork: true);
        var pairing = await laptop.PairWithAsync(before, "LE2");
        await before.StopKeepingFolderAsync();
        var file = Path.Combine(before.Options.DataFolder, "grants.json");
        var whole = await File.ReadAllTextAsync(file, Ct);
        await File.WriteAllTextAsync(file, "{ not json", Ct);

        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", folder: before.Folder, onTheNetwork: true);

        (await node.Client.SendAsync(Note("on the socket"), Ct)).Success.ShouldBeTrue();
        await WriteOnceFreeAsync(file, whole);
        using var paired = NodeClient.Remote(At(node), pairing, "SE7", laptop.Keys);
        (await paired.SendAsync(Note("from the network"), Ct)).Success.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANodeSaysWhetherItGivesTokensAndMayBePairedWithEitherWay(bool onTheNetwork)
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE7", onTheNetwork: onTheNetwork);
        using var asking = NodeClient.Remote(At(node));

        var info = await asking.GetNodeAsync(Ct);

        (info.CanPair, info.GivesTokens).ShouldBe((true, !onTheNetwork));
    }

    [Theory]
    [InlineData("127.0.0.1:50123", true)]
    [InlineData("127.0.0.1:50123/", true)]
    [InlineData("LocalHost:50123", true)]
    [InlineData("[::1]:50123", true)]
    [InlineData("192.168.1.20:47731", false)]
    [InlineData("100.64.0.7:47731", false)]
    [InlineData("[fe80::1]:47731", false)]
    [InlineData("se1.local:47731", false)]
    [InlineData("localhost.example.org:47731", false)]
    // Where the request goes is what counts, and that is behind the @.
    [InlineData("localhost:1@example.org:47731", false)]
    [InlineData("127.0.0.1:1@example.org:47731", false)]
    public void ATokenIsSentToThisMachinesLoopbackOnly(string endpoint, bool sent)
    {
        using var client = NodeClient.Remote(endpoint, "a-token", "VM1");

        client.SendsToken.ShouldBe(sent);
        new HeldGrant("VM1", endpoint, "a-token").GoesTo(endpoint).ShouldBe(sent);
        new HeldGrant("VM1", endpoint, PairedTestMachine.PairingWithSomebody()).GoesTo(endpoint).ShouldBeTrue();
    }
}
