using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The person's word in the watchtower's chat (#473): on Remote Control their messages reach its session past the node, so the
/// node reads its transcript. An answer or a dismissal of a card that quotes the person's latest message, in the turn it began,
/// passes the person-only fences; any other stays fenced as it was.
/// </summary>
public sealed class PersonsWordTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Words = "yes please allow it and go ahead";
    private const string Quote = "please allow it";

    private static string Lookout(NodeHarness node) => $"{node.Options.Machine.ToLowerInvariant()}-watchtower";

    private static string Said(string text) =>
        $$$"""{"type":"user","timestamp":"2026-10-30T09:00:00Z","message":{"role":"user","content":"{{{text}}}"}}""";

    private static string Replied(string text) =>
        $$$"""{"type":"assistant","timestamp":"2026-10-30T09:00:01Z","message":{"role":"assistant","content":[{"type":"text","text":"{{{text}}}"}]}}""";

    // The watchtower's brief as Claude Code records the prompt the node started it with: typed, a human origin, no [node] in front.
    private static string Brief(NodeHarness node) => new JsonObject
    {
        ["type"] = "user",
        ["timestamp"] = "2026-10-30T08:59:00Z",
        ["message"] = new JsonObject { ["role"] = "user", ["content"] = Briefs.Watchtower(Lookout(node), [], [], [], "pilot") },
        ["origin"] = new JsonObject { ["kind"] = "human" },
        ["promptSource"] = "typed",
        ["turnOrigin"] = "human",
    }.ToJsonString();

    // The watchtower's transcript: its brief first, as every one begins, then the lines given.
    private static void Transcript(NodeHarness node, params string[] lines)
    {
        var folder = Path.Combine(node.Folder, "claude", "projects", "proj-a");
        Directory.CreateDirectory(folder);
        File.WriteAllLines(Path.Combine(folder, AgentRows.SessionA + ".jsonl"), [Brief(node), .. lines]);
    }

    // The CLI as a person runs it (no agent, no session), or as the watchtower's session does when given its session id.
    private static Task<int> Cli(NodeHarness node, TextWriter output, string? sessionId, params string[] args) =>
        PilotCommand.RunAsync(["--node-socket", node.SocketPath, .. args], node.Folder, output, output, Ct, agent: sessionId is not null, sessionId: sessionId ?? "");

    private static async Task Tower(NodeHarness node, string status)
    {
        var name = Lookout(node);
        node.Agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, name, status: status));
        var want = status == "busy" ? SessionState.Working : SessionState.Idle;
        for (var i = 0; i < 100 && !node.State.Sessions().Any(s => s.Name == name && s.State == want); i++)
        {
            await Task.Delay(50, Ct);
        }
        node.State.Sessions().ShouldContain(s => s.Name == name && s.State == want);
    }

    private static Task<CommandResult> Answer(NodeHarness node, CardRow card, string choice, string? why, params string[] words) =>
        Send(node, new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [choice, .. words], Who = Lookout(node), Agent = true, Why = why });

    private static async Task<CommandResult> Send(NodeHarness node, CommandRequest command) =>
        (await node.Client.SendAsync(command, Ct)).Response.ShouldNotBeNull();

    // A ring card an assistant's ask would press Allow on: dismissing it is the person's alone.
    private static (CardRow Ask, CardRow Ring) AskToDismissARing(NodeHarness node)
    {
        var ring = node.State.RaiseCard(CardBin.Ring, "stall", "flight/TIA1/parser", "parser has stalled", "no word for 20 minutes");
        var ask = node.State.RaiseCard(CardBin.ForYou, CardKinds.AssistantAsk, "card/" + ring.Id, "du1-helper asks to dismiss the stall", "Acting on: leave it",
            [new CardChoice { Label = Autopilot.AllowLabel, Verb = Verbs.Dismiss, Target = Verbs.CardTarget(ring.Id), Args = ["not a stall"] }], askedBy: "du1-helper");
        return (ask, ring);
    }

    private static CardRow FailedLeg(NodeHarness node, SeededRepos repos)
    {
        // Finishing a leg looks at its plane, so the plane is a repository, on the in-memory git (#952) the node runs on.
        var plane = repos.Seed("plane");
        node.State.PutFlight(new FlightRow
        {
            Code = "TIA1", Repo = "tianwen", RepoPath = plane, Issue = 1, Branch = "flight/tia1", Worktree = plane, Base = "main",
            State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, Title = "Sky map",
        });
        node.State.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Failed, Worker = "du1-tia1-parser", Report = "no ephemeris" });
        return node.State.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA1/parser", "parser failed", "no ephemeris",
            // The node's real choices: a fresh worker only. No accept choice (#797 left it off); marking it done is the CLI's, with a reason.
            [new CardChoice { Label = Verbs.FreshWorker, Verb = Verbs.GoAround, Target = Verbs.LegTarget("TIA1", "parser"), Args = ["the last worker stopped: no ephemeris"] }]);
    }

    // The watchtower's finish-leg accepted on the failed leg, as the person's word in its chat would have it run.
    private static Task<CommandResult> FinishAccepted(NodeHarness node, string? why) =>
        Send(node, new CommandRequest { Verb = Verbs.FinishLeg, Target = Verbs.LegTarget("TIA1", "parser"), Args = ["accepted"], Who = Lookout(node), Agent = true, Why = why });

    [Fact]
    public async Task AnAssistantsAskAnsweredAtThePersonsWordRunsAndIsRecordedAsTheirs()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        var result = await Answer(node, ask, "Allow it", Quote);

        result.Error.ShouldBeNull();
        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().Single(c => c.Id == ask.Id).State.ShouldBe(CardState.Closed);
        var handled = node.State.Cards().Single(c => c.Kind == CardKinds.PersonsWord);
        handled.Bin.ShouldBe(CardBin.Handled);
        handled.Title.ShouldBe($"{Lookout(node)} answered {ask.Id} (Allow it) at the person's word in the chat");
        handled.Detail.ShouldBe(Quote);
    }

    /// <summary>What a pairing rests on is that a person reads a code on one machine and types it on the other, and the watchtower sees neither screen.</summary>
    [Fact]
    public async Task TheCodeOfAPairingIsNotTakenAtThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort());
        Transcript(node, Said(Words), Replied("on it"));
        await Tower(node, "busy");
        using var laptop = new PairedTestMachine();
        var (_, who) = await laptop.AskAsync(node, "LE2");
        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.PairAsked);

        var result = await Answer(node, card, card.Choices[0].Label, Quote, who.Code);

        result.Error.ShouldNotBeNull().ShouldContain(NodeLan.CodesAreThePersons);
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Open);

        // A no is taken, and the line about it stays on this machine, as the card does.
        (await Answer(node, card, card.Choices[1].Label, Quote)).Error.ShouldBeNull();
        node.State.Cards().Single(c => c.Kind == CardKinds.PersonsWord).ThisMachineOnly.ShouldBeTrue();
    }

    [Fact]
    public async Task AFailedLegIsMarkedDoneAnywayAtThePersonsWord()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Said("Mark it done anyway, the ephemeris is not needed"));
        await Tower(node, "busy");
        var card = FailedLeg(node, repos);

        var result = await FinishAccepted(node, "mark it done ANYWAY,   the ephemeris is not needed");

        result.Error.ShouldBeNull();
        var leg = node.State.Legs("TIA1").Single();
        leg.State.ShouldBe(LegState.Done);
        leg.Report.ShouldNotBeNull().ShouldContain($"the person (their word in {Lookout(node)}'s chat)");
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
        node.State.Decisions().ShouldContain(d => d.Kind == DecisionKinds.AcceptLeg && d.ByKind == DecisionByKinds.Person);
        var handled = node.State.Cards().Single(c => c.Kind == CardKinds.PersonsWord);
        handled.Bin.ShouldBe(CardBin.Handled);
        handled.Subject.ShouldBe(Verbs.LegTarget("TIA1", "parser"));
        handled.Title.ShouldBe($"{Lookout(node)} marked TIA1/parser done anyway at the person's word in the chat");
        handled.Detail.ShouldBe("mark it done ANYWAY,   the ephemeris is not needed");
    }

    [Fact]
    public async Task AFinishAcceptedWithoutTheWordInTheTurnOrWithAWhyThatDoesNotQuoteItIsRefused()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Said("Mark it done anyway, the ephemeris is not needed"));
        await Tower(node, "busy");
        FailedLeg(node, repos);

        (await FinishAccepted(node, "something the person never said")).Error.ShouldNotBeNull();
        (await FinishAccepted(node, null)).Error.ShouldNotBeNull();

        node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Failed);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AFinishAcceptedWithNoPersonsMessageInTheTurnIsRefused()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Replied("nothing yet"));
        await Tower(node, "busy");
        FailedLeg(node, repos);

        (await FinishAccepted(node, Quote)).Error.ShouldNotBeNull();

        node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Failed);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    // End to end as the watchtower runs it: pilot leg finish accepted --leg ... --why, named by its session id.
    [Fact]
    public async Task TheWatchtowersCliFinishAcceptedAtThePersonsWordMarksAFailedLegDone()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Typed(Words), Replied("on it"));
        await Tower(node, "busy");
        var card = FailedLeg(node, repos);
        var output = new StringWriter();

        (await Cli(node, output, AgentRows.SessionA, "leg", "finish", "accepted", "--leg", "TIA1/parser", "--why", Quote)).ShouldBe(0, output.ToString());

        node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Done);
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
        node.State.Decisions().ShouldContain(d => d.Kind == DecisionKinds.AcceptLeg && d.ByKind == DecisionByKinds.Person);
        var handled = node.State.Cards().Single(c => c.Kind == CardKinds.PersonsWord);
        handled.Subject.ShouldBe(Verbs.LegTarget("TIA1", "parser"));
        handled.Detail.ShouldBe(Quote);
    }

    [Fact]
    public async Task ADismissalAtThePersonsWordIsTakenToo()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words));
        await Tower(node, "busy");
        var (ask, _) = AskToDismissARing(node);

        var result = await Send(node, new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(ask.Id), Args = ["denied"], Who = Lookout(node), Agent = true, Why = Quote });

        result.Error.ShouldBeNull();
        node.State.Cards().Single(c => c.Id == ask.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().ShouldContain(c => c.Kind == CardKinds.PersonsWord);
    }

    private static CardRow SessionAskCard(NodeHarness node) =>
        node.State.RaiseCard(CardBin.Ring, CardKinds.SessionAsk, SessionAskCards.Subject("a1b2c3d4", "p1"), "du1-x asks leave to run", "the call",
            [new CardChoice { Label = "Deny it", Verb = Verbs.AnswerAsk, Target = Verbs.SessionTarget("a1b2c3d4"), Args = ["p1", "deny"] }]);

    [Fact]
    public async Task ASessionsAskIsNotAnsweredOrDismissedWithoutThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"));
        await Tower(node, "busy");
        var card = SessionAskCard(node);

        (await Answer(node, card, "Deny it", null)).Error.ShouldBe(Standing.SessionAskIsThePersons);
        (await Send(node, new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Who = Lookout(node), Agent = true })).Error.ShouldBe(Standing.SessionAskIsThePersons);

        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task ASessionsAskIsDismissedAtThePersonsWordAndRecorded()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"));
        await Tower(node, "busy");
        var card = SessionAskCard(node);

        var result = await Send(node, new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Who = Lookout(node), Agent = true, Why = Quote });

        result.Error.ShouldBeNull();
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().ShouldContain(c => c.Kind == CardKinds.PersonsWord);
        node.State.Decisions().ShouldContain(d => d.ByKind == DecisionByKinds.Person);
    }

    [Fact]
    public async Task ASessionsAskIsAnsweredAtThePersonsWordAndRecorded()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"));
        await Tower(node, "busy");
        var card = SessionAskCard(node);

        var result = await Answer(node, card, "Deny it", Quote);

        // No ask p1 is held here, so the choice is refused by the hook's side: past the person-only fence, and the card stays.
        result.Error.ShouldNotBeNull().ShouldNotBe(Standing.SessionAskIsThePersons);
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Open);
    }

    // A session's question in plain words, on the two cards it can have.
    private static CardRow QuestionInWords(NodeHarness node, string kind) =>
        node.State.RaiseCard(kind == LegWatch.Waiting ? CardBin.Ring : CardBin.ForYou, kind, Verbs.SessionTarget(AgentRows.SessionB[..8]), "du1-x waits on you: which of the two?", "Which of the two?",
            [new CardChoice { Label = LegWatch.AnswerLabel, Verb = Verbs.Say, Target = Verbs.SessionTarget(AgentRows.SessionB[..8]), AsksFor = "Your answer" }]);

    [Theory]
    [InlineData(LegWatch.Waiting)]
    [InlineData(CardKinds.SessionWaiting)]
    public async Task AQuestionInWordsIsNotAnsweredWithoutThePersonsWord(string kind)
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"));
        await Tower(node, "busy");
        var card = QuestionInWords(node, kind);

        (await Answer(node, card, LegWatch.AnswerLabel, null, "the left one")).Error.ShouldBe(Standing.WaitingAnswerIsThePersons);
        (await Answer(node, card, LegWatch.AnswerLabel, "the left one is plainly right", "the left one")).Error.ShouldBe(Standing.WaitingAnswerIsThePersons);
        var command = new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = [LegWatch.AnswerLabel, "the left one"], Who = Lookout(node), Agent = true };
        foreach (var forPerson in new[] { false, true })
        {
            Standing.Of(command, node.State, Lookout(node), forPerson).Refusal(command, node.State).ShouldBe(Standing.WaitingAnswerIsThePersons);
        }

        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Open);
        node.Delivery.Calls.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(LegWatch.Waiting)]
    [InlineData(CardKinds.SessionWaiting)]
    public async Task AQuestionInWordsIsAnsweredWithThePersonsWordAndItsReportGoes(string kind)
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"));
        const string name = "du1-tia1-asks";
        var cwd = node.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);
        var recent = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeMilliseconds();
        // No process has this id, so the node's wait for the stopped one to go ends at once.
        const int noProcess = int.MaxValue - 7;
        var tower = AgentRows.Interactive(AgentRows.SessionA, 4242, Lookout(node), status: "busy");
        node.Agents.Json = AgentRows.List(tower, AgentRows.Background(AgentRows.SessionB, name, "done", pid: noProcess, status: "idle", cwd: cwd, startedAt: recent));
        node.Delivery.ListingAfterStop = AgentRows.List(tower, AgentRows.Background(AgentRows.SessionB, name, "done", cwd: cwd, startedAt: recent));
        node.Delivery.ListingAfterResume = AgentRows.List(tower, AgentRows.Background(FakeSessionDelivery.Copy, name, "working", pid: noProcess, status: "busy", cwd: cwd, startedAt: recent));
        var reports = node.App.Services.GetRequiredService<ReportBook>();
        reports.Accept(AgentRows.SessionB, ReportBook.Blocked, "Which of the two?", null, DateTimeOffset.UtcNow.AddMinutes(-10)).ShouldBeTrue();
        await node.App.Services.GetRequiredService<SessionTracker>().PollAsync(Ct);
        var card = QuestionInWords(node, kind);

        var result = await Answer(node, card, LegWatch.AnswerLabel, Quote, "the left one");

        result.Error.ShouldBeNull();
        node.Delivery.Resumes.ShouldHaveSingleItem().Text.ShouldEndWith("the left one");
        reports.Of(AgentRows.SessionB).ShouldBeNull();
        node.State.Cards().Single(c => c.Id == card.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().ShouldContain(c => c.Kind == CardKinds.PersonsWord);
    }

    // The watchtower acting on the person's message is an assistant, which is no more the person than the watchtower is: it takes their words.
    [Fact]
    public async Task ActingOnThePersonsMessageIsNotItselfTheirAnswerToASessionsAsk()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var card = SessionAskCard(node);
        foreach (var verb in new[] { Verbs.Answer, Verbs.Dismiss })
        {
            var command = new CommandRequest { Verb = verb, Target = Verbs.CardTarget(card.Id), Args = ["Deny it"], Who = Lookout(node), Agent = true };

            Standing.Of(command, node.State, Lookout(node), lookoutForPerson: true).Refusal(command, node.State).ShouldBe(Standing.SessionAskIsThePersons);
        }
    }

    [Fact]
    public async Task WithNoPersonsMessageInItsTurnTheWatchtowerStaysFenced()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Replied("nothing yet"));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);
        FailedLeg(node, repos);

        (await Answer(node, ask, "Allow it", Quote)).Error.ShouldNotBeNull();
        (await FinishAccepted(node, Quote)).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().Single(c => c.Id == ask.Id).State.ShouldBe(CardState.Open);
        node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Failed);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AWhyThatIsNotTheLatestMessagesWordsIsRefused()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", "something the person never said")).Error.ShouldNotBeNull();
        (await Answer(node, ask, "Allow it", null)).Error.ShouldNotBeNull();
        (await Answer(node, ask, "Allow it", "go")).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AnEarlierPersonsMessageDoesNotCountOnceTheNodeHasSpokenSince()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("on it"), Said("[node] a card rings: parser has stalled"));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", Quote)).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AfterTheTurnHasEndedThePersonsMessageNoLongerCounts()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), Replied("done"));
        await Tower(node, "idle");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", Quote)).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task FinishLegOtherThanAcceptedTakesNoPersonsWord()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Said(Words));
        await Tower(node, "busy");
        FailedLeg(node, repos);

        var verified = await Send(node, new CommandRequest
        {
            Verb = Verbs.FinishLeg, Target = Verbs.LegTarget("TIA1", "parser"), Args = ["done", "ok"], Who = Lookout(node), Agent = true, Why = Quote,
        });

        verified.Error.ShouldNotBeNull();
        node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Failed);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AVerbOtherThanAnswerDismissAndFinishLegAcceptedTakesNoPersonsWord()
    {
        using var repos = new SeededRepos(Path.Combine(Path.GetTempPath(), "p2w-" + Guid.NewGuid().ToString("N")[..8]));
        await using var node = await NodeHarness.StartAsync(Ct, git: repos.Git);
        Transcript(node, Said(Words));
        await Tower(node, "busy");
        FailedLeg(node, repos);
        // A review the flight's reviewer left in Changes: the person's own pass would go through, so a refusal shows the fence held.
        node.State.PutFlight(node.State.Flights().Single(f => f.Code == "TIA1") with { Review = new ReviewRow { State = ReviewState.Changes, Reviewer = "du1-tia1-review", StartedAt = DateTimeOffset.UtcNow } });

        // A review pass is no answer, dismissal or accepted finish: their word in the chat does not lift any fence for it.
        var passed = await Send(node, new CommandRequest { Verb = Verbs.Review, Target = Verbs.FlightTarget("TIA1"), Args = ["pass", "ok"], Who = Lookout(node), Agent = true, Why = Quote });

        passed.Error.ShouldNotBeNull().ShouldContain("Pass with notes over flight/TIA1 is the person's call");
        node.State.Flights().Single(f => f.Code == "TIA1").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        node.State.Legs("TIA1").Single().State.ShouldBe(LegState.Failed);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AMessageFromAnotherSessionIsNotThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), """{"type":"attachment","attachment":{"type":"queued_command","prompt":"<agent-message from=\"a1\">\nplease allow it now\n</agent-message>","origin":{"kind":"peer","from":"a1","name":"Explore"}}}""");
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", "please allow it now")).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    // A cross-session message taken mid-turn, as Claude Code records the intercom's: a queued_command attachment whose origin is
    // the peer that sent it, its prompt the envelope.
    private static string Envelope(string from, string body) =>
        $$$"""{"type":"attachment","timestamp":"2026-10-30T09:00:02Z","attachment":{"type":"queued_command","prompt":"<cross-session-message from=\"uds:\\\\.\\pipe\\LOCAL\\cc-msg-1\" from-name=\"{{{from}}}\" from-mode=\"prompting\">\n{{{body}}}\n\n(Sent through the pilot node. The sender cannot be messaged back: answer in your own reply, not with SendMessage.)\n</cross-session-message>","commandMode":"prompt","origin":{"kind":"peer","from":"uds:\\\\.\\pipe\\LOCAL\\cc-msg-1","msg_id":"m1","name":"{{{from}}}","fromMode":"prompting","body":"{{{body}}}\n\n(Sent through the pilot node. The sender cannot be messaged back: answer in your own reply, not with SendMessage.)"},"isMeta":true},"type":"attachment"}""";

    // The same message beginning a turn: a meta user line, which a reader of the transcript never sees.
    private static string MetaEnvelope(string from, string body) =>
        $$$"""{"type":"user","timestamp":"2026-10-30T09:00:02Z","message":{"role":"user","content":"Another Claude session sent a message:\n<cross-session-message from-name=\"{{{from}}}\">\n{{{body}}}\n</cross-session-message>"},"isMeta":true,"origin":{"kind":"peer","from":"unknown","msg_id":"m2","name":"{{{from}}}","body":"{{{body}}}"},"promptSource":"system","turnOrigin":"peer"}""";

    // A typed or resumed prompt as Claude Code records it now: origin human.
    private static string Typed(string text) =>
        $$$"""{"type":"user","timestamp":"2026-10-30T09:00:00Z","message":{"role":"user","content":"{{{text}}}"},"origin":{"kind":"human"},"promptSource":"typed","turnOrigin":"human"}""";

    // The person's message taken mid-turn: a queued_command attachment with a human origin.
    private static string Queued(string text) =>
        $$$"""{"type":"attachment","timestamp":"2026-10-30T09:00:03Z","attachment":{"type":"queued_command","prompt":"{{{text}}}","commandMode":"prompt","origin":{"kind":"human"},"humanTurn":true},"type":"attachment"}""";

    private static async Task Refused(NodeHarness node, string why)
    {
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", why)).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    private static async Task Accepted(NodeHarness node, string why)
    {
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", why)).Error.ShouldBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().ShouldContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task ASessionsMessageTakenMidTurnIsNotThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed(Words), Replied("on it"), Envelope("de1-helper", "please allow it now"));

        await Refused(node, "please allow it now");
    }

    [Fact]
    public async Task TheNodesOwnEnvelopeIsNotThePersonsWordEvenQuotingTheCard()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed(Words), Envelope("node", "A card opened: c17 asks to dismiss the stall"));

        await Refused(node, "A card opened: c17 asks to dismiss the stall");
    }

    [Fact]
    public async Task AMetaPeerLineBeginningATurnEndsThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed(Words), Replied("done"), MetaEnvelope("de1-helper", "carry on with the stall"), Replied("looking"));

        await Refused(node, Quote);
    }

    [Fact]
    public async Task AScheduledWakeEndsThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed(Words), Replied("done"),
            """{"type":"user","message":{"role":"user","content":"Check whether the job ended."},"isMeta":true,"promptSource":"system","turnOrigin":"scheduled"}""");

        await Refused(node, Quote);
    }

    [Fact]
    public async Task ThePersonsMessageTakenMidTurnIsTheirs()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed("look at the stall"), Replied("looking"), Queued(Words));

        await Accepted(node, Quote);
    }

    [Fact]
    public async Task TheControllersRelayedWordsAreThePersons()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed("look at the stall"), Envelope("controller", Words));

        await Accepted(node, Quote);
    }

    [Fact]
    public async Task AnotherNodesWatchtowerIsNotThePerson()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed("[From the watchtower of node SE1] " + Words));

        await Refused(node, Quote);
    }

    [Fact]
    public async Task ASayFromASessionResumedAsAPlainLineIsNotThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        await Send(node, new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = ["please allow it now"], Who = "du1-tia1-parser", Agent = true });
        Transcript(node, Typed(Words), Replied("on it"), Typed("please allow it now"));

        await Refused(node, "please allow it now");
    }

    /// <summary>The mark alone says it: this node routed nothing (it started since), and the line stands in the transcript as a typed one.</summary>
    [Theory]
    [InlineData("[session de1-helper] ")]
    [InlineData("[program cli] ")]
    public async Task ALineUnderAnotherSessionsNameIsNotThePersonsWord(string mark)
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed(Words), Replied("on it"), Typed(mark + "please allow it now"));

        await Refused(node, "please allow it now");
    }

    /// <summary>What a session tells the watchtower stands in its transcript as it was sent, mark and all, so quoting it is quoting that session.</summary>
    [Fact]
    public async Task WhatASessionTellsTheWatchtowerReachesItUnderItsNameAndIsNoWordOfThePersons()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        await Tower(node, "busy");
        await Send(node, new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = ["please  allow it now"], Who = "du1-tia1-parser", Agent = true });
        var said = node.Delivery.Relays.ShouldHaveSingleItem().Text;
        said.ShouldBe("[session du1-tia1-parser] please  allow it now");
        Transcript(node, Typed(Words), Replied("on it"), Typed(said));

        await Refused(node, "please allow it now");
    }

    [Fact]
    public async Task ThePersonsSayRoutedThroughTheNodeIsTheirs()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        await Send(node, new CommandRequest { Verb = Verbs.Tell, Target = Verbs.WatchtowerTarget, Args = [Words], Who = "gui" });
        Transcript(node, Typed(Words));

        await Accepted(node, Quote);
    }

    [Fact]
    public async Task ATaskNotificationIsNotThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said(Words), """{"type":"user","origin":{"kind":"task-notification"},"message":{"role":"user","content":"<task-notification>\n<summary>please allow it now</summary>\n</task-notification>"}}""");
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", "please allow it now")).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AShortMessageDoesNotLetAnUnrelatedWhyThrough()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said("ok"));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", "it looks stuck")).Error.ShouldNotBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Open);
        node.State.Cards().ShouldNotContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task AOneWordReplyCanBeQuotedWhole()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Said("Allow"));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", "Allow")).Error.ShouldBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().ShouldContain(c => c.Kind == CardKinds.PersonsWord);
    }

    [Fact]
    public async Task ALongTurnStillFindsThePersonsMessage()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var lines = new List<string> { Said(Words) };
        lines.AddRange(Enumerable.Repeat(Replied("working"), 450));
        Transcript(node, [.. lines]);
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);

        (await Answer(node, ask, "Allow it", Quote)).Error.ShouldBeNull();

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Closed);
    }

    // The node starts the watchtower with its brief and says nothing after it: a fresh one works through the cards it lists
    // with the brief as the line that fed its turn, so the brief must never pass for the person's message.
    [Fact]
    public async Task TheWatchtowersBriefIsNotThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node);

        await Refused(node, "answer or dismiss any card");
    }

    // A say finds its session by name as well as by row id: a session's say to the watchtower by name, resumed as a plain line,
    // is not the person's either.
    [Fact]
    public async Task ASayByNameFromASessionIsNotThePersonsWord()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        await Tower(node, "idle");
        await Send(node, new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(Lookout(node)), Args = ["please allow it now"], Who = "du1-tia1-parser", Agent = true });
        Transcript(node, Typed(Words), Replied("on it"), Typed("please allow it now"));

        await Refused(node, "please allow it now");
    }

    [Fact]
    public async Task TheCliCarriesWhyOnAnAnswerAndADismissal_TheChoiceAndTheReasonUntouched()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var (ask, ring) = AskToDismissARing(node);
        var passed = node.State.RaiseCard(CardBin.ForYou, "note", Verbs.NodeTarget, "An old note", "nothing to do");
        var output = new StringWriter();

        (await Cli(node, output, null, "answer", ask.Id, "Allow it", "--why", Quote)).ShouldBe(0, output.ToString());
        (await Cli(node, output, null, "dismiss", passed.Id, "it", "has", "passed", "--why", Quote)).ShouldBe(0, output.ToString());

        node.State.Cards().Single(c => c.Id == ask.Id).Outcome.ShouldNotBeNull().ShouldStartWith(Autopilot.AllowLabel + ";");
        node.State.Cards().Single(c => c.Id == ring.Id).Outcome.ShouldBe("dismissed: not a stall");
        node.State.Cards().Single(c => c.Id == passed.Id).Outcome.ShouldBe("dismissed: it has passed");
        var box = AutopilotTests.BlackBox(node);
        box.Single(l => l.Verb == Verbs.Answer && l.Target == Verbs.CardTarget(ask.Id)).Why.ShouldBe(Quote);
        box.Single(l => l.Verb == Verbs.Dismiss && l.Target == Verbs.CardTarget(passed.Id)).Why.ShouldBe(Quote);
    }

    // End to end as the watchtower runs it: pilot answer from its session, which the CLI names by its session id, with the
    // person's words from its chat as --why.
    [Fact]
    public async Task TheWatchtowersCliAnswerAtThePersonsWordPressesAnAsksAllow()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        Transcript(node, Typed(Words), Replied("on it"));
        await Tower(node, "busy");
        var (ask, ring) = AskToDismissARing(node);
        var output = new StringWriter();

        (await Cli(node, output, AgentRows.SessionA, "answer", ask.Id, "Allow it", "--why", Quote)).ShouldBe(0, output.ToString());

        node.State.Cards().Single(c => c.Id == ring.Id).State.ShouldBe(CardState.Closed);
        node.State.Cards().Single(c => c.Id == ask.Id).Outcome.ShouldNotBeNull().ShouldStartWith(Autopilot.AllowLabel + ";");
        AutopilotTests.BlackBox(node).Single(l => l.Verb == Verbs.Answer).ShouldSatisfyAllConditions(l => l.Who.ShouldBe(Lookout(node)), l => l.Why.ShouldBe(Quote));
        var handled = node.State.Cards().Single(c => c.Kind == CardKinds.PersonsWord);
        handled.Title.ShouldBe($"{Lookout(node)} answered {ask.Id} (Allow it) at the person's word in the chat");
        handled.Detail.ShouldBe(Quote);
    }
}
