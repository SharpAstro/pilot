using System.Net.Http.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>What a device may have done over a remote connection: a short list, once each and in time, with its outcome in the audit log.</summary>
public sealed class RemoteCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CardRow Question(RemoteWorld world, string verb = Verbs.Dismiss, string? target = null, params string[] args) =>
        world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", "flight/TIA1", "Which name for the release?", choices:
        [
            new CardChoice { Label = "Orion", Verb = verb, Target = target ?? "card/none", Args = args },
        ]);

    /// <summary>A client with a ticket, as one has it after its first look.</summary>
    private static async Task<RemoteTestClient> ConnectedAsync(RemoteWorld world, string name = "LE1")
    {
        var client = await (await world.PairAsync(name)).ConnectAsync();
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);
        client.Ticket.ShouldNotBeNull();
        return client;
    }

    [Fact]
    public async Task ACardIsAnsweredFromAnotherNetworkAndSaysThatItWas()
    {
        await using var world = await RemoteWorld.StartAsync();
        var note = Verbs.CardTarget(world.Node.State.RaiseCard(CardBin.ForYou, "another", "flight/TIA2", "Something else").Id);
        var card = Question(world, verb: Verbs.Dismiss, target: note, args: "answered");
        using var client = await ConnectedAsync(world);

        var (status, result, error) = await client.SendAsync(Verbs.Answer, Verbs.CardTarget(card.Id), "Orion");

        status.ShouldBe(200, error);
        result.ShouldNotBeNull().Ok.ShouldBeTrue();
        world.Node.State.FindCard(card.Id).ShouldNotBeNull().ShouldSatisfyAllConditions(c => c.State.ShouldBe(CardState.Closed), c => c.ClosedBy.ShouldBe("LE1/gui (remote)"));
        RemoteWho.TryRead(world.Node.State.FindCard(card.Id)?.ClosedBy, out var device).ShouldBeTrue();
        device.ShouldBe("LE1");
        world.Node.State.Decisions().ShouldContain(d => d.Question == "Which name for the release?" && d.Choice == "Orion" && d.By == "LE1/gui (remote)");
        await world.AuditSaysAsync("LE1: Answered a card: Which name for the release? (Orion) (allowed)");
    }

    [Fact]
    public async Task ACardIsDismissedAndRead()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Question(world);
        using var client = await ConnectedAsync(world);

        (await client.SendAsync(Verbs.CardShow, Verbs.CardTarget(card.Id))).Status.ShouldBe(200);
        (await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id), "not now")).Status.ShouldBe(200);

        world.Node.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Closed);
        world.Audit.ShouldContain("LE1: Read a card: Which name for the release? (allowed)");
        world.Audit.ShouldContain("LE1: Dismissed a card: Which name for the release? (allowed)");
    }

    public static TheoryData<string, string, string[], string> NotRemotely => new()
    {
        { Verbs.Bench, Verbs.NodeTarget, ["widget", "--ref", "main", "--", "dotnet run"], "bench is not possible remotely" },
        { Verbs.CancelJob, "job/j1", [], "cancel-job is not possible remotely" },
        { Verbs.Set, Verbs.NodeTarget, [NodeSettings.RemoteConnectionsKey, "on"], "it is only possible at the computer itself" },
        { Verbs.Set, Verbs.NodeTarget, [NodeSettings.MaintenanceKey, "on"], "it is only possible at the computer itself" },
        { Verbs.Setup, Verbs.NodeTarget, [RemoteKeys.Allow, "LE1"], "it is only possible at the computer itself" },
        { Verbs.AnswerGrant, Verbs.NodeTarget, ["a1", "allow"], "it is only possible at the computer itself" },
        { Verbs.RevokeGrant, Verbs.NodeTarget, ["a1"], "it is only possible at the computer itself" },
        { Verbs.Say, "session/s1", ["hello"], "say is not possible remotely" },
        { Verbs.CreateFlight, "repo", ["12"], "create-flight is not possible remotely" },
        { Verbs.Stop, "session/s1", [], "stop is not possible remotely" },
        { Verbs.AnswerAsk, Verbs.WatchtowerTarget, ["p1", "allow"], "answer-ask is not possible remotely" },
        { "no-such-verb", Verbs.NodeTarget, [], "no-such-verb is not possible remotely" },
    };

    [Theory]
    [MemberData(nameof(NotRemotely))]
    public async Task WhatIsNotOnTheListIsRefusedAndNoted(string verb, string target, string[] args, string why)
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await ConnectedAsync(world);

        var (status, _, error) = await client.SendAsync(verb, target, args);

        (status, error).ShouldBe((403, why));
        world.Audit[^1].ShouldEndWith($"(refused, {why})");
        world.Audit[^1].ShouldStartWith($"LE1: {verb} ");
    }

    [Theory]
    [InlineData(Verbs.Set, Verbs.NodeTarget, "it is only possible at the computer itself")]
    [InlineData(Verbs.Run, "repo", "run is not possible remotely")]
    public async Task AButtonDoesNoMoreThanItsCommandMay(string verb, string target, string why)
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Question(world, verb: verb, target: target);
        using var client = await ConnectedAsync(world);

        var (status, _, error) = await client.SendAsync(Verbs.Answer, Verbs.CardTarget(card.Id), "Orion");

        (status, error).ShouldBe((403, why));
        world.Node.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);
        world.Audit[^1].ShouldBe($"LE1: Answered a card: Which name for the release? (Orion) (refused, {why})");
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void EveryCommandThatACardOffersIsSortedForRemoteUse()
    {
        // At the computer only: what runs or stops something there, spends, or changes who may do what.
        string[] onlyHere =
        [
            Verbs.AdmissionClaim, Verbs.AdmissionSetting, Verbs.AdmissionSync, Verbs.AllowInvestigations, Verbs.AllowRound, Verbs.Answer, Verbs.AnswerAsk, Verbs.AnswerGrant,
            Verbs.ArchivedFlight, Verbs.BranchRetry, Verbs.CancelJob, Verbs.CiBudget, Verbs.CiReserve, Verbs.Clear, Verbs.ClosePr, Verbs.Compact, Verbs.OverlapPickConnect,
            Verbs.CreateFlight, Verbs.DesignSay, Verbs.Disconnect, Verbs.DoneChecked, Verbs.EditIdea, Verbs.EndPoller, Verbs.EndSession, Verbs.EndStray, Verbs.EnsureFollowUps,
            Verbs.ExtendBudget, Verbs.FinishLeg, Verbs.FlightChanges, Verbs.FlightOrder, Verbs.FlightPriority, Verbs.FlyAnyway, Verbs.Ground, Verbs.LiftLimit, Verbs.MoveFlight,
            Verbs.NoteEnd, Verbs.PlanIdea, Verbs.PlanLeg, Verbs.PostReview, Verbs.PushFix, Verbs.Reboot, Verbs.Records, Verbs.RemoveLeg, Verbs.RestartWatchtower, Verbs.StartWatchtower, Verbs.ResumeJob,
            Verbs.Review, Verbs.RevokeGrant, Verbs.Run, Verbs.RunAnyway, Verbs.Set, Verbs.Setup, Verbs.Stop, Verbs.SyncRepos, Verbs.Tell, Verbs.Unground, Verbs.WithdrawFlight,
        ];

        string[] sorted = [.. RemoteRules.Buttons, .. RemoteRules.Approvable, .. onlyHere];

        sorted.ShouldBeUnique();
        // A new one is refused remotely until somebody decides, here, where it belongs.
        ChoiceConsequences.LineVerbs().Where(verb => !sorted.Contains(verb)).Order(StringComparer.Ordinal).ShouldBeEmpty();
        onlyHere.Where(verb => !ChoiceConsequences.LineVerbs().Contains(verb)).ShouldBeEmpty("no card offers it any more");
    }

    [Fact]
    public async Task ACommandNeedsAFreshTicketAndRunsOnce()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        var card = Question(world);
        using var client = await ConnectedAsync(world);
        var look = new CommandRequest { Verb = Verbs.CardShow, Target = Verbs.CardTarget(card.Id), Who = "gui" };
        var used = client.Ticket.ShouldNotBeNull();

        (await client.SendAsync(look, used)).Status.ShouldBe(200);
        // The same words, sent again by whoever kept them.
        (await client.SendAsync(look, used)).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(409), r => r.Error.ShouldBe(RemoteTickets.TooLate));
        // The refusal brings the next one.
        (await client.SendAsync(look)).Status.ShouldBe(200);

        time.Pass(TimeSpan.FromMinutes(3));
        (await client.SendAsync(look)).Status.ShouldBe(409);
        (await client.SendAsync(look)).Status.ShouldBe(200);

        (await client.SendAsync(look, "made up")).Status.ShouldBe(409);
        world.Audit.Count(e => e.EndsWith($"(refused, {RemoteTickets.TooLate})", StringComparison.Ordinal)).ShouldBe(3);
    }

    [Fact]
    public async Task OneDevicesTicketIsNoGoodForAnother()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Question(world);
        using var first = await ConnectedAsync(world, "LE1");
        using var second = await ConnectedAsync(world, "SE1");

        (await second.SendAsync(new CommandRequest { Verb = Verbs.CardShow, Target = Verbs.CardTarget(card.Id), Who = "gui" }, first.Ticket)).Status.ShouldBe(409);
    }

    [Fact]
    public async Task NoAssistantAndNoFileComesThisWay()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Question(world);
        using var client = await ConnectedAsync(world);
        var look = new CommandRequest { Verb = Verbs.CardShow, Target = Verbs.CardTarget(card.Id), Who = "gui" };

        (await client.SendAsync(look with { Agent = true })).Error.ShouldBe("only a person may use a remote connection, and an assistant sent this");
        (await client.SendAsync(look with { Attachment = "a.png" })).Error.ShouldBe("no files are taken remotely");
    }

    [Fact]
    public async Task WhatCannotBeReadAsACommandHasItsLineToo()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await ConnectedAsync(world);

        (await client.PostAsync("{ no command")).ShouldBe(400);
        (await client.PostAsync("""{"verb":"","target":"node","who":"gui"}""")).ShouldBe(400);
        (await client.PostAsync(new string(' ', 100_000))).ShouldBe(413, client.LastBody);

        world.Audit.Where(e => e.Contains(": Sent ", StringComparison.Ordinal)).ShouldBe(
        [
            "LE1: Sent a command that cannot be read (refused, answered with 400)",
            "LE1: Sent a command that cannot be read (refused, answered with 400)",
            "LE1: Sent a command that cannot be read (refused, answered with 413)",
        ]);
    }

    [Fact]
    public async Task ADeviceSendsOnlySoManyCommandsAtOnce()
    {
        await using var world = await RemoteWorld.StartAsync(time: new RemoteTime(DateTimeOffset.UtcNow));
        var card = Question(world);
        using var client = await ConnectedAsync(world);
        for (var i = 0; i < 10; i++)
        {
            (await client.SendAsync(Verbs.CardShow, Verbs.CardTarget(card.Id))).Status.ShouldBe(200);
        }

        (await client.SendAsync(Verbs.CardShow, Verbs.CardTarget(card.Id))).ShouldSatisfyAllConditions(r => r.Status.ShouldBe(429), r => r.Error.ShouldBe("too many commands: wait a minute"));
        // It may look on.
        (await client.SeeAsync(NodeWire.SessionsRoute)).Status.ShouldBe(200);
    }

    [Fact]
    public async Task WithoutItsLineInTheLogACommandIsNotCarriedOut()
    {
        await using var world = await RemoteWorld.StartAsync();
        var card = Question(world);
        using var client = await ConnectedAsync(world);
        var file = Directory.EnumerateFiles(world.Get<RemoteAudit>().Folder).ShouldHaveSingleItem();

        await using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var (status, _, error) = await client.SendAsync(Verbs.Dismiss, Verbs.CardTarget(card.Id));
            (status, error).ShouldBe((503, "the audit log of DU1 cannot be written, so there are no remote connections"));
        }

        world.Node.State.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);
        (await client.IsOverAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task TheWatchtowerIsToldWhereAMessageCameFrom()
    {
        await using var world = await RemoteWorld.StartAsync();
        using var client = await ConnectedAsync(world);

        // No watchtower runs here: how its message is marked is SessionVoice's, and that it is not taken for the person's word is Standing's.
        var (status, _, error) = await client.SendAsync(Verbs.Tell, Verbs.WatchtowerTarget, "how", "is", "the", "release", "going?");
        status.ShouldBe(400);
        error.ShouldNotBeNullOrEmpty();
        await world.AuditSaysAsync("LE1: Message to the watchtower: how is the release going? (refused, ");

        var sent = new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = ["merge it"], Who = "LE1/gui (remote)", Grant = "LE1", Remote = "LE1" };
        Standing.IsThePersons(sent).ShouldBeFalse();
        Standing.IsThePersons(sent with { Remote = null }).ShouldBeTrue();
        SessionVoice.MarkRemote("LE1").ShouldBe("[remotely from LE1] ");
        SessionVoice.Is("[remotely from LE1] merge it").ShouldBeTrue();
        SessionVoice.TryRead("[remotely from LE1] merge it", out var from, out var words).ShouldBeTrue();
        (from, words).ShouldBe(("remotely from LE1", "merge it"));
    }
}
