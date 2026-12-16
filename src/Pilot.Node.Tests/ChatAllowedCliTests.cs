using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary><c>pilot chat allowed</c> and <c>pilot chat revoke</c> (PIL1857) through the CLI against the in-memory node, whose rules file is written first: no process starts.</summary>
public sealed class ChatAllowedCliTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Rules = """
        {"rules":[
          {"id":"r1","tool":"Bash","match":"prefix","value":"git push","words":"run commands starting git push (Bash)","addedAt":"2026-12-15T09:00:00.0000000+00:00","addedBy":"person"},
          {"id":"r2","tool":"WebFetch","match":"host","value":"example.com","words":"fetch anything on example.com (WebFetch)","addedAt":"2026-12-15T10:30:00.0000000+00:00","addedBy":"person"}]}
        """;

    private NodeHarness? _nodeOrNull;
    private NodeHarness _node { get => _nodeOrNull ?? throw new InvalidOperationException("_node is not set: InitializeAsync has not run"); set => _nodeOrNull = value; }

    public async ValueTask InitializeAsync() => _node = await StartWithAsync(Rules);

    public async ValueTask DisposeAsync() => await _node.DisposeAsync();

    // The rules file sits in the node's data folder and is read when the watchtower is built, so it is written before the node starts.
    private static async Task<NodeHarness> StartWithAsync(string? rules)
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        if (rules is not null)
        {
            Directory.CreateDirectory(Path.Combine(folder, "data"));
            await File.WriteAllTextAsync(Path.Combine(folder, "data", "watchtower-allowed.json"), rules, Ct);
        }
        return await NodeHarness.StartAsync(Ct, folder: folder);
    }

    private async Task<(int Exit, string Said)> Pilot(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", _node.SocketPath, .. args], _node.Folder, output, error, Ct);
        return (exit, output.ToString() + error);
    }

    [Fact]
    public async Task ChatAllowedListsEachRuleWithItsWordsAndWhenAddedAndSaysWhereTheyAreKept()
    {
        var (exit, said) = await Pilot("chat", "allowed");

        exit.ShouldBe(0, said);
        said.ShouldContain("r1  run commands starting git push (Bash)  added 2026-12-15 09:00Z");
        said.ShouldContain("r2  fetch anything on example.com (WebFetch)  added 2026-12-15 10:30Z");
        said.ShouldContain("watchtower-allowed.json");
        said.ShouldContain("for its watchtower only");
    }

    [Fact]
    public async Task ChatRevokeDropsTheRuleFromTheListAndTheFileAndAnUnknownIdIsRefusedNamingTheKeptOnes()
    {
        var (exit, said) = await Pilot("chat", "revoke", "r1");
        exit.ShouldBe(0, said);

        var (_, after) = await Pilot("chat", "allowed");
        after.ShouldNotContain("r1  ");
        after.ShouldContain("r2  fetch anything on example.com (WebFetch)");
        (await File.ReadAllTextAsync(Path.Combine(_node.Folder, "data", "watchtower-allowed.json"), Ct)).ShouldNotContain("git push");

        var (refusedExit, refused) = await Pilot("chat", "revoke", "nope");
        refusedExit.ShouldNotBe(0);
        refused.ShouldContain("no always-allow rule 'nope'");
        refused.ShouldContain("r2 (fetch anything on example.com (WebFetch))");
    }

    [Fact]
    public async Task ChatAllowedWithNoRulesSaysSoAndWhereTheyWouldBeKept()
    {
        await _node.DisposeAsync();
        _node = await StartWithAsync(null);

        var (exit, said) = await Pilot("chat", "allowed");

        exit.ShouldBe(0, said);
        said.ShouldContain("no always-allow rules");
        said.ShouldContain("watchtower-allowed.json");
    }

    [Fact]
    public async Task ChatAskTakesAlwaysAsItsDecision()
    {
        // The node keeps no running watchtower here, so the answer is refused for that; the decision itself was understood.
        var (exit, said) = await Pilot("chat", "ask", "p1", "always");

        exit.ShouldNotBe(0);
        said.ShouldContain("no running process");
    }
}
