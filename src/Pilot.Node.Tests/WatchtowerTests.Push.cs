using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Which cards the watchtower is told to push to the person's phone (#1861), in the node's real card flow: a ring the brain judges first, one that
/// opened around a start, one told before a restart, and a ring on a card that is already there. Each is marked once and never twice.
/// </summary>
public sealed partial class WatchtowerTests
{
    /// <summary>A brain whose ring verdict comes when the test gives it.</summary>
    private sealed class GatedBrain : IBrain
    {
        private readonly TaskCompletionSource<string> _verdict = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public string? Unavailable => null;

        public void Says(bool ring) => _verdict.SetResult(ring
            ? """{"ring": true, "action": "Send the leg round", "reason": "It needs the person."}"""
            : """{"ring": false, "action": "", "reason": "The node settles it."}""");

        public async Task<BrainReply> AskAsync(string kind, string request, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (kind != "ring")
            {
                throw new BrainDownException("no wording");
            }
            return new BrainReply(JsonDocument.Parse(await _verdict.Task).RootElement.Clone(), TimeSpan.Zero, TimeSpan.Zero);
        }
    }

    // What each card notice said, oldest first: the card's kind and whether it was marked.
    private (string? Kind, bool Push)[] Told() => [.. _said.Where(s => s.Verb == Verbs.Say)
        .SelectMany(s => CardNotice.TryParse(s.Args[0], out var notice) ? notice.Cards : []).Select(c => (c.Kind, c.Push))];

    private async Task UpAsync()
    {
        await _tower.LookAsync(Ct);
        Row("job00001", SessionState.Working);
    }

    private async Task LookAfterRetellAsync(string job = "job00001")
    {
        _time.Advance(TimeSpan.FromMinutes(31));
        Row(job, SessionState.Working);
        await _tower.LookAsync(Ct);
    }

    [Fact]
    public async Task ACardTheBrainStillJudgesIsToldUnmarkedAndMarkedOnceWhenItRings()
    {
        var brain = new GatedBrain();
        var judge = new RingJudge(_state, () => brain);
        _state.RingJudge = judge;
        await UpAsync();
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA9", "TIA9's parser leg failed").Bin.ShouldBe(CardBin.ForYou);

        await _tower.LookAsync(Ct);
        Told().ShouldBe([("leg-failed", false)]);

        brain.Says(ring: true);
        await judge.SettledAsync();
        await _tower.LookAsync(Ct);
        await _tower.LookAsync(Ct);
        Told().ShouldBe([("leg-failed", false), ("leg-failed", true)]);

        // Its retell still comes, and asks for no second push.
        await LookAfterRetellAsync();
        Told().ShouldBe([("leg-failed", false), ("leg-failed", true), ("leg-failed", false)]);
        // A card said three times is three says, never taken for the same one sent twice.
        _said.Select(s => s.RequestId).Distinct().Count().ShouldBe(3);
    }

    [Fact]
    public async Task ACardTheBrainJudgedQuietIsNeverMarked()
    {
        var brain = new GatedBrain();
        var judge = new RingJudge(_state, () => brain);
        _state.RingJudge = judge;
        await UpAsync();
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA9", "TIA9's parser leg failed");
        brain.Says(ring: false);
        await judge.SettledAsync();

        await _tower.LookAsync(Ct);
        await LookAfterRetellAsync();

        Told().ShouldBe([("leg-failed", false)]);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("store")]
    public async Task AForYouCardOfAKindThatPushesWhenItRingsIsNotMarked(string kind)
    {
        await UpAsync();
        _state.RaiseCard(CardBin.ForYou, kind, "node", "pilot 2.0.2 is out");

        await _tower.LookAsync(Ct);
        await LookAfterRetellAsync();

        Told().ShouldBe([(kind, false)]);
    }

    [Fact]
    public async Task AQuestionsForYouCardIsMarked()
    {
        await UpAsync();
        _state.RaiseCard(CardBin.ForYou, "session-waiting", "node", "A session asks which one");

        await _tower.LookAsync(Ct);

        Told().ShouldBe([("session-waiting", true)]);
    }

    [Fact]
    public async Task FailuresRaisedWithNoWatchtowerRunningAreEachMarkedOnceInTheBriefOrAfterTheStart()
    {
        // A card that is not to be pushed does not take the room of one that is.
        var quiet = _state.RaiseCard(CardBin.Ring, "overlap", "flight/TIA9", "TIA9 overlaps another flight");
        var failures = Enumerable.Range(1, 8).Select(i => _state.RaiseCard(CardBin.Ring, "leg-failed", $"flight/TIA{i}", $"TIA{i}'s parser leg failed").Id).ToArray();
        await UpAsync();
        var brief = _workers.Started.Single().Brief;
        brief.ShouldNotContain($"- {quiet.Id} [ring, push]");
        var inBrief = failures.Where(id => brief.Contains($"- {id} [ring, push]", StringComparison.Ordinal)).ToArray();
        inBrief.Length.ShouldBe(6);

        await _tower.LookAsync(Ct);
        await _tower.LookAsync(Ct);

        CardNotice.TryParse(_said.Single().Args[0], out var notice).ShouldBeTrue();
        notice.Cards.ShouldAllBe(c => c.Push);
        notice.Cards.Select(c => c.Id).Concat(inBrief).ShouldBe(failures, ignoreOrder: true);
    }

    [Fact]
    public async Task AStartThatFailsLeavesThePushDueForTheNextBrief()
    {
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA9", "TIA9's parser leg failed");
        _workers.Fail = new FlightException("no claude");
        await _tower.LookAsync(Ct);
        _workers.Fail = null;
        _time.Advance(TimeSpan.FromMinutes(11));

        await _tower.LookAsync(Ct);

        _workers.Started[^1].Brief.ShouldContain("[ring, push] about flight/TIA9: TIA9's parser leg failed");
    }

    [Fact]
    public async Task ASettleFirstRingToldBeforeARestartIsMarkedOnceAtItsRetellAfterIt()
    {
        await UpAsync();
        _state.RaiseCard(CardBin.Ring, "overlap", "flight/TIA9", "TIA9 overlaps another flight");
        await _tower.LookAsync(Ct);
        Told().ShouldBe([("overlap", false)]);

        _time.Advance(TimeSpan.FromMinutes(5));
        (await _tower.RestartAsync("test", Ct)).ShouldBeNull();
        Row("job00001", SessionState.Ended);
        Row("job00002", SessionState.Working);
        await _tower.LookAsync(Ct);
        Told().Length.ShouldBe(1, "its brief lists it, and it may still settle it");

        await LookAfterRetellAsync("job00002");
        await LookAfterRetellAsync("job00002");
        Told().ShouldBe([("overlap", false), ("overlap", true)]);
    }

    [Fact]
    public async Task APushedCardIsNotMarkedAgainByARestartedNodeOrAFreshWatchtower()
    {
        await UpAsync();
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA9", "TIA9's parser leg failed");
        await _tower.LookAsync(Ct);
        Told().ShouldBe([("leg-failed", true)]);

        var restarted = Restarted();
        await restarted.LookAsync(Ct);
        (await restarted.RestartAsync("test", Ct)).ShouldBeNull();
        Row("job00001", SessionState.Ended);
        Row("job00002", SessionState.Working);
        await restarted.LookAsync(Ct);

        Told().Count(c => c.Push).ShouldBe(1);
    }

    [Fact]
    public async Task ASayThatFailsLeavesThePushDue()
    {
        await UpAsync();
        _state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA9", "TIA9's parser leg failed");
        _refuseSays = true;
        await _tower.LookAsync(Ct);

        _refuseSays = false;
        _said.Clear();
        _time.Advance(TimeSpan.FromMinutes(11));
        Row("job00001", SessionState.Working);
        await _tower.LookAsync(Ct);

        Told().ShouldBe([("leg-failed", true)]);
    }

    [Fact]
    public async Task TheWatchtowersOwnAskIsNeverSaidToItNotEvenWhenItRings()
    {
        await UpAsync();
        var ask = _state.RaiseCard(CardBin.ForYou, Watchtower.AskKind, Watchtower.AskSubject("p1"), "The watchtower asks leave to run a command");
        await _tower.LookAsync(Ct);
        _state.UpdateCard(ask.Id, ask.Title, "It has waited", ask.Choices, null, bin: CardBin.Ring);
        await LookAfterRetellAsync();

        Told().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARingSomebodyElseRaisedIsSaidMarkedOnceAndItsOwnIsNot()
    {
        await UpAsync();
        var others = _state.RaiseCard(CardBin.Ring, Watchtower.RaisedKind, "flight/TIA9", "Which base?", "(from se1-tia9-parser)");
        var own = _state.RaiseCard(CardBin.Ring, Watchtower.RaisedKind, "node", "Pick a base");
        _tower.TakePush(own.Id).ShouldBeTrue();
        _tower.TakePush(own.Id).ShouldBeFalse("a card is pushed once");

        await _tower.LookAsync(Ct);
        await LookAfterRetellAsync();

        CardNotice.TryParse(_said.Single().Args[0], out var notice).ShouldBeTrue();
        notice.Cards.Select(c => (c.Id, c.Push)).ShouldBe([(others.Id, true)]);
    }

    [Fact]
    public async Task ACardThatIsShownOnThisMachineOnlyIsNotPushedWhoeverRangIt()
    {
        await UpAsync();
        var card = _state.RaiseCard(CardBin.Ring, CardKinds.PairAsked, Verbs.NodeTarget, "Code 123 456: SE1 asks to pair with this node", thisMachineOnly: true);

        _tower.TakePush(card.Id).ShouldBeFalse();
        _tower.NoteRung(card.Id);
        await _tower.LookAsync(Ct);

        Told().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACardRungWhereItIsBySomebodyElseIsSaidMarkedWhateverItsKind()
    {
        await UpAsync();
        var card = _state.RaiseCard(CardBin.Ring, "overlap", "flight/TIA9", "TIA9 overlaps another flight");
        await _tower.LookAsync(Ct);

        _tower.NoteRung(card.Id);
        await _tower.LookAsync(Ct);
        await _tower.LookAsync(Ct);

        Told().ShouldBe([("overlap", false), ("overlap", true)]);
    }

    [Fact]
    public async Task ARingAnInvestigatorHoldsIsNotTakenAndIsMarkedIfItComesToRing()
    {
        var models = new RoleModels(NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull());
        var investigator = new Investigator(_state, new FakeWorkers(), models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DU1", DefaultFolder = "C:/watchtower", Pilot = "pilot", RepoOf = _ => null,
        };
        await UpAsync();
        _state.Investigations = investigator;
        var card = _state.RaiseCard(CardBin.Ring, Watchtower.RaisedKind, "node", "Pick a base");
        await investigator.SettledAsync();
        card.Bin.ShouldBe(CardBin.Handled);

        _tower.TakePush(card.Id).ShouldBeFalse();
        await _tower.LookAsync(Ct);
        Told().ShouldBeEmpty();

        _state.UpdateCard(card.Id, card.Title, "Your word is needed.", card.Choices, null, bin: CardBin.Ring);
        await _tower.LookAsync(Ct);
        Told().ShouldBe([(Watchtower.RaisedKind, true)]);
    }

    [Fact]
    public async Task TheAnswerToARingOnAnExistingCardTellsTheWatchtowerToPushItOnceAndNobodyElse()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var tower = node.App.Services.GetRequiredService<Watchtower>();
        var card = node.State.RaiseCard(CardBin.Ring, "overlap", "node", "Two flights overlap");
        async Task<string?> RingAsync(string who, string words) =>
            (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Raise, Target = Verbs.CardTarget(card.Id), Args = ["ring", words], Who = who }, Ct)).Response.ShouldNotBeNull().Way;

        (await RingAsync("du1-tia9-parser", "It blocks my leg")).ShouldBeNull();
        (await RingAsync(tower.Name, "Press Connect")).ShouldBe($"Push card {card.Id} to the person's phone now: its title and what they decide.");
        (await RingAsync(tower.Name, "Press Connect, please")).ShouldBeNull("it was pushed already");
    }

    [Fact]
    public async Task TheAnswerToANewRingTheBrainStillJudgesSaysNotToPushYetAndAnotherSessionsRingSaysNothing()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var tower = node.App.Services.GetRequiredService<Watchtower>();
        async Task<string?> RaiseAsync(string who, string subject) =>
            (await node.Client.SendAsync(new CommandRequest { Verb = Verbs.Raise, Target = subject, Args = ["ring", "Pick a base"], Who = who }, Ct)).Response.ShouldNotBeNull().Way;

        (await RaiseAsync("cli", "node")).ShouldBeNull();

        var brain = new GatedBrain();
        var judge = new RingJudge(node.State, () => brain);
        node.State.RingJudge = judge;
        var way = (await RaiseAsync(tower.Name, "flight/TIA9")).ShouldNotBeNull();
        way.ShouldContain("does not ring yet, so do not push it");

        brain.Says(ring: true);
        await judge.SettledAsync();
        var card = node.State.Cards(openOnly: true).Single(c => c.Subject == "flight/TIA9");
        card.Bin.ShouldBe(CardBin.Ring);
        tower.Untold().ShouldContain(c => c.Id == card.Id);
    }
}
