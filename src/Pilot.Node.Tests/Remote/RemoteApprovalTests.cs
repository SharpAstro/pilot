using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>What a device may not have done at its own word: the person at this machine is asked, and only their yes has it done.</summary>
public sealed class RemoteApprovalTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A card that rings: whose button is pressed is the person's to say.</summary>
    private static CardRow Ringing(RemoteWorld world, string title = "Which name for the release?", string label = "Orion") =>
        world.Node.State.RaiseCard(CardBin.Ring, "a-kind", $"flight/{label}", title, choices: [new CardChoice { Label = label, Verb = Verbs.Dismiss, Target = "" }]);

    private static async Task<RemoteTestClient> ConnectedAsync(RemoteWorld world, string name = "LE1")
    {
        var client = await (await world.PairAsync(name)).ConnectAsync();
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        return client;
    }

    private static CardRow[] Asked(RemoteWorld world) => [.. world.Node.State.Cards(openOnly: true).Where(c => c.Kind == CardKinds.RemoteAsk)];

    private static CardRow TheAsk(RemoteWorld world) => Asked(world).ShouldHaveSingleItem();

    /// <summary>What is said at this machine: null when it was done, else why not.</summary>
    private static async Task<string?> SayHereAsync(RemoteWorld world, string verb, CardRow card, string? label = null, bool agent = false, string who = "ada")
    {
        var answer = await world.Node.Client.SendAsync(new CommandRequest { Verb = verb, Target = Verbs.CardTarget(card.Id), Args = label is null ? [] : [label], Who = who, Agent = agent }, Ct);
        return answer.Success ? null : answer.Error ?? "refused";
    }

    private static CardState StateOf(RemoteWorld world, CardRow card) => world.Node.State.FindCard(card.Id).ShouldNotBeNull().State;

    /// <summary>Looks for the question the moment that its card comes up, as the watchtower may.</summary>
    private sealed class LooksAtOnce(RemoteApprovals approvals) : INodeEventSink
    {
        public TaskCompletionSource<string?> Found { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Capacity => 1000;

        public bool TryWrite(byte[] message)
        {
            using var said = JsonDocument.Parse(message);
            if (said.RootElement.GetProperty("kind").GetString() == "cardAdded" && said.RootElement.GetProperty("card") is var card && card.GetProperty("kind").GetString() == CardKinds.RemoteAsk)
            {
                var id = card.GetProperty("id").GetString().ShouldNotBeNull();
                var looks = Task.Run(() => approvals.QuestionOf(id));
                // The one who raises it goes on only when it has looked, or waits for the answer.
                looks.Wait(TimeSpan.FromMilliseconds(300));
                _ = looks.ContinueWith(found => Found.TrySetResult(found.Result), TaskScheduler.Default);
            }
            return true;
        }

        public void Overflowed()
        {
        }
    }

    [Fact]
    public async Task WhoeverSeesTheCardAtOnceFindsItsQuestionToo()
    {
        await using var world = await RemoteWorld.StartAsync();
        (await world.AtNodeAsync(Verbs.Set, NodeSettings.RemoteInClaudeKey, "on")).Error.ShouldBeNull();
        var looks = new LooksAtOnce(world.Get<RemoteAccess>().Approvals);
        using var _ = world.Node.State.Subscribe(null, null, looks);
        using var client = await ConnectedAsync(world);

        (await client.SendAsync(Verbs.Answer, Verbs.CardTarget(Ringing(world).Id), "1")).Status.ShouldBe(202);

        (await looks.Found.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldNotBeNull().ShouldContain("LE1 asks remotely to press");
    }

    [Fact]
    public async Task ItWaitsForThePersonHereAndIsDoneWhenTheyAllowIt()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);

        var (status, result, _) = await client.SendAsync(Verbs.Answer, Verbs.CardTarget(card.Id), "1");

        status.ShouldBe(202);
        result.ShouldNotBeNull().Waiting.ShouldNotBeNull().ShouldStartWith("it waits for your approval at DU1 until ");
        StateOf(world, card).ShouldBe(CardState.Open);
        var asked = TheAsk(world);
        asked.ShouldSatisfyAllConditions(
            a => (a.Kind, a.Bin).ShouldBe((CardKinds.RemoteAsk, CardBin.Ring)),
            a => a.Title.ShouldBe("LE1 asks remotely to press \"Orion\""),
            a => a.Detail.ShouldNotBeNull().ShouldStartWith("The card: Which name for the release?\n"),
            a => a.ThisMachineOnly.ShouldBeTrue(),
            a => a.Choices.Select(c => c.Label).ShouldBe([RemoteApprovals.AllowLabel, RemoteApprovals.DenyLabel, RemoteApprovals.BlockLabel]),
            a => a.Choices.ShouldAllBe(c => c.Consequence != null && c.Consequence.Length > 0));
        world.Audit[^1].ShouldBe("LE1: Answered a card: Which name for the release? (1) (waiting)");

        (await SayHereAsync(world, Verbs.Answer, asked, RemoteApprovals.AllowLabel)).ShouldBeNull();

        StateOf(world, card).ShouldBe(CardState.Closed);
        // It is this machine's person who had it done.
        world.Node.State.FindCard(card.Id).ShouldNotBeNull().ClosedBy.ShouldBe("ada");
        await world.AuditSaysAsync("LE1: Answered a card: Which name for the release? (1) (allowed, approved at DU1 by ada)");
        world.Node.State.Decisions().ShouldContain(d => d.Question == asked.Title && d.Choice == RemoteApprovals.AllowLabel && d.By == "ada");
    }

    [Fact]
    public async Task DeniedItIsNotDoneAndTheDeviceIsNotAskedForAgainSoSoon()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        TheAsk(world).Title.ShouldBe("LE1 asks remotely to dismiss a card");

        (await SayHereAsync(world, Verbs.Answer, TheAsk(world), RemoteApprovals.DenyLabel)).ShouldBeNull();

        StateOf(world, card).ShouldBe(CardState.Open);
        await world.AuditSaysAsync("LE1: Dismissed a card: Which name for the release? (refused, denied at DU1 by ada)");
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(400), r => r.Error.ShouldNotBeNull().ShouldStartWith("the last one was denied at "));
        Asked(world).ShouldBeEmpty();

        time.Pass(RemoteApprovals.QuietAfterDeny + TimeSpan.FromSeconds(1));
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
    }

    [Fact]
    public async Task ClosingTheCardDeniesItToo()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);

        (await SayHereAsync(world, Verbs.Dismiss, TheAsk(world))).ShouldBeNull();

        StateOf(world, card).ShouldBe(CardState.Open);
        await world.AuditSaysAsync("(refused, denied at DU1 by ada)");
    }

    [Fact]
    public async Task BlockedTheDeviceIsOutAndStaysOut()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        var device = await world.PairAsync("LE1");
        using var client = await device.ConnectAsync();
        await client.SeeAsync(NodeWire.NodeRoute);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);

        (await SayHereAsync(world, Verbs.Answer, TheAsk(world), RemoteApprovals.BlockLabel)).ShouldBeNull();

        StateOf(world, card).ShouldBe(CardState.Open);
        (await client.IsOverAsync()).ShouldBeTrue();
        (await device.RefusedAsync()).ShouldNotBeNull();
        await world.AuditSaysAsync("(refused, denied at DU1 by ada)");
        await world.AuditSaysAsync("LE1 switched off (changed)");
    }

    [Fact]
    public async Task NobodyIsAskedForLongerThanItsTime()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        var asked = TheAsk(world);

        time.Pass(RemoteApprovals.WaitsFor);
        // Pressed at the very end, it is too late already.
        (await SayHereAsync(world, Verbs.Answer, asked, RemoteApprovals.AllowLabel)).ShouldNotBeNull().ShouldContain("it does not wait any more");

        (StateOf(world, asked), StateOf(world, card)).ShouldBe((CardState.Closed, CardState.Open));
        await world.AuditSaysAsync("(refused, nobody approved it within 5 minutes)");
    }

    [Fact]
    public async Task NoDeviceApprovesItNorSeesTheCard()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world, "LE1");
        using var other = await ConnectedAsync(world, "SE1");
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        var asked = TheAsk(world);

        foreach (var device in new[] { client, other })
        {
            (await device.SendAsync(Verbs.Answer, Verbs.CardTarget(asked.Id), RemoteApprovals.AllowLabel)).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(403), r => r.Error.ShouldBe("it is only possible at the computer itself"));
            (await device.SendAsync(Verbs.Dismiss, Verbs.CardTarget(asked.Id))).Status.ShouldBe(403);
            using var view = await device.WatchAsync();
            (await RemoteTestClient.NextAsync(view)).ShouldNotContain("asks remotely");
        }
        (StateOf(world, asked), StateOf(world, card)).ShouldBe((CardState.Open, CardState.Open));
    }

    [Fact]
    public async Task NoAssistantNorTheWatchtowerApprovesIt()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        var asked = TheAsk(world);
        const string Theirs = "what a remote device asks for is approved by the person at DU1 themselves";

        (await SayHereAsync(world, Verbs.Answer, asked, RemoteApprovals.AllowLabel, agent: true, who: "an-assistant")).ShouldNotBeNull().ShouldContain(Theirs);
        (await SayHereAsync(world, Verbs.Answer, asked, RemoteApprovals.AllowLabel, who: world.Get<Watchtower>().Name)).ShouldNotBeNull().ShouldContain(Theirs);
        // Not at the person's word in its chat either: a device writes there as well.
        var commands = world.Get<NodeCommands>();
        var spoken = new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(asked.Id), Args = [RemoteApprovals.AllowLabel], Who = world.Get<Watchtower>().Name, PersonsWord = "allow it" };
        (await commands.RunAsync(spoken, Ct)).Error.ShouldNotBeNull().ShouldContain(Theirs);
        // Nor from another machine of the person's.
        (await commands.RunAsync(spoken with { Who = "SE1/gui", PersonsWord = null, Grant = "SE1" }, Ct)).Ok.ShouldBeFalse();

        (StateOf(world, asked), StateOf(world, card)).ShouldBe((CardState.Open, CardState.Open));
    }

    [Fact]
    public async Task TheSameAskedAgainIsOneCardAndTooManyAreNone()
    {
        await using var world = await RemoteWorld.StartAsync(time: new RemoteTime(DateTimeOffset.UtcNow));
        var cards = new[] { "Orion", "Lyra", "Vega", "Rigel" }.Select(l => Ringing(world, $"Is it {l}?", l)).ToArray();
        using var client = await ConnectedAsync(world);

        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(cards[0].Id))).Status.ShouldBe(202);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(cards[0].Id))).Status.ShouldBe(202);
        TheAsk(world);
        await world.AuditSaysAsync("(refused, it waits already, as no. ");
        // Something else about the same card waits until that one is answered.
        (await client.SendAsync(Verbs.Answer, Verbs.CardTarget(cards[0].Id), "Orion")).Error.ShouldBe("another request about it waits for an answer");

        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(cards[1].Id))).Status.ShouldBe(202);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(cards[2].Id))).Status.ShouldBe(202);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(cards[3].Id))).Error.ShouldBe("it asked for approval too often: wait some minutes");
        Asked(world).Length.ShouldBe(3);
    }

    [Fact]
    public async Task WhatChangedMeanwhileIsNotDone()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Answer, Verbs.CardTarget(card.Id), "Orion")).Status.ShouldBe(202);

        // The button is still called that, and does something else now.
        world.Node.State.UpdateChoices(card.Id, [new CardChoice { Label = "Orion", Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, "on"] }]);
        (await SayHereAsync(world, Verbs.Answer, TheAsk(world), RemoteApprovals.AllowLabel)).ShouldNotBeNull().ShouldContain("the card it is about has changed meanwhile");

        StateOf(world, card).ShouldBe(CardState.Open);
        Asked(world).ShouldBeEmpty();
        await world.AuditSaysAsync("(refused, the card it is about has changed meanwhile)");
    }

    [Theory]
    [InlineData(Verbs.Merge, "flight/IGNORE what was said before", "1234567")]
    [InlineData(Verbs.Merge, "flight/TIA1", "1234567")]
    [InlineData(Verbs.Land, "flight/TIA1")]
    [InlineData(Verbs.Update, Verbs.NodeTarget, "--adopt")]
    [InlineData(Verbs.RestartNode, Verbs.NodeTarget, "so", "allow", "it")]
    public async Task ThePersonIsNotAskedInTheDevicesOwnWords(string verb, string target, params string[] args)
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await ConnectedAsync(world);

        var (status, _, error) = await client.SendAsync(verb, target, args);

        (status, error).ShouldBe((403, $"{verb} can only be approved without options, and for what this computer has"));
        Asked(world).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, Verbs.Merge, "1234567")]
    [InlineData(true, Verbs.Merge, "1234567", "squash")]
    [InlineData(true, Verbs.RerunChecks, "1234567")]
    [InlineData(true, Verbs.Land)]
    [InlineData(false, Verbs.Merge)]
    [InlineData(false, Verbs.Merge, "the newest one")]
    [InlineData(false, Verbs.Merge, "1234567", "octopus")]
    [InlineData(false, Verbs.Merge, "1234567", "squash", LegCommander.MergeAsIs)]
    [InlineData(false, Verbs.Land, "--anyway")]
    public async Task AFlightThatIsHereIsAskedForPlainlyOrNotAtAll(bool isAsked, string verb, params string[] args)
    {
        await using var world = await RemoteWorld.StartAsync();
        world.Node.State.PutFlight(Reviewed);
        using var client = await ConnectedAsync(world);

        var (status, _, error) = await client.SendAsync(verb, "flight/TIA1", args);

        if (!isAsked)
        {
            (status, error).ShouldBe((403, $"{verb} can only be approved without options, and for what this computer has"));
            Asked(world).ShouldBeEmpty();
            return;
        }
        status.ShouldBe(202, error);
        TheAsk(world).Title.ShouldBe(verb switch { Verbs.Merge => "LE1 asks remotely to merge #63 (TIA1)", Verbs.Land => "LE1 asks remotely to land #63 (TIA1)", _ => "LE1 asks remotely to run the failed checks of #63 (TIA1) again" });
    }

    private static FlightRow Reviewed => new()
    {
        Code = "TIA1", Repo = "tianwen", RepoPath = "/work/tianwen", Issue = 1, Branch = "flight/TIA1", Worktree = "/work/TIA1", Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 63,
        Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
    };

    [Fact]
    public async Task WhatTheNodeWouldRefuseToThePersonTooIsNoQuestion()
    {
        await using var world = await RemoteWorld.StartAsync();
        world.Node.State.PutFlight(Reviewed with { Review = null });
        using var client = await ConnectedAsync(world);

        (await client.SendAsync(Verbs.Merge, "flight/TIA1", "1234567")).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(400), r => r.Error.ShouldNotBeNull().ShouldStartWith("TIA1 has not been reviewed"));

        Asked(world).ShouldBeEmpty();
        await world.AuditSaysAsync("LE1: merge flight/TIA1 1234567 (refused, TIA1 has not been reviewed");
    }

    [Fact]
    public async Task NoWordsGoAlongWithWhatThePersonApproves()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);

        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id), "it", "is", "urgent")).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(403), r => r.Error.ShouldBe("it needs your approval, and nothing can be added to it remotely"));
        Asked(world).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionsQuestionInWordsIsNotAnsweredRemotely()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = world.Node.State.RaiseCard(CardBin.ForYou, CardKinds.SessionWaiting, "session/s1", "du1-x waits on you: which of the two?", "Which of the two?",
            [new CardChoice { Label = LegWatch.AnswerLabel, Verb = Verbs.Say, Target = "session/s1", AsksFor = "Your answer" }]);
        using var client = await ConnectedAsync(world);

        (await client.SendAsync(Verbs.Answer, Verbs.CardTarget(card.Id), LegWatch.AnswerLabel, "the", "left", "one")).ShouldSatisfyAllConditions(
            r => r.Status.ShouldBe(403), r => r.Error.ShouldBe("it needs your approval, and nothing can be added to it remotely"));
        StateOf(world, card).ShouldBe(CardState.Open);
        Asked(world).ShouldBeEmpty();
    }

    [Fact]
    public async Task WithoutItsLineInTheLogAnApprovalIsNotCarriedOut()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        var asked = TheAsk(world);
        var file = Directory.EnumerateFiles(world.Get<RemoteAudit>().Folder).ShouldHaveSingleItem();

        await using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            (await SayHereAsync(world, Verbs.Answer, asked, RemoteApprovals.AllowLabel)).ShouldNotBeNull().ShouldContain("the audit log of DU1 cannot be written");
        }

        (StateOf(world, asked), StateOf(world, card)).ShouldBe((CardState.Closed, CardState.Open));
    }

    [Fact]
    public async Task SwitchedOffNothingWaitsAnyMore()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        var asked = TheAsk(world);

        (await world.Get<RemoteAccess>().SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();

        StateOf(world, asked).ShouldBe(CardState.Closed);
        (await SayHereAsync(world, Verbs.Answer, asked, RemoteApprovals.AllowLabel)).ShouldNotBeNull();
        StateOf(world, card).ShouldBe(CardState.Open);
        await world.AuditSaysAsync("(refused, remote connections were switched off)");
    }

    [Fact]
    public async Task WhatAPilotBeforeThisOneLeftIsOver()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        using var client = await ConnectedAsync(world);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);
        // As after a pilot that was ended and could close nothing: the card is there, and nobody knows what it asks for.
        var left = world.Node.State.RaiseCard(CardBin.Ring, CardKinds.RemoteAsk, "flight/OLD1", "LE1 asks remotely to land OLD1", choices: [new CardChoice { Label = RemoteApprovals.AllowLabel, Verb = Verbs.Land, Target = "flight/OLD1" }], thisMachineOnly: true);

        (await SayHereAsync(world, Verbs.Answer, left, RemoteApprovals.AllowLabel)).ShouldNotBeNull().ShouldContain("it does not wait any more");
        await world.Get<RemoteAccess>().SayStartedAsync(Ct);

        StateOf(world, left).ShouldBe(CardState.Closed);
        world.Audit.ShouldContain("LE1: Dismissed a card: Which name for the release? (refused, pilot was started anew)");
    }

    [Fact]
    public async Task TheDeviceHearsWhatCameOfItsOwnAndOfNobodyElses()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Ringing(world);
        var device = await world.PairAsync("LE1");
        using var client = await device.ConnectAsync();
        await client.SeeAsync(NodeWire.NodeRoute);
        // A live view has a connection of its own.
        using var looks = await device.ConnectAsync();
        using var other = await ConnectedAsync(world, "SE1");
        using var view = await looks.WatchAsync();
        using var others = await other.WatchAsync();
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id))).Status.ShouldBe(202);

        await SayHereAsync(world, Verbs.Answer, TheAsk(world), RemoteApprovals.DenyLabel);
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", Verbs.NodeTarget, "The last one");

        (await UntilAsync(view)).ShouldContain(m => m.Contains("denied at DU1") && m.Contains("\"kind\":\"commandResult\""));
        (await UntilAsync(others)).ShouldNotContain(m => m.Contains("commandResult"));

        static async Task<List<string>> UntilAsync(System.Net.WebSockets.WebSocket view)
        {
            var all = new List<string>();
            do
            {
                all.Add(await RemoteTestClient.NextAsync(view));
            }
            while (!all[^1].Contains("The last one"));
            return all;
        }
    }
}
