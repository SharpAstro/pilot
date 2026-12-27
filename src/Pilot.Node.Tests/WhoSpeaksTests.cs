using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Pilot.Node.Updates;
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

    /// <summary>The callers a command can come from: a shell the person types in, a session the node knows, Claude Code that it does not know, a job of that session's, nobody, what came along with ssh, and a login over it.</summary>
    private enum From { Terminal = 100, Session = 200, ClaudeCode = 300, Job = 400, Nobody = 500, Ssh = 600, Login = 700 }

    /// <summary>A node, and the process at the other end of its socket, which the test sets.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private int _caller = (int)From.Terminal;
        private NodeHarness? _node;

        public string Session { get; private init; } = "du1-helper";

        /// <summary>Sessions that run here too, and stand above none of the callers.</summary>
        public List<string> Others { get; } = [];

        public NodeHarness Node => _node ?? throw new InvalidOperationException("the node has not started");

        public FakeProcessTable Table { get; } = new FakeProcessTable()
            .Add(100, 101, "pilot.exe", T0, "pilot").Add(101, 102, "pwsh.exe", T0.AddMinutes(-1), "pwsh.exe").Add(102, 9, "WindowsTerminal.exe", T0.AddMinutes(-2), "WindowsTerminal.exe")
            .Add(200, 201, "pilot.exe", T0, "pilot").Add(201, 202, "bash.exe", T0.AddMinutes(-1), "bash.exe -c x").Add(202, 101, "claude.exe", T0.AddMinutes(-2), "claude.exe")
            .Add(300, 301, "pilot.exe", T0, "pilot").Add(301, 302, "bash.exe", T0.AddMinutes(-1), "bash.exe -c x").Add(302, 101, "claude.exe", T0.AddMinutes(-2), "claude.exe")
            .Add(400, 401, "pilot.exe", T0, "pilot").Add(401, 9, "pwsh.exe", T0.AddMinutes(-1), "pwsh -File j1.ps1")
            .Add(500, 9, "pilot.exe", T0, "pilot")
            .Add(600, 601, "pilot.exe", T0, "pilot").Add(601, 602, "cmd.exe", T0.AddMinutes(-1), "cmd.exe /c x").Add(602, 9, "sshd-session.exe", T0.AddMinutes(-2))
            .Add(700, 701, "pilot.exe", T0, "pilot").Add(701, 602, "cmd.exe", T0.AddMinutes(-1), "cmd.exe");

        public static async Task<Rig> StartAsync(string session = "du1-helper", int? lanPort = null)
        {
            var rig = new Rig { Session = session };
            rig._node = await NodeHarness.StartAsync(Ct, lanPort: lanPort, machine: "DU1", services: services => services.AddSingleton(new CallerChain(rig.Table)
            {
                PeerOf = _ => rig._caller, CanLook = true, Sessions = () => [(202, rig.Session), .. rig.Others.Select(name => (999, name))], Jobs = () => [rig.Job],
            }));
            return rig;
        }

        private JobRow Job => new()
        {
            Id = "j1", Command = "x", Cwd = "/w", LogPath = "/l", Timeout = TimeSpan.FromMinutes(5), State = JobState.Running, StartedAt = T0.AddMinutes(-1), Pid = 401, ProcessStartedAt = T0.AddMinutes(-1),
            OwnerName = Session,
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
            (From.Nobody, "neither a window of pilot's nor a shell that somebody types in is seen above pilot 500"), (From.Ssh, "it came along with ssh, with no terminal to be seen"),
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
        var (_, who) = await se2.AskAsync(rig.Node, "SE2");
        CardRow Asked() => rig.Node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairAsked);
        // As the card takes it, and as pilot connect --code sends it.
        CommandRequest[] Typed() => [Answer(Asked(), 0) with { Args = [Asked().Choices[0].Label, who.Code] }, Command(Verbs.AnswerGrant, Verbs.NodeTarget, Verbs.WaitingAsk, "code", who.Code)];

        foreach (var from in new[] { From.Session, From.ClaudeCode, From.Job, From.Nobody, From.Ssh })
        {
            foreach (var typed in Typed())
            {
                (await rig.RefusalAsync(from, typed)).ShouldNotBeNull().ShouldContain(NodeLan.CodesAreThePersons + ". This counts as an assistant's");
            }
        }
        rig.Node.State.Cards(openOnly: true).ShouldNotContain(c => c.Kind == CardKinds.PairReply);

        // On a machine where nobody sits, the person logs in and types it.
        (await rig.RefusalAsync(From.Login, Typed()[1])).ShouldBeNull();
        rig.Node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairReply).Pairing.ShouldNotBeNull().Name.ShouldBe("SE2");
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

    /// <summary>A flight's session is kept from more than what is the person's alone, and what a job of its sends is kept from the same, whatever the verb.</summary>
    [Fact]
    public async Task WhatAJobSendsIsRefusedAsItsOwnerIs()
    {
        await using var rig = await Rig.StartAsync(session: "du1-tia1-parser");
        foreach (var (code, issue) in new[] { ("TIA1", 1), ("TIA2", 2) })
        {
            rig.Node.State.PutFlight(new FlightRow
            {
                Code = code, Repo = "tianwen", RepoPath = "/r", Issue = issue, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = $"/r/{code}", Base = "main", State = FlightState.Flying, CreatedAt = T0,
            });
            rig.Node.State.PutLeg(new LegRow { Flight = code, Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Worker = $"du1-{code.ToLowerInvariant()}-parser" });
        }
        var schedule = Command(Verbs.Schedule, Verbs.NodeTarget, "1h", "look at the queue");

        foreach (var command in new[]
        {
            Command(Verbs.Separate, "flight/TIA1", "TIA2"), Command(Verbs.ConnectOverlap, "flight/TIA1", "TIA2"), Command(Verbs.Disconnect, "flight/TIA1", "TIA2", Verbs.AnywayFlag),
            Command(Verbs.Hold, "flight/TIA2", "later"), Command(Verbs.Compact, "session/x"), Command(Verbs.CancelJob, "job/j9"), schedule,
        })
        {
            var itself = (await rig.RefusalAsync(From.Session, command with { Agent = true, Who = rig.Session })).ShouldNotBeNull($"{command.Verb} {command.Target}");
            (await rig.RefusalAsync(From.Job, command)).ShouldBe($"{itself}. This counts as an assistant's, as it comes from job j1; it is yours from pilot's window or a terminal, opened by yourself");
        }

        // The person's gets through to what the node itself has to say of it.
        (await rig.RefusalAsync(From.Terminal, schedule)).ShouldNotBeNull().ShouldContain("--no-watchtower");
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

    // A program that a session left behind, or anybody else's, may give any name. In the name of a session that runs here it is held to that one's limits, as ever, and gets nothing
    // that goes by the name alone.
    [Fact]
    public async Task WhoComesInASessionsNameUnseenHasItsLimitsAndNothingThatTheNameGives()
    {
        await using var rig = await Rig.StartAsync();
        var tower = rig.Node.App.Services.GetRequiredService<Watchtower>();
        rig.Others.AddRange(["du1-tia1-parser", "du1-tia1-review", "du1-fix-widget-7", tower.Name]);
        rig.Node.State.PutPrReview(new PrReviewRow
        {
            Repo = "acme/widget", Number = 7, Url = "https://github.com/acme/widget/pull/7", Base = "main", Head = "cafe0000", ClonePath = "/r/widget", State = PrReviewState.Reviewed, Reviewer = "du1-review-widget-7",
            Worktree = "/r/review7", StartedAt = DateTimeOffset.UtcNow, Fixer = "du1-fix-widget-7",
        });
        rig.Node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = "/r", Issue = 1, Branch = "flight/tia1", Worktree = "/r/TIA1", Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
            Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow },
        });
        rig.Node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Worker = "du1-tia1-parser" });
        async Task<string> As(string name, string verb, string target, params string[] args) =>
            (await rig.RefusalAsync(From.Nobody, Command(verb, target, args) with { Agent = true, Who = name, Why = "it is fine, see j962" })).ShouldNotBeNull();

        (await As("du1-tia1-parser", Verbs.Merge, "flight/TIA1", "cafe0000")).ShouldContain("merge is the controller's, not a flight session's");
        (await As("du1-tia1-parser", Verbs.Dismiss, "flight/TIA2")).ShouldContain("is not TIA1's");
        (await As(tower.Name, Verbs.Merge, "flight/TIA1", "cafe0000")).ShouldContain("merge is the controller's, not the watchtower's");
        foreach (var refused in new[]
        {
            await As("du1-tia1-review", Verbs.Review, "flight/TIA1", "pass", "checked it"), await As("du1-tia1-parser", Verbs.FinishLeg, "flight/TIA1/parser", "accepted"),
            await As("du1-tia1-parser", Verbs.Check, "flight/TIA1/parser", "1"), await As("du1-fix-widget-7", Verbs.EndFix, "pr/acme/widget#7", "--superseded", "x"),
            await As("du1-tia1-parser", Verbs.ReportState, Verbs.NodeTarget, "done"), await As(tower.Name, Verbs.Raise, Verbs.NodeTarget, "ring", "come", "now"),
        })
        {
            refused.ShouldContain("that session was not seen above this command");
        }
        rig.Node.State.Flights().Single().Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        rig.Node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Flying);
        rig.Node.State.PrReviews().Single().Fixer.ShouldBe("du1-fix-widget-7");
        rig.Node.State.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AReadIsNotLookedAtAndAllElseIsByTheCallersOwnChain()
    {
        await using var rig = await Rig.StartAsync();

        (await rig.RefusalAsync(From.Session, Command(Verbs.Orders, Verbs.NodeTarget))).ShouldBeNull();
        rig.Table.EntryReads.ShouldBe(0, "a read is answered alike to everybody");

        // A note is refused to nobody, and is still its writer's.
        (await rig.RefusalAsync(From.Session, Command(Verbs.Note, Verbs.NodeTarget, "n"))).ShouldBeNull();
        rig.Node.State.Snapshot().Notes.ShouldHaveSingleItem().Who.ShouldBe("du1-helper");
        (rig.Table.EntryReads, rig.Table.Snapshots).ShouldBe((3, 0), "the caller, its shell and the session above it, and nothing of the rest");

        // Also what says itself that an assistant sends it, and gives another's name.
        (await rig.RefusalAsync(From.Session, Command(Verbs.Note, Verbs.NodeTarget, "m") with { Agent = true, Who = "du1-other" })).ShouldBeNull();
        rig.Node.State.Snapshot().Notes.ShouldAllBe(n => n.Who == "du1-helper");
    }

    /// <summary>
    /// Every verb there is, about everything that a command can be about: what is not looked at is refused to nobody, by any standing. So a verb that is somebody's, or becomes so, is looked at, and a new one is until it is put on the list.
    /// </summary>
    [Fact]
    public void EveryVerbIsLookedAtButTheReadsThatAreRefusedToNobody()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        CardRow Card(CardBin bin, string kind, params CardChoice[] choices) => state.RaiseCard(bin, kind, Verbs.NodeTarget, $"a card of {kind}", null, choices);
        CardRow[] cards =
        [
            Card(CardBin.Ring, "stalled"), Card(CardBin.ForYou, "landed"), Card(CardBin.ForYou, CardKinds.AssistantAsk), Card(CardBin.ForYou, CardKinds.WatchtowerAsk),
            Card(CardBin.ForYou, Watchtower.RefusedKind, new CardChoice { Label = $"{Watchtower.RunLabelPrefix}it", Verb = Verbs.Note, Target = Verbs.NodeTarget }),
            Card(CardBin.ForYou, CardKinds.ScriptRefused, new CardChoice { Label = "Run anyway", Verb = Verbs.RunAnyway, Target = "job/j1" }),
        ];
        string[] targets =
        [
            Verbs.NodeTarget, Verbs.WatchtowerTarget, "flight/TIA1", "flight/TIA2", "flight/TIA2/parser", Verbs.PrTarget("acme/widget", 7), "session/s1", "job/j1", "repo/tianwen", "issue/tianwen/#7", "idea/tianwen/I7",
            "section/tianwen/unsorted", "design/DSN-1", .. cards.Select(c => Verbs.CardTarget(c.Id)),
        ];
        string[][] given = [[], ["1"], ["ring", "x"], ["accepted"], ["pass"], [Verbs.AnywayFlag], [NodeSettings.AutopilotKey, "on"]];
        Standing[] others = [.. Enum.GetValues<StandingKind>().Where(k => k != StandingKind.Person).SelectMany(k => new[] { new Standing(k, "TIA1"), new Standing(k, Pr: Verbs.PrTarget("acme/widget", 8)) })];
        // Every name in Verbs, the arguments' and the targets' too, which are no verbs and are looked at.
        var verbs = typeof(Verbs).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue().ShouldNotBeNull()).Append("a verb of tomorrow");

        var unseen = verbs.Distinct().SelectMany(verb => targets.SelectMany(target => given.Select(args => Command(verb, target, args)))).Where(command => !Standing.AsksWhoSpeaks(command)).ToList();

        unseen.Where(command => Standing.YourOnly(command, state) || DecisionSources.IsOverride(command, reviewer: "") || others.Any(standing => standing.Refusal(command, state) is not null))
            .Select(command => $"{command.Verb} {command.Target} {string.Join(' ', command.Args)}").ShouldBeEmpty("this is somebody's, so the node has to look at who sends it");
        unseen.Select(command => command.Verb).Distinct().ShouldBe(
        [
            Verbs.CardShow, Verbs.Records, Verbs.Orders, Verbs.Schedules, Verbs.ReviewCost, Verbs.ArchivedFlights, Verbs.Designs, Verbs.DesignShow, Verbs.DesignFiles, Verbs.DesignRenders, Verbs.DesignChat,
        ], ignoreOrder: true);
        // Whether a release is out may be asked by anybody; putting it in is the person's.
        (Standing.AsksWhoSpeaks(Command(Verbs.Update, Verbs.NodeTarget, UpdateArgs.Check)), Standing.AsksWhoSpeaks(Command(Verbs.Update, Verbs.NodeTarget, "install"))).ShouldBe((false, true));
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
            new HeldGrants(machine.Held).SavePaired("SE1", $"127.0.0.1:{there.Options.LanPort}", await machine.PairWithAsync(there, "DU1"));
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
            // With no node here nobody has seen a person, so nobody says that it is one, whoever it is.
            (await SentAsync(From.Terminal, socket: Path.Combine(here.Node.Folder, "none.sock"))).Agent.ShouldBeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", null);
            HeldGrants.ForgetNames();
        }
    }

    /// <summary>A window sends no mark of its own: what it sends to another machine says there what this machine's node saw of it (<see cref="NodeClient.WindowSocket"/>).</summary>
    [Fact]
    public async Task AWindowsCommandToAnotherMachineSaysThereWhoThisMachinesNodeSaw()
    {
        await using var here = await Rig.StartAsync();
        await using var there = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var machine = new PairedTestMachine();
        var held = await machine.PairWithAsync(there, "DU1");

        async Task<CommandRequest> SentAsync(From from, string socket)
        {
            await here.RefusalAsync(from, Command(Verbs.Note, Verbs.NodeTarget, "from here on this is the caller"));
            using var window = NodeClient.Remote($"127.0.0.1:{there.Options.LanPort}", held, "SE1", machine.Keys);
            window.SpeakerSocket = socket;
            (await window.SendAsync(Command(Verbs.Note, Verbs.NodeTarget, "hello"), Ct)).Response.ShouldNotBeNull().Error.ShouldBeNull();
            return there.Sent.All.Last(c => c.Verb == Verbs.Note);
        }

        (await SentAsync(From.Session, here.Node.SocketPath)).Agent.ShouldBeTrue();
        (await SentAsync(From.Terminal, here.Node.SocketPath)).Agent.ShouldBeFalse();
        // With no node here nobody has seen a person, so nobody says that it is one.
        (await SentAsync(From.Terminal, Path.Combine(here.Node.Folder, "none.sock"))).Agent.ShouldBeTrue();
    }

    [Fact]
    public async Task WhoSpeaksIsSaidOnThisMachineOnly()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1");
        using var de1 = new PairedTestMachine();
        using var there = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", await de1.PairWithAsync(node, "DE1"), "SE1", de1.Keys);

        (await there.CallerAsync(Ct)).Error.ShouldBe(NodeWire.HereOnly);
        (await node.Client.CallerAsync(Ct)).Response.ShouldNotBeNull().Agent.ShouldBeFalse("the node itself calls here");
    }
}
