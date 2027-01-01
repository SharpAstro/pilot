using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// An answer that comes after the hold ended (pilot #2243), on a node in memory with a fake <c>claude</c>: a session that went on is said
/// to, one still at a prompt nobody holds is stopped and resumed with the words, and a late Allow once lets that very call through once.
/// </summary>
public sealed class LateAnswerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Session = AgentRows.SessionB;
    private const string Name = "du1-tia1-late";

    // No process has this id, so the node's wait for the stopped one to go ends at once.
    private const int NoProcess = int.MaxValue - 7;

    private static JsonElement Hook(string tool = "Bash", string input = """{"command":"rm -rf $X"}""", string session = Session)
    {
        using var read = JsonDocument.Parse($$"""{"session_id":"{{session}}","hook_event_name":"PermissionRequest","tool_name":"{{tool}}","tool_input":{{input}}}""");
        return read.RootElement.Clone();
    }

    private static string Cwd(NodeHarness node) => node.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private static string Waiting(NodeHarness node, string status = "waiting", string session = Session) =>
        AgentRows.Background(session, Name, "working", pid: NoProcess, status: status, cwd: Cwd(node), startedAt: Recent);

    private static async Task<SessionAsks> Ready(NodeHarness node, string status = "waiting")
    {
        node.Agents.Json = AgentRows.List(Waiting(node, status));
        node.Delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(Session, Name, "done", cwd: Cwd(node), startedAt: Recent));
        node.Delivery.ListingAfterResume = AgentRows.List(Waiting(node, "busy", FakeSessionDelivery.Copy));
        await node.App.Services.GetRequiredService<SessionTracker>().PollAsync(Ct);
        return node.App.Services.GetRequiredService<SessionAsks>();
    }

    // A look past the settling time, as the tracker's next ones are.
    private static void Look(SessionAsks asks, NodeHarness node, params string[] rows) =>
        asks.Looked(DateTimeOffset.UtcNow.AddMinutes(1), ClaudeAgentsJson.Parse(AgentRows.List(rows)).ShouldNotBeNull());

    private static CardRow Card(NodeHarness node) => node.State.Cards().Where(c => c.Kind == CardKinds.SessionAsk).ShouldHaveSingleItem();

    private static async Task<CommandResult> Send(NodeHarness node, CommandRequest command) => (await node.Client.SendAsync(command, Ct)).Response.ShouldNotBeNull();

    private static Task<CommandResult> Answer(NodeHarness node, params string[] args) =>
        Send(node, new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(Card(node).Id), Args = args, Who = "gui" });

    // Held, then ended by itself: Claude Code closed its prompt and the listing no longer says waiting.
    private static async Task<SessionAsks> EndedByItself(NodeHarness node, string after = "busy", JsonElement? hook = null)
    {
        var asks = await Ready(node);
        var held = asks.HoldAsync(hook ?? Hook(), Ct);
        node.Agents.Json = AgentRows.List(Waiting(node, after));
        Look(asks, node, Waiting(node, after));
        Look(asks, node, Waiting(node, after));
        (await held).ShouldBeNull();
        await node.App.Services.GetRequiredService<SessionTracker>().PollAsync(Ct);
        return asks;
    }

    [Fact]
    public async Task AnAskThatEndedByItselfClosesItsCardAndALateAnswerReachesTheSessionAsASay()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var asks = await EndedByItself(node);
        var card = Card(node);
        card.State.ShouldBe(CardState.Closed);
        card.Outcome.ShouldNotBeNull().ShouldStartWith("ended by itself at ");
        card.Outcome.ShouldEndWith(", the session went on");

        (await Answer(node, "Allow once")).Error.ShouldBeNull();

        var said = node.Delivery.Relays.ShouldHaveSingleItem().Text;
        said.ShouldContain("comes late");
        said.ShouldContain("send exactly the same one again");
        said.ShouldNotContain("rm -rf");
        node.Delivery.Calls.ShouldBe([$"relay {Name}"]);
        Card(node).State.ShouldBe(CardState.Closed);
        Card(node).Outcome.ShouldBe("Allow once");

        asks.TakeGrant(Hook(input: """{"command":"rm -rf $Y"}""")).ShouldBeNull();
        asks.TakeGrant(Hook("Read")).ShouldBeNull();
        asks.TakeGrant(Hook(session: AgentRows.SessionC)).ShouldBeNull();
        asks.TakeGrant(Hook()).ShouldNotBeNull().ShouldContain("\"allow\"");
        asks.TakeGrant(Hook()).ShouldBeNull();
        (await Answer(node, "Deny it")).Error.ShouldNotBeNull().ShouldContain("closed already");
    }

    [Fact]
    public async Task ALateAllowFollowsTheSessionToTheIdItsResumeGaveIt()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var asks = await EndedByItself(node, after: "idle");

        (await Answer(node, "Allow once")).Error.ShouldBeNull();

        node.Delivery.Calls.ShouldBe([$"stop {Session}", $"resume {Session}"]);
        asks.TakeGrant(Hook(session: FakeSessionDelivery.Copy)).ShouldNotBeNull();
    }

    [Fact]
    public async Task ALateDenialAndALateAnswerToAQuestionAreSaidInTheirWordsWithNoAllowance()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        const string question = """{"questions":[{"question":"Which way?","header":"Way","options":[{"label":"Left"},{"label":"Right"}]}]}""";
        var asks = await EndedByItself(node, hook: Hook("AskUserQuestion", question));

        (await Answer(node, "Right")).Error.ShouldBeNull();

        node.Delivery.Relays.ShouldHaveSingleItem().Text.ShouldContain("Which way? Right");
        asks.TakeGrant(Hook("AskUserQuestion", question)).ShouldBeNull();
    }

    [Fact]
    public async Task ASayThatFailsLeavesTheCardOpenWithTheReasonAndAGrantOfNothing()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var asks = await EndedByItself(node);
        node.Delivery.RelayFailure = new SessionDeliveryException("no live process has its session record");

        (await Answer(node, "Allow once")).Error.ShouldNotBeNull().ShouldContain("no live process");

        var card = Card(node);
        card.State.ShouldBe(CardState.Open);
        card.Answering.ShouldBeNull();
        card.Detail.ShouldNotBeNull().ShouldContain("could not be delivered: no live process");
        asks.TakeGrant(Hook()).ShouldBeNull();

        node.Delivery.RelayFailure = null;
        (await Answer(node, "Allow once")).Error.ShouldBeNull();
        Card(node).State.ShouldBe(CardState.Closed);
        asks.TakeGrant(Hook()).ShouldNotBeNull();
    }

    // The node restarts while the session stands at its prompt: the second node, on the same data, knows the call.
    private static async Task<(NodeHarness Node, SessionAsks Asks)> Restarted(string status = "waiting", bool listed = true)
    {
        var first = await NodeHarness.StartAsync(Ct);
        var held = (await Ready(first)).HoldAsync(Hook(), Ct);
        var folder = first.Folder;
        await first.StopKeepingFolderAsync();
        (await held).ShouldBeNull();

        var node = await NodeHarness.StartAsync(Ct, folder: folder);
        var asks = await Ready(node, status);
        Look(asks, node, listed ? [Waiting(node, status)] : []);
        return (node, asks);
    }

    [Fact]
    public async Task AnAskCutOffByARestartKeepsItsOneCardAndItsAnswerStopsAndResumesTheSession()
    {
        var (node, asks) = await Restarted();
        await using var _ = node;
        var card = Card(node);
        card.State.ShouldBe(CardState.Open);
        // Seconds old, so it does not ring yet: SessionAskCardTests holds the patience.
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Detail.ShouldNotBeNull().ShouldContain("ended without a decision");
        card.Detail.ShouldContain("restarts its turn");
        card.Detail.ShouldContain("rm -rf $X");

        (await Answer(node, "Allow once")).Error.ShouldBeNull();

        node.Delivery.Calls.ShouldBe([$"stop {Session}", $"resume {Session}"]);
        var resume = node.Delivery.Resumes.ShouldHaveSingleItem();
        resume.Name.ShouldBe(Name);
        resume.Text.ShouldContain("restarted");
        node.App.Services.GetRequiredService<SessionLedger>().Find([Session, FakeSessionDelivery.Copy])?.EndReason.ShouldBeNull();
        Card(node).State.ShouldBe(CardState.Closed);
        asks.TakeGrant(Hook(session: FakeSessionDelivery.Copy)).ShouldNotBeNull();
    }

    [Theory]
    [InlineData("busy", true)]
    [InlineData("waiting", false)]
    public async Task AnAskCutOffWhoseSessionWentOnOrIsGoneHasItsCardClosedAtTheFirstLook(string status, bool listed)
    {
        var (node, _) = await Restarted(status, listed);
        await using var disposed = node;

        var card = Card(node);

        card.State.ShouldBe(CardState.Closed);
        card.Outcome.ShouldNotBeNull().ShouldStartWith("ended by itself at ");
    }

    [Fact]
    public async Task DismissingACutOffAsksCardDeniesItBySayingSo()
    {
        var (node, _) = await Restarted();
        await using var disposed = node;

        (await Send(node, new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(Card(node).Id), Who = "gui" })).Error.ShouldBeNull();

        node.Delivery.Calls.ShouldBe([$"stop {Session}", $"resume {Session}"]);
        node.Delivery.Resumes.ShouldHaveSingleItem().Text.ShouldContain("go on another way");
        Card(node).State.ShouldBe(CardState.Closed);
    }

    [Fact]
    public async Task ALateAnswerIsThePersonsAndTheWatchtowerSendsItOnlyWithTheirWords()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        await EndedByItself(node);
        var tower = $"{node.Options.Machine.ToLowerInvariant()}-watchtower";
        var folder = Path.Combine(node.Folder, "claude", "projects", "proj-a");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, AgentRows.SessionA + ".jsonl"),
        [
            """{"type":"user","message":{"role":"user","content":"the brief"}}""",
            """{"type":"user","origin":{"kind":"human"},"message":{"role":"user","content":"yes please allow it and go ahead"}}""",
        ]);
        node.Agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, tower, status: "busy"), Waiting(node, "busy"));
        await node.App.Services.GetRequiredService<SessionTracker>().PollAsync(Ct);
        CommandRequest Pressed(string? why) => new() { Verb = Verbs.Answer, Target = Verbs.CardTarget(Card(node).Id), Args = ["Allow once"], Who = tower, Agent = true, Why = why };

        (await Send(node, Pressed(null))).Error.ShouldBe(Standing.SessionAskIsThePersons);
        (await Send(node, Pressed("please allow it"))).Error.ShouldBeNull();

        node.Delivery.Relays.ShouldHaveSingleItem().Text.ShouldContain("send exactly the same one again");
    }
}
