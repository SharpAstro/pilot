using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The <c>session-ask</c> card (pilot #2243): one per held ask, raised, rung, answered, dismissed and closed. The shapes are pinned in
/// memory on a clock the test moves; that a button reaches the held hook is pinned on a node over its socket.
/// </summary>
public sealed class SessionAskCardTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Row = "a1b2c3d4";
    private const string Session = Row + "-0000-4000-8000-000000000000";
    private const string LongCommand = "rm -rf $X; echo a-very-long-command-that-is-not-cut-anywhere-in-the-card-because-allow-runs-all-of-it-0123456789";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(150);

    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 31, 9, 0, 0, TimeSpan.Zero));
    private readonly NodeState _state;
    private readonly SessionAsks _asks;
    private readonly SessionAskCards _cards;
    private readonly List<CommandRequest> _run = [];

    public SessionAskCardTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _asks = new SessionAsks(new HookBook(), _time);
        _cards = new SessionAskCards(_state, _asks, _time);
        _asks.Changed += _cards.Changed;
        _state.PutSession(Sessions(Row, SessionRole.Worker));
    }

    private static SessionRow Sessions(string id, SessionRole role, string? flight = "TIA1", string? leg = "parser") => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = "du1-tia1-" + role.ToString().ToLowerInvariant(), Kind = SessionKind.Background,
        Cwd = "/work", Role = role, Flight = flight, Leg = leg, ContextTokens = 0, ContextWindow = 1, State = SessionState.Waiting, SpendWeighted = 0,
        StartedAt = DateTimeOffset.UnixEpoch, WaitingSince = DateTimeOffset.UnixEpoch, WaitingFor = "permission prompt",
    };

    private static JsonElement Hook(string session, string tool, string input)
    {
        using var read = JsonDocument.Parse($$"""{"session_id":"{{session}}","hook_event_name":"PermissionRequest","tool_name":"{{tool}}","tool_input":{{input}}}""");
        return read.RootElement.Clone();
    }

    private static JsonElement Bash(string session = Session) => Hook(session, "Bash", JsonSerializer.Serialize(new { command = LongCommand }));

    private static JsonElement Question(bool several = false, bool multi = false) => Hook(Session, "AskUserQuestion", JsonSerializer.Serialize(new
    {
        questions = Enumerable.Range(0, several ? 2 : 1).Select(n => new
        {
            question = n == 0 ? "Which way?" : "How far?", header = "h", multiSelect = multi,
            options = new[] { new { label = "Left", description = "Turns left" }, new { label = "Right", description = "Turns right" } },
        }),
    }));

    private CardRow Card() => _state.Cards(openOnly: true).Where(c => c.Kind == CardKinds.SessionAsk).ShouldHaveSingleItem();

    private static string Behaviour(string? body) =>
        JsonNode.Parse(body.ShouldNotBeNull()).ShouldNotBeNull()["hookSpecificOutput"].ShouldNotBeNull()["decision"].ShouldNotBeNull()["behavior"].ShouldNotBeNull().GetValue<string>();

    [Fact]
    public async Task APermissionPromptStandsInForYouWithTheWholeCallAndRingsOnlyOnceItHasOutlastedTheLimit()
    {
        var held = _asks.HoldAsync(Bash(), Ct);
        var card = Card();
        card.Kind.ShouldBe(CardKinds.SessionAsk);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Subject.ShouldBe(SessionAskCards.Subject(Row, _asks.Pending()[0].Id));
        card.Title.ShouldStartWith("du1-tia1-worker (TIA1/parser) asks leave to ");
        card.Detail.ShouldNotBeNull().ShouldContain(LongCommand);
        card.Detail.ShouldContain("flight TIA1, leg parser");
        card.Detail.ShouldContain("ends by itself at " + TimeZoneInfo.ConvertTime(_time.GetUtcNow() + TimeSpan.FromMinutes(2), _time.LocalTimeZone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        card.Choices.Select(c => c.Label).ShouldBe(["Allow once", "Deny it"]);
        card.Link.ShouldBeNull();
        PhonePush.Pushes(card.Kind, card.Bin, stillOpen: true).ShouldBeFalse();

        _time.Advance(Patience - TimeSpan.FromSeconds(1));
        _cards.Look(_time.GetUtcNow(), Patience);
        Card().Bin.ShouldBe(CardBin.ForYou);

        _time.Advance(TimeSpan.FromSeconds(1));
        _cards.Look(_time.GetUtcNow(), Patience);
        var rung = Card();
        rung.Bin.ShouldBe(CardBin.Ring);
        rung.Id.ShouldBe(card.Id);
        rung.Detail.ShouldNotBeNull().ShouldContain("outlasted");
        PhonePush.Pushes(rung.Kind, rung.Bin, stillOpen: true).ShouldBeTrue();

        _asks.Stop();
        await held;
    }

    [Fact]
    public async Task AQuestionRingsAtOnceWithAButtonPerOptionAndOneForOwnWords()
    {
        var held = _asks.HoldAsync(Question(), Ct);

        var card = Card();

        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldBe("du1-tia1-worker (TIA1/parser) asks you: Which way?");
        card.Choices.Select(c => c.Label).ShouldBe(["Left", "Right", SessionAskCards.OwnWordsLabel, Watchtower.DeclineLabel]);
        card.Choices[2].AsksFor.ShouldNotBeNull();
        card.Questions.ShouldBeNull();
        _asks.Stop();
        await held;
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task SeveralQuestionsOrSeveralAnswersAreListsAsAReviewersDesignCardHas(bool several, bool multi)
    {
        var held = _asks.HoldAsync(Question(several, multi), Ct);

        var card = Card();

        card.Questions.ShouldNotBeNull().Length.ShouldBe(several ? 2 : 1);
        card.QuestionsAction.ShouldNotBeNull();
        card.Choices.Select(c => c.Label).ShouldBe([SessionAskCards.OwnWordsLabel, Watchtower.DeclineLabel]);
        _asks.Stop();
        await held;
    }

    [Fact]
    public void OwnWordsAreReadByQuestionByTagAndByLabel()
    {
        AskQuestion[] one = [new("Which way?", null, false, [new("Left", null), new("Right", null)])];
        SessionAskCards.AnswersFrom(one, "B")["Which way?"].ShouldBe("Right");
        SessionAskCards.AnswersFrom(one, "left")["Which way?"].ShouldBe("Left");
        SessionAskCards.AnswersFrom(one, "neither, go back")["Which way?"].ShouldBe("neither, go back");

        AskQuestion[] two = [one[0], new("How far?", null, true, [new("One", null), new("Two", null)])];
        SessionAskCards.AnswersFrom(two, "1A 2A 2B").ShouldBe(new Dictionary<string, string> { ["Which way?"] = "Left", ["How far?"] = "One, Two" });
        SessionAskCards.AnswersFrom(two, "Which way? => Right\nHow far? => not at all")
            .ShouldBe(new Dictionary<string, string> { ["Which way?"] = "Right", ["How far?"] = "not at all" });
        SessionAskCards.AnswersFrom(two, "1A").Keys.ShouldBe(["Which way?"]);
    }

    [Theory]
    [InlineData("hook")]
    [InlineData("gone")]
    public async Task TheCardClosesAsEndedByItselfWhenTheSessionWentOn(string how)
    {
        var held = _asks.HoldAsync(Bash(), Ct);
        var id = Card().Id;

        if (how == "hook")
        {
            _asks.Heard(Session, "Stop");
        }
        else
        {
            _time.Advance(SessionAsks.Settles);
            _asks.Looked(_time.GetUtcNow(), []);
            _asks.Looked(_time.GetUtcNow(), []);
        }
        await held;

        var card = _state.Cards().Single(c => c.Id == id);
        card.State.ShouldBe(CardState.Closed);
        card.Outcome.ShouldNotBeNull().ShouldStartWith("ended by itself at ");
        card.Outcome.ShouldEndWith(", the session went on");
    }

    [Theory]
    [InlineData("closed")]
    [InlineData("bound")]
    [InlineData("stopping")]
    public async Task TheCardStaysWhenTheHookGoesAndRingsOnlyOnceThePromptSeenStillStandingHasOutlastedThePatience(string how)
    {
        using var closed = new CancellationTokenSource();
        var asked = _time.GetUtcNow();
        var held = _asks.HoldAsync(Bash(), closed.Token);
        var id = Card().Id;

        if (how == "closed")
        {
            await closed.CancelAsync();
        }
        else if (how == "bound")
        {
            _time.Advance(SessionAsks.Bound);
        }
        else
        {
            _asks.Stop();
        }
        await held;
        _cards.Look(_time.GetUtcNow(), Patience);
        Card().Id.ShouldBe(id);

        _time.Advance(SessionAsks.Settles);
        _asks.Looked(_time.GetUtcNow(), [new ClaudeAgentRow(Row, Session, 4, "/work", "background", "w", "waiting", "working", null, null)]);

        var card = Card();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Detail.ShouldNotBeNull().ShouldContain("ended without a decision");
        card.Detail.ShouldContain(LongCommand);
        if (how != "bound")
        {
            card.Detail.ShouldContain("ends by itself at ");
            _time.Advance(asked + Patience - TimeSpan.FromSeconds(1) - _time.GetUtcNow());
            _cards.Look(_time.GetUtcNow(), Patience);
            Card().Bin.ShouldBe(CardBin.ForYou);
            _time.Advance(TimeSpan.FromSeconds(1));
        }
        _cards.Look(_time.GetUtcNow(), Patience);

        var rung = Card();
        (rung.Id, rung.Bin).ShouldBe((id, CardBin.Ring));
        rung.Detail.ShouldNotBeNull().ShouldContain("ended without a decision");
        rung.Detail.ShouldNotContain("ends by itself at ");
    }

    [Fact]
    public async Task ACutOffPromptThatNoLookHasSeenStandingDoesNotRing()
    {
        using var closed = new CancellationTokenSource();
        var held = _asks.HoldAsync(Bash(), closed.Token);
        await closed.CancelAsync();
        await held;

        _time.Advance(Patience);
        _cards.Look(_time.GetUtcNow(), Patience);

        Card().Bin.ShouldBe(CardBin.ForYou);
    }

    [Fact]
    public async Task AQuestionCutOffStaysRinging()
    {
        using var closed = new CancellationTokenSource();
        var held = _asks.HoldAsync(Question(), closed.Token);
        await closed.CancelAsync();
        await held;

        _time.Advance(SessionAsks.Settles);
        _asks.Looked(_time.GetUtcNow(), [new ClaudeAgentRow(Row, Session, 4, "/work", "background", "w", "waiting", "working", null, null)]);

        Card().Bin.ShouldBe(CardBin.Ring);
        Card().Detail.ShouldNotBeNull().ShouldContain("ended without a decision");
    }

    [Fact]
    public async Task ALaterPromptOfTheSameSessionClosesTheCardOfOneCutOffBefore()
    {
        using var closed = new CancellationTokenSource();
        var first = _asks.HoldAsync(Bash(), closed.Token);
        var earlier = Card().Id;
        await closed.CancelAsync();
        await first;

        // Side by side with the first: both may stand.
        var beside = _asks.HoldAsync(Bash(), Ct);
        _state.Cards(openOnly: true).Count(c => c.Kind == CardKinds.SessionAsk).ShouldBe(2);

        _time.Advance(SessionAsks.Settles);
        var next = _asks.HoldAsync(Bash(), Ct);

        var ended = _state.Cards().Single(c => c.Id == earlier);
        ended.State.ShouldBe(CardState.Closed);
        ended.Outcome.ShouldNotBeNull().ShouldEndWith(", the session went on");
        _state.Cards(openOnly: true).Count(c => c.Kind == CardKinds.SessionAsk).ShouldBe(2);
        _asks.Stop();
        await Task.WhenAll(beside, next);
    }

    [Fact]
    public void ACardWhoseAskTheNodeNoLongerHoldsIsClosedByTheLook()
    {
        var card = _state.RaiseCard(CardBin.ForYou, CardKinds.SessionAsk, SessionAskCards.Subject(Row, "gone"), "a session asks leave to run", "the call");

        _cards.Look(_time.GetUtcNow(), Patience);

        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldNotBeNull().ShouldContain("restarted");
    }

    [Fact]
    public async Task NoOtherCardSaysThatASessionWaitsOrStoppedWhileItsAskHasOne()
    {
        _state.PutLeg(new LegRow { Flight = "TIA1", Name = "parser", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Flying, Worker = "du1-tia1-worker", WorkerJob = Row, StartedAt = _time.GetUtcNow() });
        _state.PutSession(Sessions("b2c3d4e5", SessionRole.Planner, leg: null) with { WaitingSince = _time.GetUtcNow() });
        var watch = new LegWatch(_state, (command, _) => Task.FromResult(_state.Complete(command, null)), _time) { AskCards = _cards };
        _state.RaiseCard(CardBin.Ring, LegWatch.Waiting, Verbs.LegTarget("TIA1", "parser"), "the worker waits on you", "d");
        _state.RaiseCard(CardBin.ForYou, CardKinds.SessionWaiting, Verbs.SessionTarget("b2c3d4e5"), "the planner waits on you", "d");
        var first = _asks.HoldAsync(Bash(), Ct);
        var second = _asks.HoldAsync(Bash("b2c3d4e5-0000-4000-8000-000000000000"), Ct);

        _time.Advance(TimeSpan.FromHours(1));
        await watch.LookAsync(Ct);

        _state.Cards(openOnly: true).Select(c => c.Kind).Distinct().ShouldBe([CardKinds.SessionAsk]);
        _state.Cards(openOnly: true).Length.ShouldBe(2);
        _asks.Stop();
        await Task.WhenAll(first, second);
    }

    [Fact]
    public void TheTimeAnInvestigatorWaitsAtItsAskIsNotCountedAndOverlappingAsksCountOnce()
    {
        var started = _time.GetUtcNow();
        var run = new InvestigationRun { Key = "k", Target = "t", Name = "du1-investigate", StartedAt = started, Job = Row };
        CardRow Asked(int from, int? to, string row = Row) => new()
        {
            Id = "c1", Bin = CardBin.Ring, Kind = CardKinds.SessionAsk, Subject = SessionAskCards.Subject(row, "p"), Title = "t", At = started.AddMinutes(from),
            State = to is null ? CardState.Open : CardState.Closed, ClosedAt = to is { } end ? started.AddMinutes(end) : null,
        };

        Investigator.WaitedAtAsks(run, [Asked(5, 20), Asked(10, 25), Asked(30, null), Asked(0, 50, "ffffffff")], started.AddMinutes(40))
            .ShouldBe(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public void NoInvestigatorIsStartedForAnAsksRing() =>
        RingJudge.Wants(CardKinds.SessionAsk).ShouldBeFalse();

    // Over the node's socket: the card's button, a press by the person, reaches the held hook.

    private static async Task<(NodeHarness Node, SessionAsks Asks)> NodeWith(params SessionRow[] rows)
    {
        var node = await NodeHarness.StartAsync(Ct);
        foreach (var row in rows)
        {
            node.State.PutSession(row);
        }
        return (node, node.App.Services.GetRequiredService<SessionAsks>());
    }

    private static async Task<CommandResult> Press(NodeHarness node, CardRow card, params string[] args) =>
        (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Answer, Target = Verbs.CardTarget(card.Id), Args = args, Who = "gui" }, Ct)).Response.ShouldNotBeNull();

    [Fact]
    public async Task EveryRolesPromptHasOneCardWhoseButtonsReachTheHook()
    {
        var roles = new[] { SessionRole.Worker, SessionRole.Planner, SessionRole.Reviewer, SessionRole.Investigator };
        var rows = roles.Select((role, i) => Sessions($"{i}{i}{i}{i}{i}{i}{i}{i}", role)).ToArray();
        var (node, asks) = await NodeWith(rows);
        await using var _ = node;
        var held = rows.Select(r => asks.HoldAsync(Bash(r.SessionId), Ct)).ToArray();

        var cards = node.State.Cards(openOnly: true).Where(c => c.Kind == CardKinds.SessionAsk).ToArray();
        cards.Length.ShouldBe(4);
        cards.ShouldAllBe(c => c.Detail != null && c.Detail.Contains(LongCommand));

        for (var i = 0; i < rows.Length; i++)
        {
            var card = cards.Single(c => SessionAskCards.Parse(c.Subject)?.RowId == rows[i].Id);
            var allow = i % 2 == 0;
            (await Press(node, card, allow ? "Allow once" : "Deny it")).Error.ShouldBeNull();
            Behaviour(await held[i]).ShouldBe(allow ? "allow" : "deny");
            var closed = node.State.Cards().Single(c => c.Id == card.Id);
            closed.State.ShouldBe(CardState.Closed);
            closed.Outcome.ShouldBe(allow ? "Allow once" : "Deny it");
        }
        node.State.Decisions().Count(d => d.ByKind == DecisionByKinds.Person).ShouldBe(4);
    }

    [Theory]
    [InlineData(new[] { "Right" }, "Right")]
    [InlineData(new[] { SessionAskCards.OwnWordsLabel, "go", "back" }, "go back")]
    public async Task AQuestionIsAnsweredByItsCard(string[] pressed, string answer)
    {
        var (node, asks) = await NodeWith(Sessions(Row, SessionRole.Worker));
        await using var _ = node;
        var held = asks.HoldAsync(Question(), Ct);

        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.SessionAsk);
        (await Press(node, card, pressed)).Error.ShouldBeNull();

        JsonNode.Parse((await held).ShouldNotBeNull()).ShouldNotBeNull()["hookSpecificOutput"].ShouldNotBeNull()["decision"].ShouldNotBeNull()
            ["updatedInput"].ShouldNotBeNull()["answers"].ShouldNotBeNull()["Which way?"].ShouldNotBeNull().GetValue<string>().ShouldBe(answer);
    }

    [Fact]
    public async Task DismissingTheCardDeniesTheAskWithWordsThatSendTheSessionOn()
    {
        var (node, asks) = await NodeWith(Sessions(Row, SessionRole.Worker));
        await using var _ = node;
        var held = asks.HoldAsync(Bash(), Ct);
        var card = node.State.Cards(openOnly: true).Single(c => c.Kind == CardKinds.SessionAsk);

        var sent = await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Dismiss, Target = Verbs.CardTarget(card.Id), Who = "gui" }, Ct);

        sent.Response.ShouldNotBeNull().Error.ShouldBeNull();
        var body = (await held).ShouldNotBeNull();
        Behaviour(body).ShouldBe("deny");
        body.ShouldContain("go on another way");
        node.State.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe("dismissed");
    }
}
