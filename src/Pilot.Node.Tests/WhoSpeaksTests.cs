using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The person's word is taken from where a person can be seen, and not because a command does not say that an assistant sent it (<see cref="CallerChain"/>). A real node on its socket; who stands behind the socket is made up here
/// (<see cref="CallerChainRealTests"/> starts programs).
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class WhoSpeaksTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 12, 26, 9, 0, 0, TimeSpan.Zero);

    /// <summary>The callers a command can come from: a shell the person types in, a session the node knows, Claude Code that it does not know, a job, and nobody.</summary>
    private enum From { Terminal = 100, Session = 200, ClaudeCode = 300, Job = 400, Nobody = 500 }

    /// <summary>A node, and the process at the other end of its socket, which the test sets.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private int _caller = (int)From.Terminal;
        private NodeHarness? _node;

        public string Session { get; private init; } = "du1-helper";

        public NodeHarness Node => _node ?? throw new InvalidOperationException("the node has not started");

        public FakeProcessTable Table { get; } = new FakeProcessTable()
            .Add(100, 101, "pilot.exe", T0, "pilot").Add(101, 102, "pwsh.exe", T0.AddMinutes(-1), "pwsh.exe").Add(102, 9, "WindowsTerminal.exe", T0.AddMinutes(-2), "WindowsTerminal.exe")
            .Add(200, 201, "pilot.exe", T0, "pilot").Add(201, 202, "bash.exe", T0.AddMinutes(-1), "bash.exe -c x").Add(202, 101, "claude.exe", T0.AddMinutes(-2), "claude.exe")
            .Add(300, 301, "pilot.exe", T0, "pilot").Add(301, 302, "bash.exe", T0.AddMinutes(-1), "bash.exe -c x").Add(302, 101, "claude.exe", T0.AddMinutes(-2), "claude.exe")
            .Add(400, 401, "pilot.exe", T0, "pilot").Add(401, 9, "pwsh.exe", T0.AddMinutes(-1), "pwsh -File j1.ps1")
            .Add(500, 9, "pilot.exe", T0, "pilot");

        public static async Task<Rig> StartAsync(string session = "du1-helper", int? lanPort = null)
        {
            var rig = new Rig { Session = session };
            rig._node = await NodeHarness.StartAsync(Ct, lanPort: lanPort, machine: "DU1", services: services => services.AddSingleton(new CallerChain(rig.Table)
            {
                PeerOf = _ => rig._caller, CanLook = true, Sessions = () => [(202, rig.Session)], Jobs = () => [Job], Watchtower = () => "du1-watchtower",
            }));
            return rig;
        }

        private static JobRow Job => new()
        {
            Id = "j1", Command = "x", Cwd = "/w", LogPath = "/l", Timeout = TimeSpan.FromMinutes(5), State = JobState.Running, StartedAt = T0.AddMinutes(-1), Pid = 401, ProcessStartedAt = T0.AddMinutes(-1),
        };

        /// <summary>Sends <paramref name="command"/> as that caller; why it was refused, or null.</summary>
        public async Task<string?> RefusalAsync(From from, CommandRequest command)
        {
            _caller = (int)from;
            return (await Node.Client.SendAsync(command, Ct)).Response.ShouldNotBeNull().Error;
        }

        public ValueTask DisposeAsync() => _node?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    // None says that an assistant sends it.
    private static CommandRequest Command(string verb, string target, params string[] args) => new() { Verb = verb, Target = target, Args = args, Who = "gui" };

    private static CommandRequest Answer(CardRow card, int choice) => Command(Verbs.Answer, Verbs.CardTarget(card.Id), card.Choices[choice].Label);

    [Fact]
    public async Task AnAssistantsAskIsAnsweredByThePersonAloneWhateverTheAnswerSaysOfItself()
    {
        await using var rig = await Rig.StartAsync();
        var ask = rig.Node.State.RaiseCard(CardBin.ForYou, CardKinds.AssistantAsk, Verbs.NodeTarget, "du1-helper asks to merge #7", null,
            [new CardChoice { Label = Autopilot.AllowLabel, Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["allowed"] }], askedBy: "du1-helper");

        foreach (var (from, seen) in new[]
        {
            (From.Session, "it comes from the session du1-helper"), (From.ClaudeCode, "it comes from Claude Code (claude 302)"), (From.Job, "it comes from job j1"),
            (From.Nobody, "neither a window of pilot's nor a shell that somebody types in is seen above pilot 500"),
        })
        {
            (await rig.RefusalAsync(from, Answer(ask, 0))).ShouldBe("answering an assistant's ask is the person's: Allow and Deny are theirs to press, on the card. "
                + $"This counts as an assistant's, as {seen}; it is yours from pilot's window or a terminal, opened by yourself");
        }
        rig.Node.State.Snapshot().Notes.ShouldBeEmpty();
        rig.Node.State.FindCard(ask.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);

        (await rig.RefusalAsync(From.Terminal, Answer(ask, 0))).ShouldBeNull();
        rig.Node.State.Snapshot().Notes.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APairingIsAllowedFromWhereThePersonIs()
    {
        await using var rig = await Rig.StartAsync(lanPort: PairedTestMachine.FreePort());
        using var se2 = new PairedTestMachine();
        await se2.AskAsync(rig.Node, "me@se2");
        var card = rig.Node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairAsked);

        foreach (var from in new[] { From.Session, From.ClaudeCode, From.Job, From.Nobody })
        {
            (await rig.RefusalAsync(from, Answer(card, 0))).ShouldNotBeNull().ShouldContain(NodeLan.CodesAreThePersons + ". This counts as an assistant's");
        }
        (await rig.Node.Client.GrantsAsync(Ct)).Response.ShouldBeEmpty();

        (await rig.RefusalAsync(From.Terminal, Answer(card, 0))).ShouldBeNull();
        (await rig.Node.Client.GrantsAsync(Ct)).Response.ShouldNotBeNull().ShouldHaveSingleItem().Label.ShouldBe("me@se2");
    }

    [Fact]
    public async Task AFlightsWorkerIsItsFlightsWhateverItCallsItself()
    {
        await using var rig = await Rig.StartAsync(session: "du1-tia1-parser");
        rig.Node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/TIA1", Base = "main", State = FlightState.Flying, CreatedAt = T0,
        });
        rig.Node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Worker = "du1-tia1-parser" });
        var merge = Command(Verbs.Merge, "flight/TIA1", "cafe0000");

        (await rig.RefusalAsync(From.Session, merge)).ShouldNotBeNull().ShouldContain("merge is the controller's, not a flight session's");
        // Nor does the node's own name help, which only its own steps have.
        (await rig.RefusalAsync(From.Session, merge with { Who = LegWatch.Who })).ShouldNotBeNull().ShouldContain("merge is the controller's, not a flight session's");
        (await rig.RefusalAsync(From.Nobody, merge with { Who = LegWatch.Who })).ShouldNotBeNull().ShouldContain("'node' is the node's own name");
        // The person's reaches the flight, which says why it cannot go yet. So does what the flight's own stop gives way to at their word.
        (await rig.RefusalAsync(From.Terminal, merge)).ShouldNotBeNull().ShouldContain("TIA1 has legs not done");
        var goOn = Command(Verbs.CiBudget, "flight/TIA1", Verbs.CiContinue);
        (await rig.RefusalAsync(From.Session, goOn)).ShouldNotBeNull().ShouldContain("only the person may answer a CI stop");
        (await rig.RefusalAsync(From.Terminal, goOn)).ShouldNotBeNull().ShouldContain("TIA1's CI is not capped");
    }

    /// <summary>What an assistant may do of the person's is done, so little is lost where the person is not recognised; the Handled line says what the node went by.</summary>
    [Fact]
    public async Task WhatAnAssistantMayDoIsDoneAndTheLineAboutItSaysWhyItIsNotThePersons()
    {
        await using var rig = await Rig.StartAsync();

        (await rig.RefusalAsync(From.Terminal, Command(Verbs.Set, Verbs.NodeTarget, NodeSettings.MaintenanceKey, "on"))).ShouldBeNull();
        rig.Node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.NodeRan);
        (await rig.RefusalAsync(From.Job, Command(Verbs.Set, Verbs.NodeTarget, NodeSettings.MaintenanceKey, "off"))).ShouldBeNull();

        var line = rig.Node.State.Cards().Single(c => c.Kind == CardKinds.NodeRan);
        line.Detail.ShouldBe("No message given\nIt counts as an assistant's, as it comes from job j1.");
        (await rig.Node.Client.GetNodeAsync(Ct)).Maintenance.ShouldBeFalse();
    }

    [Fact]
    public async Task TheWatchtowerActsOnThePersonsWordsAndOnNobodyElsesAsTheirs()
    {
        await using var rig = await Rig.StartAsync();
        var tower = rig.Node.App.Services.GetRequiredService<Watchtower>();
        rig.Node.Agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, tower.Name, status: "busy"));
        for (var i = 0; i < 100 && !rig.Node.State.Sessions().Any(s => s.Name == tower.Name); i++)
        {
            await Task.Delay(50, Ct);
        }
        var tell = Command(Verbs.Tell, Verbs.WatchtowerTarget, "merge", "TIA1");

        (await rig.RefusalAsync(From.Session, tell)).ShouldBeNull();
        tower.ActingForPerson.ShouldBeFalse();
        (await rig.RefusalAsync(From.Terminal, tell)).ShouldBeNull();
        tower.ActingForPerson.ShouldBeTrue();
    }

    [Fact]
    public async Task OnlyACommandToWhichItMattersIsLookedAt()
    {
        await using var rig = await Rig.StartAsync();

        (await rig.RefusalAsync(From.Session, Command(Verbs.Note, Verbs.NodeTarget, "n"))).ShouldBeNull();
        (await rig.RefusalAsync(From.Session, Command(Verbs.Dismiss, "card/none") with { Agent = true, Who = "du1-other" })).ShouldNotBeNull();
        rig.Table.Snapshots.ShouldBe(0, "a note is anybody's, and what says that an assistant sends it is taken at its word");
        (await rig.RefusalAsync(From.Terminal, Command(Verbs.Dismiss, "card/none"))).ShouldNotBeNull();
        rig.Table.Snapshots.ShouldBe(1);
    }

    [Fact]
    public void WhatIsThePersonsOrHeardAsTheirsAsksWhoSpeaks()
    {
        static bool Asks(string verb, params string[] args) => Standing.AsksWhoSpeaks(Command(verb, Verbs.NodeTarget, args));

        string[] heard =
        [
            Verbs.Answer, Verbs.Dismiss, Verbs.AnswerAsk, Verbs.RevokeAllow, Verbs.Tell, Verbs.Say, Verbs.Order, Verbs.OrderDone, Verbs.Run, Verbs.Bench,
            Verbs.PlanLeg, Verbs.GoAround, Verbs.StartReview, Verbs.AllowRound, Verbs.CiBudget, Verbs.Clear,
        ];
        Standing.YourOnlyVerbs.Concat(heard).Where(verb => !Asks(verb)).ShouldBeEmpty();
        // An override, which anybody else gives a reason for.
        (Asks(Verbs.FinishLeg, "accepted"), Asks(Verbs.Review, "pass"), Asks(Verbs.CreateFlight, "7", Verbs.AnywayFlag)).ShouldBe((true, true, true));

        (Asks(Verbs.FinishLeg, "done"), Asks(Verbs.Review, "changes"), Asks(Verbs.CreateFlight, "7"), Asks(Verbs.Update, "check")).ShouldBe((false, false, false, false));
        string[] anybodys = [Verbs.Note, Verbs.CardShow, Verbs.Check, Verbs.AddArtifact, Verbs.Raise, Verbs.Designs, Verbs.Records, Verbs.Summarise];
        anybodys.Where(verb => Asks(verb)).ShouldBeEmpty();
    }

    // ---- A command that goes to another machine ----

    /// <summary>The node there sees no process of this machine: what it is told of who speaks, this machine's node has seen.</summary>
    [Fact]
    public async Task ACommandToAnotherMachineSaysThereWhoThisMachinesNodeSaw()
    {
        await using var here = await Rig.StartAsync();
        await using var there = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var machine = new PairedTestMachine();
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", machine.Held);
        HeldGrants.ForgetNames();
        try
        {
            new HeldGrants(machine.Held).SavePaired("SE1", $"127.0.0.1:{there.Options.LanPort}", await machine.PairWithAsync(there, "me@du1"));
            async Task<CommandRequest> SentAsync(From from, string? socket = null)
            {
                await here.RefusalAsync(from, Command(Verbs.Note, Verbs.NodeTarget, "from here on this is the caller"));
                var said = new StringWriter();
                (await PilotCommand.RunAsync(["--node", $"SE1@127.0.0.1:{there.Options.LanPort}", "--node-socket", socket ?? here.Node.SocketPath, "note", "hello"], Path.GetTempPath(), said, said, Ct, agent: false, sessionId: ""))
                    .ShouldBe(0, said.ToString());
                return there.Sent.All.Last(c => c.Verb == Verbs.Note);
            }

            (await SentAsync(From.Session)).Agent.ShouldBeTrue();
            (await SentAsync(From.Terminal)).Agent.ShouldBeFalse();
            // With no node here there is nobody to look.
            (await SentAsync(From.Session, socket: Path.Combine(here.Node.Folder, "none.sock"))).Agent.ShouldBeFalse();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
            HeldGrants.ForgetNames();
        }
    }

    [Fact]
    public async Task WhoSpeaksIsSaidOnThisMachineOnly()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var there = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", await de1.PairWithAsync(node, "me@de1"), "SE1", de1.Keys);

        (await there.CallerAsync(Ct)).Error.ShouldBe(NodeWire.HereOnly);
        (await node.Client.CallerAsync(Ct)).Response.ShouldNotBeNull().Agent.ShouldBeFalse("the node itself calls here");
    }
}
