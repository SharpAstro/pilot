using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// What is taken from another machine of the fleet. Its person answers this node's cards from a window there; an assistant there is refused what one here is refused, in the same words; and neither gets by a
/// card's button what the command behind it is refused by hand.
/// </summary>
public sealed class FromAnotherMachineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<NodeClient> PairedAsync(NodeHarness node, PairedTestMachine machine) =>
        NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", await machine.PairWithAsync(node, "me@de1"), "SE1", machine.Keys);

    private static CommandRequest Command(string verb, string target, string who, bool agent, params string[] args) => new() { Verb = verb, Target = target, Args = args, Who = who, Agent = agent };

    /// <summary>Why the node refused it, or null when it did it.</summary>
    private static async Task<string?> RefusalAsync(NodeClient client, CommandRequest command) => (await client.SendAsync(command, Ct)).Error is { Length: > 0 } error ? error : null;

    private static CommandRequest Answer(CardRow card, string choice, string who, bool agent) => Command(Verbs.Answer, Verbs.CardTarget(card.Id), who, agent, choice);

    /// <summary>What an assistant asks its person for: Allow runs it as whoever presses it, which here writes a note.</summary>
    private static CardRow Ask(NodeHarness node) => node.State.RaiseCard(CardBin.ForYou, CardKinds.AssistantAsk, Verbs.NodeTarget, "se1-helper asks to merge #7", null,
        [new CardChoice { Label = "Allow it", Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["allowed"] }, new CardChoice { Label = "Deny it", Verb = Verbs.Dismiss, Target = "" }], askedBy: "se1-helper");

    [Fact]
    public async Task AnAssistantThereIsRefusedWhatOneHereIsInTheSameWords()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var there = await PairedAsync(node, de1);
        var ask = Ask(node);
        var refusedRun = node.State.RaiseCard(CardBin.ForYou, Watchtower.RefusedKind, Verbs.WatchtowerTarget, "Claude Code refused the watchtower a merge", null,
            [new CardChoice { Label = $"{Watchtower.RunLabelPrefix}flight merge", Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["ran"] }]);
        var question = node.State.RaiseCard(CardBin.ForYou, CardKinds.WatchtowerAsk, "watchtower/ask/p1", "The watchtower asks you: which one?", null,
            [new CardChoice { Label = "Allow", Verb = Verbs.AnswerAsk, Target = Verbs.WatchtowerTarget, Args = ["p1", "allow"] }]);

        foreach (var command in new[]
        {
            Answer(ask, "Allow it", "helper", agent: true),
            Answer(ask, "Deny it", "helper", agent: true),
            Command(Verbs.Dismiss, Verbs.CardTarget(ask.Id), "helper", agent: true),
            Answer(refusedRun, refusedRun.Choices[0].Label, "helper", agent: true),
            Answer(question, "Allow", "helper", agent: true),
            Command(Verbs.AnswerAsk, Verbs.WatchtowerTarget, "helper", agent: true, "p1", "allow"),
            Command(Verbs.RevokeAllow, Verbs.WatchtowerTarget, "helper", agent: true, "r1"),
        })
        {
            var here = (await RefusalAsync(node.Client, command)).ShouldNotBeNull($"{command.Verb} {command.Target} is the person's");
            (await RefusalAsync(there, command)).ShouldBe(here);
        }

        node.State.Snapshot().Notes.ShouldBeEmpty();
        node.State.Cards(openOnly: true).Select(c => c.Id).ShouldBe([ask.Id, refusedRun.Id, question.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task ThePersonThereAnswersThisNodesCardsFromTheirWindow()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var there = await PairedAsync(node, de1);
        var ask = Ask(node);

        (await RefusalAsync(there, Answer(ask, "Allow it", "gui", agent: false))).ShouldBeNull();

        node.State.Snapshot().Notes.ShouldHaveSingleItem().Text.ShouldBe("allowed");
        var closed = node.State.FindCard(ask.Id).ShouldNotBeNull();
        (closed.State, closed.ClosedBy).ShouldBe((CardState.Closed, "me@de1/gui"));
    }

    /// <summary>What an assistant may do of the person's is done at once and said on a Handled line, for one there as for one here.</summary>
    [Fact]
    public async Task WhatAnAssistantThereDoesOfThePersonsIsSaidAsWhatOneHereDoes()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var there = await PairedAsync(node, de1);
        CardRow Ring() => node.State.RaiseCard(CardBin.Ring, "test", Verbs.NodeTarget, "Something rings");
        var (first, second) = (Ring(), node.State.RaiseCard(CardBin.Ring, "test", "flight/TIA1", "Something else rings"));

        (await RefusalAsync(there, Command(Verbs.Dismiss, Verbs.CardTarget(first.Id), "helper", agent: true))).ShouldBeNull();
        (await RefusalAsync(there, Command(Verbs.Dismiss, Verbs.CardTarget(second.Id), "gui", agent: false))).ShouldBeNull();

        node.State.Cards().Where(c => c.Kind == CardKinds.NodeRan).ShouldHaveSingleItem().Title.ShouldBe($"The node did for me@de1/helper: dismissed card/{first.Id}");
    }

    [Fact]
    public async Task ACardsButtonGivesNoMoreThanTheCommandBehindIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var there = await PairedAsync(node, de1);
        var grant = (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem();
        CardRow Card(string verb, string target, string[] args) =>
            node.State.RaiseCard(CardBin.ForYou, $"test-{verb}", Verbs.NodeTarget, $"Shall it {verb}?", null, [new CardChoice { Label = "Do it", Verb = verb, Target = target, Args = args }]);

        foreach (var (verb, target, args) in new (string, string, string[])[]
        {
            (Verbs.Set, Verbs.NodeTarget, [NodeSettings.MaxJobsKey, "3"]),
            (Verbs.Setup, Verbs.NodeTarget, ["trust", node.Folder]),
            (Verbs.SetupRepo, Verbs.RepoTarget("tianwen"), []),
            (Verbs.AnswerGrant, Verbs.NodeTarget, ["x", "allow"]),
            (Verbs.GrantPaired, Verbs.NodeTarget, [grant.Key.ShouldNotBeNull(), "me@de2"]),
            (Verbs.RevokeGrant, Verbs.NodeTarget, [grant.Id]),
        })
        {
            var card = Card(verb, target, args);

            var pressed = (await RefusalAsync(there, Answer(card, "Do it", "gui", agent: false))).ShouldNotBeNull($"the button of a card ran {verb}");

            var byHand = (await RefusalAsync(there, Command(verb, target, "gui", agent: false, args))).ShouldNotBeNull();
            pressed.ShouldBe($"Do it was refused: {byHand}");
            byHand.ShouldBe($"{verb} is for the person at SE1: press it there, in pilot's window, or type it in a terminal there");
            node.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open, "the person there finds the card as it was");
        }
        NodeSettings.Read(node.Options.SettingsFile).Get(NodeSettings.MaxJobsKey).ShouldBeNull();
        (await node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(grant);

        // Maintenance is the one setting another machine may change, by a button as by hand; and here every button does what it says.
        var rest = node.State.RaiseCard(CardBin.ForYou, "test-rest", Verbs.NodeTarget, "Take no new flights?", null,
            [new CardChoice { Label = "Take none", Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, "on"] }]);
        (await RefusalAsync(there, Answer(rest, "Take none", "gui", agent: false))).ShouldBeNull();
        (await node.Client.GetNodeAsync(Ct)).Maintenance.ShouldBeTrue();
        var jobs = node.State.Cards(openOnly: true).Single(c => c.Kind == $"test-{Verbs.Set}");
        (await RefusalAsync(node.Client, Answer(jobs, "Do it", "gui", agent: false))).ShouldBeNull();
        NodeSettings.Read(node.Options.SettingsFile).Get(NodeSettings.MaxJobsKey).ShouldBe(["3"]);
    }
}
