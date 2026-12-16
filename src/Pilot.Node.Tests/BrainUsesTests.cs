using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL855's brain-uses leg: the node asks its brain (the watchtower's stream) for a summary, for a verdict before a card rings and for the
/// card's plain wording, each against a fake brain, so no test starts claude. With the brain down, the old path runs and nothing blocks.
/// </summary>
public sealed class BrainUsesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A brain that answers each kind of request from a table, or is down.</summary>
    private sealed class FakeBrain(Dictionary<string, string>? answers = null, string? down = null, string? unavailable = null) : IBrain
    {
        public List<(string Kind, string Request)> Asked { get; } = [];

        public string? Unavailable => unavailable;

        public Task<BrainReply> AskAsync(string kind, string request, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Asked.Add((kind, request));
            if (down is not null)
            {
                throw new BrainDownException(down);
            }
            if (answers is null || !answers.TryGetValue(kind, out var json))
            {
                throw new BrainDownException($"no answer for {kind}");
            }
            return Task.FromResult(new BrainReply(JsonDocument.Parse(json).RootElement.Clone(), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(1)));
        }
    }

    private sealed class FixedSummary(string text) : ISummaryModel
    {
        public int Calls { get; private set; }

        public Task<SummaryAnswer> AskAsync(string prompt, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new SummaryAnswer(text, 10, null));
        }
    }

    private static (NodeState State, FakeBrain Brain) Judged(Dictionary<string, string>? answers = null, string? down = null, bool noBrain = false, string? unavailable = null)
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var brain = new FakeBrain(answers, down, unavailable);
        state.RingJudge = new RingJudge(state, () => noBrain ? null : brain);
        return (state, brain);
    }

    private static async Task<CardRow> RaiseAndSettle(NodeState state)
    {
        var raised = state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA1/parser", "TIA1/parser stopped: the check fails", "the build fails in Parser.cs",
            [new CardChoice { Label = "Send it round", Verb = Verbs.GoAround, Target = "flight/TIA1/parser" }]);
        // Filed in For you first, silently, while the brain is asked.
        raised.Bin.ShouldBe(CardBin.ForYou);
        await state.RingJudge.ShouldNotBeNull().SettledAsync();
        return state.Cards(openOnly: true).Single(c => c.Id == raised.Id);
    }

    [Fact]
    public async Task ASummaryIsTheBrainsAnswerAndNoOldCallRuns()
    {
        var brain = new FakeBrain(new() { ["summary"] = """{"summary": "## Needs you\nNothing."}""" });
        var old = new FixedSummary("old");

        var answer = await new BrainSummaryModel(brain, old).AskAsync("Summarise.", Ct);

        answer.Text.ShouldBe("## Needs you\nNothing.");
        old.Calls.ShouldBe(0);
        brain.Asked.ShouldHaveSingleItem().Kind.ShouldBe("summary");
    }

    [Theory]
    [InlineData(null, "the brain is not running")]
    [InlineData("""{"other": 1}""", null)]
    public async Task ASummaryFallsBackToTheOldCallWhenTheBrainIsDownOrSaysNothingUsable(string? json, string? down)
    {
        var brain = new FakeBrain(json is null ? null : new() { ["summary"] = json }, down);
        var old = new FixedSummary("from the old call");

        var answer = await new BrainSummaryModel(brain, old).AskAsync("Summarise.", Ct);

        answer.Text.ShouldBe("from the old call");
        old.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task AQuietVerdictLeavesACardThatRangMeanwhileRinging()
    {
        // The watchtower's press of the card was refused while the brain was still judging it: the refusal rang it, and the verdict
        // about the card as raised does not file it back in For you.
        var (state, _) = Judged(new() { ["ring"] = """{"ring": false, "action": "", "reason": "The watchtower can press it."}""" });
        var card = state.RaiseCard(CardBin.ForYou, "review-changes", "flight/COD70", "COD70's review found things to fix", "the rule applies to tmap too",
            [new CardChoice { Label = "Fix the review's findings", Verb = Verbs.GoAround, Target = "flight/COD70/review-notes-2" }]);
        state.UpdateCard(card.Id, Watchtower.RefusedPrefix + card.Title, "What to do: press it yourself.", card.Choices, null, bin: CardBin.Ring);

        await state.RingJudge.ShouldNotBeNull().JudgeAsync(card, Ct);

        var now = state.Cards(openOnly: true).Single(c => c.Id == card.Id);
        now.Bin.ShouldBe(CardBin.Ring);
        now.Detail.ShouldNotBeNull().ShouldNotStartWith(RingJudge.QuietPrefix);
    }

    [Fact]
    public async Task ARingVerdictAndItsWordingLeaveACardThatRangMeanwhileAsTheRefusalWordedIt()
    {
        // The other half: the brain says ring, and words it, after a refused press already rang the card with its own lead and title.
        var (state, _) = Judged(new()
        {
            ["ring"] = """{"ring": true, "action": "Send the leg round", "reason": "It needs the person."}""",
            ["wording"] = """{"title": "COD70 needs a fix", "summary": "The review found a problem. Send the leg round."}""",
        });
        var card = state.RaiseCard(CardBin.ForYou, "review-changes", "flight/COD70", "COD70's review found things to fix", "the rule applies to tmap too",
            [new CardChoice { Label = "Fix the review's findings", Verb = Verbs.GoAround, Target = "flight/COD70/review-notes-2" }]);
        const string Refused = "What to do: press \"Fix the review's findings\" yourself.\n\nthe rule applies to tmap too";
        state.UpdateCard(card.Id, Watchtower.RefusedPrefix + card.Title, Refused, card.Choices, null, bin: CardBin.Ring);

        await state.RingJudge.ShouldNotBeNull().JudgeAsync(card, Ct);

        var now = state.Cards(openOnly: true).Single(c => c.Id == card.Id);
        (now.Bin, now.Title, now.Detail).ShouldBe((CardBin.Ring, Watchtower.RefusedPrefix + "COD70's review found things to fix", Refused));
    }

    [Fact]
    public async Task ACardTheBrainJudgesQuietStaysInForYouWithItsReason()
    {
        var (state, brain) = Judged(new() { ["ring"] = """{"ring": false, "action": "", "reason": "The node sends a fresh worker by itself."}""" });

        var card = await RaiseAndSettle(state);

        card.Bin.ShouldBe(CardBin.ForYou);
        card.Detail.ShouldNotBeNull().ShouldStartWith(RingJudge.QuietPrefix + "The node sends a fresh worker by itself.");
        brain.Asked.Select(a => a.Kind).ShouldBe(["ring"]);
    }

    [Fact]
    public async Task ACardTheBrainSaysMustRingRingsWithItsOneActionAndIsReworded()
    {
        var (state, brain) = Judged(new()
        {
            ["ring"] = """{"ring": true, "action": "Decide whether the parser keeps the old flag.", "reason": "Only the person can choose."}""",
            ["wording"] = """{"title": "TIA1's parser needs your choice on the old flag", "summary": "The parser change works both ways. Pick which one ships."}""",
        });

        var card = await RaiseAndSettle(state);

        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldStartWith("What to do: Decide whether the parser keeps the old flag.");
        card.Title.ShouldBe("TIA1's parser needs your choice on the old flag");
        brain.Asked.Select(a => a.Kind).ShouldBe(["ring", "wording"]);
    }

    /// <summary>
    /// A design card's title and summary are the reviewer's question and the recommended option: the brain's rewording (up to 600
    /// characters, "what happened") would replace them, so the card rings with the brain's one action in its detail and keeps its words.
    /// </summary>
    [Fact]
    public async Task ADesignCardRingsWithItsQuestionAndIsNotReworded()
    {
        var (state, brain) = Judged(new()
        {
            ["ring"] = """{"ring": true, "action": "Pick an option.", "reason": "Only the person can choose."}""",
            ["wording"] = """{"title": "Something else entirely", "summary": "The brain's own words."}""",
        });
        var raised = state.RaiseCard(CardBin.Ring, PrReviews.DesignKind, "pr/acme/widget#7", "acme/widget#7: the review asks a question of design: should this be a service?", "detail",
            [new CardChoice { Label = "Keep a library", Verb = Verbs.FixPr, Target = "pr/acme/widget#7", Args = ["Keep a library"] }], summary: "should this be a service? Recommended: Keep a library.");

        await state.RingJudge.ShouldNotBeNull().SettledAsync();

        var card = state.Cards(openOnly: true).Single(c => c.Id == raised.Id);
        card.Bin.ShouldBe(CardBin.Ring);
        card.Detail.ShouldNotBeNull().ShouldStartWith("What to do: Pick an option.");
        card.Title.ShouldBe("acme/widget#7: the review asks a question of design: should this be a service?");
        card.Summary.ShouldBe("should this be a service? Recommended: Keep a library.");
        brain.Asked.Select(a => a.Kind).ShouldBe(["ring"]);
    }

    /// <summary>
    /// #853 with PIL855: the brain rewords a ringing card's title, the person dismisses it, and the next look raises it again with its
    /// first title. The dismissal is remembered by the key fixed at raise time, so the card stays dismissed and is not judged again.
    /// </summary>
    [Fact]
    public async Task ADismissalOfAWordedCardIsRememberedWhenTheSameCauseIsRaisedAgain()
    {
        var (state, brain) = Judged(new()
        {
            ["ring"] = """{"ring": true, "action": "Decide.", "reason": "Only the person can."}""",
            ["wording"] = """{"title": "TIA1's parser needs your choice", "summary": "Pick one."}""",
        });
        var card = await RaiseAndSettle(state);
        card.Title.ShouldBe("TIA1's parser needs your choice");
        state.CloseCard(card.Id, "dismissed: not now", "gui").ShouldBeTrue();

        var again = state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA1/parser", "TIA1/parser stopped: the check fails", "the build fails in Parser.cs");
        await state.RingJudge.ShouldNotBeNull().SettledAsync();

        again.Id.ShouldBe(card.Id);
        state.Cards(openOnly: true).ShouldBeEmpty();
        brain.Asked.Select(a => a.Kind).ShouldBe(["ring", "wording"]);
    }

    [Fact]
    public async Task ABrainThatFailsWhenAskedLeavesTheCardRingingWithItsOwnWords()
    {
        var (state, _) = Judged(down: "it did not answer in time");

        var card = await RaiseAndSettle(state);

        card.Bin.ShouldBe(CardBin.Ring);
        card.Title.ShouldBe("TIA1/parser stopped: the check fails");
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "it is waiting on the person")]
    public void WithNoBrainOrOneThatCannotBeAskedNowTheCardRingsAtOnceWithNoMomentInForYou(bool noBrain, string? unavailable)
    {
        var (state, brain) = Judged(noBrain: noBrain, unavailable: unavailable);

        var card = state.RaiseCard(CardBin.Ring, "leg-failed", "flight/TIA1/parser", "TIA1/parser stopped: the check fails");

        card.Bin.ShouldBe(CardBin.Ring);
        brain.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnreadableVerdictRingsTheCard()
    {
        var (state, _) = Judged(new() { ["ring"] = """{"verdict": "maybe"}""" });

        var card = await RaiseAndSettle(state);

        card.Bin.ShouldBe(CardBin.Ring);
    }

    [Fact]
    public void TheBrainsOwnCardsAreNeverJudgedByIt()
    {
        RingJudge.Wants(Watchtower.AskKind).ShouldBeFalse();
        RingJudge.Wants(Watchtower.Down).ShouldBeFalse();
        RingJudge.Wants(Watchtower.RefusedKind).ShouldBeFalse("a refusal the brain judged quiet is how COD70 waited seven hours");
        RingJudge.Wants("leg-failed").ShouldBeTrue();
    }

    /// <summary>A card whose choice is the person's alone (a merge, a landing) rings at once: a wrong verdict could only hold it back.</summary>
    [Fact]
    public void ACardWhoseChoiceIsThePersonsAloneRingsAtOnceWithNoVerdict()
    {
        var (state, brain) = Judged(new() { ["ring"] = """{"ring": false, "action": "", "reason": "It settles."}""" });

        var merge = state.RaiseCard(CardBin.Ring, LegCommander.PrReady, "flight/TIA1", "TIA1 is ready to merge", null,
            [new CardChoice { Label = "Merge", Verb = Verbs.Merge, Target = "flight/TIA1" }]);
        var land = state.RaiseCard(CardBin.Ring, "not-landed", "flight/TIA2", "TIA2 merged but did not land", null,
            [new CardChoice { Label = "Land it", Verb = Verbs.Land, Target = "flight/TIA2" }]);

        merge.Bin.ShouldBe(CardBin.Ring);
        land.Bin.ShouldBe(CardBin.Ring);
        brain.Asked.ShouldBeEmpty();
        RingJudge.Wants(LegCommander.PrReady).ShouldBeFalse();
    }

    [Theory]
    [InlineData("thinking... NODE-ANSWER r1 {\"ring\": true}", "r1", true)]
    [InlineData("NODE-ANSWER r1 {\"ring\": tr", "r1", false)]
    [InlineData("NODE-ANSWER r2 {\"ring\": true}", "r1", false)]
    [InlineData("NODE-ANSWER n12 {\"ring\": true}", "n1", false)]
    [InlineData("NODE-ANWER n6 {\"summary\": \"## Needs you\\n- Decide\"}", "n6", true)]
    public void TheAnswerIsReadOnlyOnceItsJsonIsWholeAndItsIdMatches(string text, string id, bool read)
    {
        BrainClient.Extract(text, id).HasValue.ShouldBe(read);
    }

    /// <summary>
    /// The watchtower once wrote <c>NODE-ANWER</c>: the node missed its answer, and the line, raw JSON with its <c>\n</c> showing, went to
    /// the person's chat. A misspelt marker is still the node's answer and is kept out of the chat.
    /// </summary>
    [Theory]
    [InlineData("NODE-ANWER n6 {\"summary\": \"x\"}", "")]
    [InlineData("It is merged. NODE-ANSWR n2 {}", "It is merged.")]
    [InlineData("The node runs on DE1.", "The node runs on DE1.")]
    public void AMisspeltMarkerIsStillTheNodesAnswerAndStaysOutOfTheChat(string text, string person)
    {
        BrainClient.IsAnswer(text).ShouldBe(person != text);
        BrainClient.ForPerson(text).ShouldBe(person);
    }
}
