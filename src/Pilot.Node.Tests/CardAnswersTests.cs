using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A design card carries its questions as data and one answer answers all of them (#953): the composer (<see cref="CardAnswers"/>) turns a
/// pick or own words per question into the words the node takes, and the node records and posts them whole. Runs on <c>FakeRepoGit</c>.
/// </summary>
public sealed class CardAnswersTests : PrFixTestsBase
{
    private const string One = "README.md:1 design: should this be a service at all? Option*: keep it a library => no new process Option: make it a service => one more card kind";

    private const string Two = "README.md:2 design: is a leg done when its check passes? Option*: mark it done => the review comes after Option: wait for the review too => slower";

    private const string PrId = "acme/widget#7";

    private CardRow DesignCard() => _state.Cards(openOnly: true).Single(c => c.Kind == PrReviews.DesignKind);

    private async Task<CommandResult> Send(string words) => await Run(Verbs.FixPr, PrId, "controller", words);

    private string PostedOnThePr() => _github.IssueComments.ShouldHaveSingleItem().Body;

    private string Recorded() => _state.Decisions(kind: DecisionKinds.Design).ShouldHaveSingleItem().Choice;

    [Fact]
    public async Task OneQuestionIsOnTheRowWithItsOptionsRecommendedFirstAndTheActionsWords()
    {
        await Review(PrId, "changes", One);

        var card = DesignCard();
        var question = card.Questions.ShouldNotBeNull().ShouldHaveSingleItem();
        question.Text.ShouldBe("should this be a service at all?");
        question.Options.Select(o => (o.Tag, o.Label, o.Recommended)).ShouldBe([("A", "keep it a library", true), ("B", "make it a service", false)]);
        question.Options[0].Explanation.ShouldBe("No new process.");
        question.Options[0].Answer.ShouldBe("keep it a library (no new process)");
        card.QuestionsAction.ShouldBe("Post this answer on the PR");
        // The summary is the question; the options are not said again (#797 rule 5).
        card.Summary.ShouldNotBeNull().ShouldNotContain("keep it a library");
    }

    [Fact]
    public async Task OnePickIsTakenAndRecordedAndPostedWhole()
    {
        await Review(PrId, "changes", One);
        var words = CardAnswers.Compose(DesignCard().Questions.ShouldNotBeNull(), [CardPick.Option("B")]).ShouldNotBeNull();

        (await Send(words)).Error.ShouldBeNull();

        Recorded().ShouldContain("make it a service (one more card kind)");
        PostedOnThePr().ShouldContain("make it a service (one more card kind)");
    }

    [Fact]
    public async Task TwoPicksAreOneAnswerThatAnswersBothQuestions()
    {
        await Review(PrId, "changes", One, Two);
        var card = DesignCard();
        card.Questions.ShouldNotBeNull().Length.ShouldBe(2);
        card.Questions[1].Options[0].Tag.ShouldBe("2A");
        var words = CardAnswers.Compose(card.Questions, [CardPick.Option("1B"), CardPick.Option("2A")]).ShouldNotBeNull();

        (await Send(words)).Error.ShouldBeNull();

        foreach (var text in new[] { Recorded(), PostedOnThePr() })
        {
            text.ShouldContain("make it a service (one more card kind)");
            text.ShouldContain("mark it done (the review comes after)");
        }
    }

    [Fact]
    public async Task OnePickWithOwnWordsOnTheOtherAreBothReadBack()
    {
        await Review(PrId, "changes", One, Two);
        var words = CardAnswers.Compose(DesignCard().Questions.ShouldNotBeNull(), [CardPick.Option("1A"), CardPick.Own("only when the check and the review agree")]).ShouldNotBeNull();

        (await Send(words)).Error.ShouldBeNull();

        foreach (var text in new[] { Recorded(), PostedOnThePr() })
        {
            text.ShouldContain("keep it a library (no new process)");
            text.ShouldContain("only when the check and the review agree");
        }
    }

    [Fact]
    public async Task OwnWordsThatLookLikeATagAreTheAnswerNotAnOption()
    {
        await Review(PrId, "changes", One);
        var words = CardAnswers.Compose(DesignCard().Questions.ShouldNotBeNull(), [CardPick.Own("B")]).ShouldNotBeNull();

        (await Send(words)).Error.ShouldBeNull();

        Recorded().ShouldContain("B");
        Recorded().ShouldNotContain("make it a service");
        PostedOnThePr().ShouldContain("**Choice:** should this be a service at all? => B");
    }

    [Fact]
    public void AQuestionLeftOpenGivesNoAnswer()
    {
        CardQuestion[] questions = [new() { Text = "q1?", Options = [new() { Tag = "1A", Label = "a", Answer = "q1? => a" }] }, new() { Text = "q2?" }];

        CardAnswers.Compose(questions, [CardPick.Option("1A"), null]).ShouldBeNull();
        CardAnswers.Compose(questions, [CardPick.Option("1A"), CardPick.Own("  ")]).ShouldBeNull();
        CardAnswers.Compose(questions, [CardPick.Option("1C"), CardPick.Own("b")]).ShouldBeNull();
        CardAnswers.Compose(questions, [CardPick.Option("1A")]).ShouldBeNull();
        CardAnswers.Compose([], []).ShouldBeNull();
        CardAnswers.Compose(questions, [CardPick.Option("1A"), CardPick.Own("b")]).ShouldBe("q1? => a\nq2? => b");
    }

    [Fact]
    public async Task TheNumberedChoicesAndTagsStayAsBefore()
    {
        await Review(PrId, "changes", One, Two);

        var card = DesignCard();
        card.Choices.Select(c => c.Label).ShouldBe(["Take both recommended answers", PrReviews.AnswerLabel]);
        (await Send("1A 2B")).Error.ShouldBeNull();

        PostedOnThePr().ShouldContain("wait for the review too (slower)");
    }

    [Fact]
    public async Task EveryTextSurfacePrintsTheOptionsByTagFromTheRow()
    {
        await Review(PrId, "changes", One, Two);
        var card = DesignCard();

        var snapshot = new SnapshotEvent { Seq = 1, At = DateTimeOffset.UnixEpoch, Stream = "s", Notes = [], Sessions = [], Cards = [card] };
        PilotCommand.Cards(snapshot).ShouldContain("1B: make it a service.");
        CardsMarkdown.Build(snapshot).ShouldContain("1B: make it a service.");
        CardContext.Compose(card, "DU1", null, "what?").ShouldContain("2B: wait for the review too.");
        CardNotice.Line(card).ShouldContain("1A: keep it a library (recommended).");
        CardNotice.Line(card).Length.ShouldBeLessThanOrEqualTo(CardNotice.MaxLine);
    }
}
