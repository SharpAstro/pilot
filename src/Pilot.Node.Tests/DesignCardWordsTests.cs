using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A design card says what it asks and what each button picks (owner, 2026-11-09: "it doesn't even list the question"; #797: a button says
/// plainly what happens, "Measure the nebula fields first (recommended)", never a bare "Option A" when the words fit). An option's button
/// is its own words when they fit a button whole; when they do not it is <c>Pick option A</c> and the option's words are in the body by
/// that letter, never only behind the detail or a hover. A card with several questions takes every question's recommended answer in one
/// press, so "Answer in your own words" is not its only button (c3479) and no press answers one question of several. Each test raises the
/// card on the node's state, so <c>CardSummaries.Usable</c> judges the summary as it does for the node. In memory only: no process, no disk.
/// </summary>
public sealed class DesignCardWordsTests
{
    private const string Subject = "pr/SharpAstro/pilot#888";
    private const string Title = "the review asks a question of design";

    // 270 characters: past 240 with nothing else added.
    private const string LongQuestion = "SiblingSource(job) exports UseLocalSiblings=true for a plane job of any repo, so a job in a repo with no sibling clones restores against folders that do not exist: should the variable be exported only when SiblingWatch.ReachedClones has the job's repo, or always?";

    private static readonly DesignOption Recommended = new("export where clones are", "jobs in repos with no clones restore packages", true);
    private static readonly DesignOption Other = new("always export it", "one more card kind", false);

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);

    // The finding a design question is about: these tests read the words of the card, not the finding.
    private static PrFinding AFinding => new() { Path = "a.cs", Line = 1, Body = "a finding" };

    private static DesignQuestion Asked(string question) => new(AFinding, question, [Other, Recommended]);

    private CardRow Raise(params DesignQuestion[] questions) =>
        _state.RaiseCard(CardBin.Ring, PrReviews.DesignKind, Subject, Title, "detail", PrReviews.DesignChoices(Subject, questions),
            summary: PrReviews.DesignSummary(questions), questions: PrReviews.DesignQuestions(questions), questionsAction: PrReviews.DesignAnswerAction(false));

    private static void ItIsTheQuestionsOwnWords(string summary, string startsWith)
    {
        summary.ShouldStartWith(startsWith);
        summary.Length.ShouldBeLessThanOrEqualTo(240);
        summary.ShouldNotContain("\n");
        // Not the kind's fixed words (CardSummaries.For), which a refused summary falls back to.
        summary.ShouldNotBe(CardSummaries.For(PrReviews.DesignKind, Subject, Title, PrReviews.DesignChoices(Subject, [Asked("q")])));
    }

    /// <summary>c3483 as the review of tianwen#2051 asked it: two options too long for a button, neither reaching the criteria.</summary>
    internal static readonly DesignQuestion C3483 = new(AFinding, "Which share of clear frames counts as a good night?",
    [
        new DesignOption("measure the share of clear frames of the archive nebula-fields over the whole session", "", false, "the AC that a night is judged per field"),
        new DesignOption("measure it per field and keep the worst of the nebula-fields", "", false, "the README's rule of one number per session"),
    ]);

    /// <summary>c3479 as the review of pilot#888 asked it: two questions, restart or remind, and when a leg is done.</summary>
    internal static readonly DesignQuestion[] C3479 =
    [
        new(AFinding, "Should a stalled worker be restarted or reminded first?",
            [new DesignOption("restart it at once", "", false), new DesignOption("remind it first", "restart it only if the reminder does nothing", true)]),
        new(AFinding, "Is a leg done when its check passes?",
            [new DesignOption("mark it done when its check passes", "the review comes after", true), new DesignOption("wait for the review too", "", false)]),
    ];

    [Fact]
    public void ShortOptionsAreTheirOwnButtonsAndTheBodyIsTheQuestionAlone()
    {
        var question = new DesignQuestion(AFinding, "should this be a service?", [new DesignOption("Make it a service", "", false), new DesignOption("Keep a library", "", true)]);

        var card = Raise(question);

        ItIsTheQuestionsOwnWords(card.Summary.ShouldNotBeNull(), "should this be a service?");
        card.Summary.ShouldBe("should this be a service?");
        card.Choices.Select(c => c.Label).ShouldBe(["Keep a library (recommended)", "Make it a service", PrReviews.AnswerLabel]);
        card.Choices[0].Args.ShouldBe(["Keep a library"]);
    }

    [Fact]
    public void C3483TheOptionsTooLongForAButtonAreInTheBodyWholeByTheLetterTheirButtonPicks()
    {
        var card = Raise(C3483);

        card.Choices.Select(c => c.Label).ShouldBe(["Pick option A", "Pick option B", PrReviews.AnswerLabel]);
        // The summary is the question; the options are on the row by their tag, whole, not said again (#797 rule 5, #953).
        card.Summary.ShouldBe("Which share of clear frames counts as a good night? It rings because no option reaches the criteria.");
        var options = card.Questions.ShouldNotBeNull().Single().Options;
        options.Select(o => o.Tag).ShouldBe(["A", "B"]);
        options[0].Label.ShouldBe("measure the share of clear frames of the archive nebula-fields over the whole session");
        options[1].Label.ShouldBe("measure it per field and keep the worst of the nebula-fields");
        options[0].Answer.ShouldBe(card.Choices[0].Args.Single());
        card.QuestionsAction.ShouldBe("Post this answer on the PR");
        card.Choices[0].Args.ShouldBe(["measure the share of clear frames of the archive nebula-fields over the whole session"]);
        card.Choices[1].Hint.ShouldBe("measure it per field and keep the worst of the nebula-fields");
        CardsPanelFixture.ShouldMatch("c3483", card, title: false);
    }

    /// <summary>
    /// c3479: a press answers the whole card, so a card of two questions has one button that takes both recommended answers, never a
    /// button per option that answered one question and closed the card with the other dropped (the review of #797). Every option is in
    /// the body by its tag, which own words take (1A 2B).
    /// </summary>
    [Fact]
    public void C3479ACardWithTwoQuestionsTakesBothRecommendedAnswersInOnePressAndListsEveryOptionByItsTag()
    {
        var card = Raise(C3479);

        card.Choices.Select(c => c.Label).ShouldBe(["Take both recommended answers", PrReviews.AnswerLabel]);
        card.Summary.ShouldBe("1. Should a stalled worker be restarted or reminded first? 2. Is a leg done when its check passes?");
        card.Questions.ShouldNotBeNull().SelectMany(q => q.Options).Select(o => o.Tag).ShouldBe(["1A", "1B", "2A", "2B"]);
        card.Questions.SelectMany(q => q.Options).Where(o => o.Recommended).Select(o => o.Tag).ShouldBe(["1A", "2A"]);
        // One answer for both questions, each line naming the question it answers; the hover says the same.
        card.Choices[0].Args.ShouldBe(["Should a stalled worker be restarted or reminded first? => remind it first (restart it only if the reminder does nothing)\n"
            + "Is a leg done when its check passes? => mark it done when its check passes (the review comes after)"]);
        card.Choices[0].Hint.ShouldBe(card.Choices[0].Args[0]);
        card.Choices[1].AsksFor.ShouldBe("Your answer to each question, such as 1A 2B");
        CardsPanelFixture.ShouldMatch("c3479", card, title: false);
    }

    /// <summary>
    /// The summary is each question and why it rings, never the options again (#797 rule 5, #953); a text surface prints the options by
    /// tag from the row's Questions, recommended first.
    /// </summary>
    [Fact]
    public void TheSummaryIsTheQuestionsAndTheOptionsAreTheRowsByTag()
    {
        CardSummaryLines.Of(PrReviews.DesignSummary([C3483])).ShouldBe(["Which share of clear frames counts as a good night?", "It rings because no option reaches the criteria."]);
        CardSummaryLines.Of(PrReviews.DesignSummary(C3479)).ShouldBe(
        [
            "1. Should a stalled worker be restarted or reminded first?",
            "2. Is a leg done when its check passes?",
        ]);
        CardAnswers.Lines(PrReviews.DesignQuestions(C3479).ShouldNotBeNull()).ShouldBe(
        [
            "1. Should a stalled worker be restarted or reminded first?",
            "1A (recommended): remind it first. Restart it only if the reminder does nothing.",
            "1B: restart it at once.",
            "2. Is a leg done when its check passes?",
            "2A (recommended): mark it done when its check passes. The review comes after.",
            "2B: wait for the review too.",
        ]);
    }

    /// <summary>A question the reviewer did not end with a stop gets one.</summary>
    [Fact]
    public void AQuestionWithNoStopGetsOne()
    {
        Raise(new DesignQuestion(AFinding, "which share counts as a good night", C3483.Options)).Summary.ShouldBe("which share counts as a good night. It rings because no option reaches the criteria.");
    }

    /// <summary>Plain prose is one line: a capital letter and a colon break only after a sentence's end.</summary>
    [Fact]
    public void ASummaryThatIsNoListStaysOneLine()
    {
        CardSummaryLines.Of("Plan A: run the check first, then land it.").ShouldBe(["Plan A: run the check first, then land it."]);
        CardSummaryLines.Of("Two lines.\nAs written.").ShouldBe(["Two lines.", "As written."]);
    }

    [Fact]
    public void ThreeQuestionsTakeAllThreeAndAQuestionWithNoRecommendedAnswerLeavesOnlyOwnWords()
    {
        PrReviews.DesignChoices(Subject, [C3479[0], C3479[1], Asked("q3?")]).Select(c => c.Label).ShouldBe(["Take all 3 recommended answers", PrReviews.AnswerLabel]);

        var noneRecommended = new DesignQuestion(AFinding, "and the name?", [new DesignOption("keep it", "", false), new DesignOption("rename it", "", false)]);
        var card = Raise(C3479[0], noneRecommended);

        card.Choices.Select(c => c.Label).ShouldBe([PrReviews.AnswerLabel]);
        card.Questions.ShouldNotBeNull()[1].Options.Select(o => $"{o.Tag}: {o.Label}").ShouldBe(["2A: keep it", "2B: rename it"]);
    }

    /// <summary>Questions with no option take no tag, so the box of a card of several gives no tag as its example (the review of #949).</summary>
    [Fact]
    public void SeveralQuestionsWithNoOptionsAskForAnAnswerToEachWithoutATagAsTheExample()
    {
        var card = Raise(new DesignQuestion(AFinding, "q1?", []), new DesignQuestion(AFinding, "q2?", []));

        card.Choices.Single().AsksFor.ShouldBe("Your answer to each question");
    }

    [Theory]
    [InlineData("Keep")]
    [InlineData("Rename")]
    [InlineData("restart the worker at once, then nudge it")]
    public void AnOptionOfOneWordOrOverFiveIsPickedByItsLetterWithItsWordsInTheBody(string words)
    {
        var card = Raise(new DesignQuestion(AFinding, "and the name?", [new DesignOption(words, "", false), new DesignOption("keep the old name", "", false)]));

        card.Choices.Select(c => c.Label).ShouldBe(["Pick option A", "Keep the old name", PrReviews.AnswerLabel]);
        card.Questions.ShouldNotBeNull().Single().Options[0].Label.ShouldBe(words);
        card.Choices.SelectMany(c => CardLint.Button(c.Label)).ShouldBeEmpty();
    }

    [Fact]
    public void NoOptionsButtonIsCutAndEachFitsTwoLinesOfAButton()
    {
        var choices = PrReviews.DesignChoices(Subject, [C3483, .. C3479, Asked(LongQuestion)]);

        choices.ShouldAllBe(c => c.Label.Length <= PrReviews.MaxOptionLabel && !c.Label.EndsWith("...", StringComparison.Ordinal));
        choices.SelectMany(c => CardLint.Button(c.Label)).ShouldBeEmpty();
    }

    [Fact]
    public void AQuestionPastTheBoundEndsWithAnEllipsisNotACutWithoutOne()
    {
        LongQuestion.Length.ShouldBeGreaterThan(240);

        var summary = Raise(Asked(LongQuestion)).Summary.ShouldNotBeNull();

        ItIsTheQuestionsOwnWords(summary, "SiblingSource(job) exports UseLocalSiblings=true");
        summary.ShouldEndWith("...");
    }

    [Fact]
    public void AQuestionThatRingsForAReasonKeepsTheReasonWhenItIsCutToMakeRoom()
    {
        var question = Asked(LongQuestion) with { Options = [Other with { Misses = "the AC" }, Recommended with { Misses = "the README" }] };

        var summary = Raise(question).Summary.ShouldNotBeNull();

        ItIsTheQuestionsOwnWords(summary, "SiblingSource(job) exports");
        summary.ShouldContain("... It rings because no option reaches the criteria.");
    }

    [Fact]
    public void ThreeQuestionsAreOneLineWithinTheBoundEachCutWithAnEllipsis()
    {
        static DesignQuestion Open(string question) => new(AFinding, question, []);

        var summary = Raise(Open(LongQuestion), Open(LongQuestion.Replace("SiblingSource", "SiblingSink")), Open("should the third be asked too?")).Summary.ShouldNotBeNull();

        ItIsTheQuestionsOwnWords(summary, "1. SiblingSource(job)");
        summary.ShouldContain("2. SiblingSink(job)");
        summary.ShouldEndWith("3. should the third be asked too?");
        summary.ShouldContain("...");
    }

    /// <summary>Three long questions with options: the questions are cut with an ellipsis to the bound, and every option is whole on the row by its tag.</summary>
    [Fact]
    public void ThreeQuestionsWithOptionsCutTheQuestionsAndKeepEveryOptionWholeOnTheRow()
    {
        var card = Raise(Asked(LongQuestion), Asked(LongQuestion.Replace("SiblingSource", "SiblingSink")), Asked("should the third be asked too?"));

        var summary = card.Summary.ShouldNotBeNull();
        summary.ShouldStartWith("1. SiblingSource(job)");
        summary.ShouldNotContain("\n");
        summary.ShouldNotContain("1A");
        summary.ShouldContain("...");
        card.Questions.ShouldNotBeNull()[0].Text.ShouldBe(LongQuestion);
        foreach (var n in new[] { 1, 2, 3 })
        {
            card.Questions[n - 1].Options.Select(o => o.Tag).ShouldBe([$"{n}A", $"{n}B"]);
            card.Questions[n - 1].Options.Select(o => o.Label).ShouldBe(["export where clones are", "always export it"]);
        }
    }

    [Theory]
    [InlineData("should src/Pilot.Node/Flights/PrReviews.Cards.cs build the summary whole?", "should PrReviews.Cards.cs build the summary whole?")]
    [InlineData(@"should C:\Users\me\repos\pilot\notes.md say so?", "should notes.md say so?")]
    [InlineData("should it ring when the run ends after 12:30:15 or not?", "should it ring when the run ends after or not?")]
    public void AQuestionNamingAPathOrATimeKeepsItsWordsMinusThePathNotTheKindsFixedWords(string question, string expected)
    {
        var summary = Raise(Asked(question)).Summary.ShouldNotBeNull();

        ItIsTheQuestionsOwnWords(summary, expected);
        summary.ShouldNotContain("src/Pilot.Node");
        summary.ShouldNotContain(@"C:\");
        CardSummaries.Usable(summary).ShouldBeTrue();
    }

    [Fact]
    public void ALongQuestionWithAPathIsBothBoundedAndWithoutThePath()
    {
        var summary = Raise(Asked("src/Pilot.Node/Flights/PrReviews.Cards.cs " + LongQuestion)).Summary.ShouldNotBeNull();

        ItIsTheQuestionsOwnWords(summary, "PrReviews.Cards.cs SiblingSource(job)");
        summary.ShouldEndWith("...");
    }
}
