using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The Trust choice pressed on a card (PIL191), through <see cref="NodeCommands"/> as an answer takes it, on the in-memory node: the setup answer,
/// the follow-up that starts what the card lists, the card's Answering mark, and a refusal that leaves the card open. The node's profile is a temp
/// folder, so the trust record written is that folder's, never the real ~/.claude.json.
/// </summary>
// Slow: the node answers a setup command with its real checklist, which runs netsh (read only); the process guard allows that only here.
[Trait("Category", "Slow")]
public sealed class TrustPressTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2k-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly SeededRepos _repos;

    public TrustPressTests() => _repos = new SeededRepos(_root);

    public void Dispose() => _repos.Dispose();

    private static Task<CommandResult> Press(NodeHarness node, CardRow card, string choice) =>
        node.App.Services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [choice], Who = "cli" }, Ct);

    // The node's trust record lives in its own profile: an empty record the press can write.
    private static void EmptyRecord(NodeHarness node)
    {
        var file = ClaudeAccount.FileFor(Path.Combine(node.Folder, "claude"));
        Directory.CreateDirectory(Path.GetDirectoryName(file).ShouldNotBeNull());
        File.WriteAllText(file, """{ "projects": { } }""");
    }

    [Fact]
    public async Task PressingTrustOnTheCauseCardTrustsTheFolderAndLeavesNoMarkOnTheCard()
    {
        await using var node = await NodeHarness.StartOnModelAsync(Ct);
        EmptyRecord(node);
        // The press, through NodeCommands, of a card raised as the node raises it (a plan needs a real plane checkout, and the starts a card lists
        // are covered in TrustFixTests). The folder is a tracked repo's checkout, seeded on the model under the node's folder.
        var repo = node.Repos.ShouldNotBeNull().Seed("tianwen");
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = repo, Issue = 1, Branch = "flight/tia1", Worktree = Path.Combine(node.Folder, "plane-TIA1"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
        });
        var card = node.State.RaiseCard(CardBin.Ring, CardKinds.StartCause, Verbs.RepoTarget(repo), "Workspace not trusted", "x",
            [new CardChoice { Label = "Trust tianwen folder", Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["trust", repo] }]);
        node.App.Services.GetRequiredService<NodeSetup>().Trusted(repo).ShouldBeNull();

        var answered = await Press(node, card, card.Choices[0].Label);

        answered.Ok.ShouldBeTrue(answered.Error);
        node.App.Services.GetRequiredService<NodeSetup>().Trusted(repo).ShouldNotBeNull();
        var closed = node.State.Cards().Single(c => c.Id == card.Id);
        // The card closes when a start it lists comes up (TrustFixTests); with none listed it stays, and carries no Answering mark.
        closed.Answering.ShouldBeNull();
    }

    [Fact]
    public async Task ATrustForAFolderTheNodeStartsNoSessionInIsRefusedAndTheCardStaysOpenUnmarked()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        EmptyRecord(node);
        var stranger = Path.Combine(_root, "elsewhere");
        var card = node.State.RaiseCard(CardBin.Ring, CardKinds.StartCause, Verbs.RepoTarget(stranger), "Workspace not trusted", "x",
            [new CardChoice { Label = "Trust elsewhere", Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["trust", stranger] }]);

        var answered = await Press(node, card, "Trust elsewhere");

        answered.Ok.ShouldBeFalse();
        answered.Error.ShouldNotBeNull().ShouldContain("not a folder the node starts a session in");
        node.App.Services.GetRequiredService<NodeSetup>().Trusted(stranger).ShouldBeNull();
        var open = node.State.Cards(openOnly: true).Single(c => c.Id == card.Id);
        open.Answering.ShouldBeNull();
    }

    [Fact]
    public async Task PressingTrustOnTheWatchtowersDownCardTrustsItsFolderAndLeavesNoMarkOnTheCard()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        EmptyRecord(node);
        var folder = node.Options.WatchtowerFolder;
        var card = node.State.RaiseCard(CardBin.Ring, Watchtower.Down, Verbs.WatchtowerTarget, "The watchtower is not trusted", "x",
            [new CardChoice { Label = "Trust the watchtower folder", Verb = Verbs.Setup, Target = Verbs.NodeTarget, Args = ["trust", folder] }]);

        var answered = await Press(node, card, "Trust the watchtower folder");

        answered.Ok.ShouldBeTrue(answered.Error);
        node.App.Services.GetRequiredService<NodeSetup>().Trusted(folder).ShouldNotBeNull();
        node.State.Cards().Single(c => c.Id == card.Id).Answering.ShouldBeNull();
    }
}
