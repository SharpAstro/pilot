using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// suggest-milestones and accept-milestones through a fake suggester: a proposal per issue of one item or a section, existing or new milestones
/// grouping their issues, nothing moved until accepted, and accepting one or all, creating a new milestone once.
/// </summary>
public sealed class MilestoneSuggestTests : IssueBoardFixture
{
    /// <summary>Keeps the command results the node appended, as the black box does.</summary>
    private sealed class RecordingJournal : INodeJournal
    {
        private readonly InMemoryJournal _inner = new();

        public List<CommandResult> Results { get; } = [];

        public NodeHistory Load() => _inner.Load();

        public void Append(NodeEvent nodeEvent, ReadOnlyMemory<byte> json)
        {
            if (nodeEvent is CommandResultEvent result)
            {
                Results.Add(result.Result);
            }
            _inner.Append(nodeEvent, json);
        }
    }

    private readonly RecordingJournal _journal;
    private readonly StringWriter _log = new();

    public MilestoneSuggestTests() : this(new RecordingJournal())
    {
    }

    private MilestoneSuggestTests(RecordingJournal journal) : base(journal)
    {
        _journal = journal;
        Commander.Error = _log;
        Commander.Machine = "SE1";
    }

    private string[] LogLines => [.. _log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];

    private static string Issue(int number) => IssueIds.Target("pilot", number);

    private static string Unsorted => IssueIds.SectionTarget("pilot", Verbs.SectionUnsorted);

    /// <summary>The Ideas issues: #1 goes to v1, #4 and #6 to a new milestone, Rings.</summary>
    private void SuggestRings() =>
        Suggester.Answer = items => new SuggestAnswer(
            [.. items.Select(i => i.Number == 1
                ? new SuggestedItem(1, "v1", null, "a GPU matter")
                : new SuggestedItem(i.Number, null, "Rings", "all about the rings"))],
            [new SuggestedNew("Rings", "Draw the rings well")]);

    [Fact]
    public async Task OneIssueIsSuggestedAnOpenMilestoneAndNothingIsMoved()
    {
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(3, "v2", null, "next up")], []);

        var result = await Run(Verbs.SuggestMilestones, Issue(3));

        result.Ok.ShouldBeTrue(result.Error);
        var suggestions = result.Suggestions.ShouldNotBeNull();
        var item = suggestions.Items.Single();
        (item.Number, item.Title, item.Milestone, item.NewMilestone, item.Reason, item.Note).ShouldBe((3, "Loose end", "v2", null, "next up", null));
        item.UpdatedAt.ShouldNotBe(default);
        suggestions.New.ShouldBeEmpty();
        Suggester.Asked.Single().Select(i => i.Number).ShouldBe([3]);
        GitHub.Moves.ShouldBeEmpty();
        GitHub.MilestonesMade.ShouldBeEmpty();
        MilestoneOf(3).ShouldBeNull();
    }

    [Fact]
    public async Task ASectionSuggestionMixesAnExistingMilestoneAndANewOneThatGroupsItsIssuesAndMovesNothing()
    {
        SuggestRings();

        var result = await Run(Verbs.SuggestMilestones, Unsorted);

        result.Ok.ShouldBeTrue(result.Error);
        var suggestions = result.Suggestions.ShouldNotBeNull();
        // Only the open issues of the Ideas milestone are asked about, the oldest first.
        Suggester.Asked.Single().Select(i => i.Number).ShouldBe([1, 4, 6]);
        suggestions.Items.Select(i => (i.Number, i.Milestone, i.NewMilestone)).ShouldBe([(1, "v1", (string?)null), (4, (string?)null, "Rings"), (6, (string?)null, "Rings")]);
        var group = suggestions.New.Single();
        (group.Title, group.Description).ShouldBe(("Rings", "Draw the rings well"));
        group.Issues.ShouldBe([4, 6]);
        GitHub.Moves.ShouldBeEmpty();
        GitHub.MilestonesMade.ShouldBeEmpty();
        new[] { 1, 4, 6 }.Select(MilestoneOf).ShouldAllBe(m => m == IdeaIds.Milestone);
    }

    [Fact]
    public async Task TheNoMilestoneSectionIsAskedAboutOnlyTheIssuesInNoMilestone()
    {
        Suggester.Answer = items => new SuggestAnswer([.. items.Select(i => new SuggestedItem(i.Number, "v2", null, "fits"))], []);

        var result = await Run(Verbs.SuggestMilestones, IssueIds.SectionTarget("pilot", Verbs.NoMilestone));

        result.Ok.ShouldBeTrue(result.Error);
        Suggester.Asked.Single().Select(i => i.Number).ShouldBe([3, 5]);
        result.Suggestions.ShouldNotBeNull().Items.Select(i => i.Milestone).ShouldBe(["v2", "v2"]);
    }

    [Fact]
    public async Task ClaudeFailingIsANoteWithNoSuggestionAndNoCrash()
    {
        Suggester.Fails = "it timed out";

        var result = await Run(Verbs.SuggestMilestones, Unsorted);

        result.Ok.ShouldBeTrue(result.Error);
        var suggestions = result.Suggestions.ShouldNotBeNull();
        suggestions.Items.ShouldBeEmpty();
        suggestions.Note.ShouldNotBeNull().ShouldContain("it timed out");
        (await Run(Verbs.AcceptMilestones, Verbs.RepoTarget("pilot"), Verbs.AllArg)).Error.ShouldNotBeNull().ShouldContain("suggest-milestones first");
        GitHub.Moves.ShouldBeEmpty();
        // The reason is on each row, for every window to read, and the mark is gone.
        var rows = State.Issues().Where(i => i.Number is 1 or 4 or 6).ToArray();
        rows.ShouldAllBe(r => r.Suggesting == null && r.Suggestion != null && r.Suggestion.Item.Note != null && r.Suggestion.Item.Note.Contains("it timed out"));
    }

    [Fact]
    public async Task AKeptSuggestionIsOnTheRowOfItsIssueAndAcceptingANoteIsRefusedNamingTheIssueAndWhy()
    {
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(1, "v1", null, "gpu")], []);
        await Run(Verbs.SuggestMilestones, Unsorted);

        var kept = State.Issues().Single(i => i.Number == 1).Suggestion.ShouldNotBeNull();
        (kept.Item.Milestone, kept.AskedBy).ShouldBe(("v1", "tests"));
        var note = State.Issues().Single(i => i.Number == 4).Suggestion.ShouldNotBeNull();
        note.Item.Note.ShouldBe("Claude gave no suggestion for it");

        var refused = (await Run(Verbs.AcceptMilestones, Issue(4))).Error.ShouldNotBeNull();
        refused.ShouldContain("#4");
        refused.ShouldContain("Claude gave no suggestion for it");
        GitHub.Moves.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnIssueClaudeAnswersNothingForOrNamesAMilestoneThatIsNotOpenForOrItsOwnGetsANoteAndIsNotKept()
    {
        Suggester.Answer = _ => new SuggestAnswer(
            [new SuggestedItem(1, null, null, "v9 is not open"), new SuggestedItem(4, IdeaIds.Milestone, null, "where it is")], []);

        var suggestions = (await Run(Verbs.SuggestMilestones, Unsorted)).Suggestions.ShouldNotBeNull();

        suggestions.Items.Select(i => (i.Number, i.Milestone, i.Note is not null)).ShouldBe([(1, (string?)null, true), (4, (string?)null, true), (6, (string?)null, true)]);
        (await Run(Verbs.AcceptMilestones, Verbs.RepoTarget("pilot"), Verbs.AllArg)).Ok.ShouldBeFalse();
        GitHub.Moves.ShouldBeEmpty();
    }

    [Fact]
    public async Task AcceptingOneMovesOnlyThatIssueThroughTheGuardedMove()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Unsorted);

        var result = await Run(Verbs.AcceptMilestones, Issue(1));

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("pilot #1");
        GitHub.Moves.ShouldBe([(1, "v1")]);
        MilestoneOf(1).ShouldBe("v1");
        MilestoneOf(4).ShouldBe(IdeaIds.Milestone);
        GitHub.MilestonesMade.ShouldBeEmpty();
        // The board the node shows is GitHub's answer now.
        State.Issues().Single(i => i.Number == 1).Milestone.ShouldBe("v1");

        // It is accepted once: the suggestion is gone.
        (await Run(Verbs.AcceptMilestones, Issue(1))).Error.ShouldNotBeNull().ShouldContain("no suggestion is kept");
    }

    [Fact]
    public async Task AcceptingAllCreatesTheNewMilestoneOnceAndMovesEveryIssue()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Unsorted);

        var result = await Run(Verbs.AcceptMilestones, Verbs.RepoTarget("pilot"), Verbs.AllArg);

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("pilot #1 #4 #6");
        GitHub.MilestonesMade.Where(m => m.Title == "Rings").Count().ShouldBe(1);
        GitHub.MilestonesOf.Values.Single().Values.Single(m => m.Title == "Rings").Description.ShouldBe("Draw the rings well");
        GitHub.Moves.ShouldBe([(1, "v1"), (4, "Rings"), (6, "Rings")]);
        new[] { 1, 4, 6 }.Select(MilestoneOf).ShouldBe(["v1", "Rings", "Rings"]);
        State.Milestones().ShouldContain(m => m.Title == "Rings");
    }

    [Fact]
    public async Task AcceptingNamedIssuesOfAGroupCreatesItsMilestoneAndTheOtherStaysSuggested()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Unsorted);

        (await Run(Verbs.AcceptMilestones, Verbs.RepoTarget("pilot"), "#4")).Ok.ShouldBeTrue();
        MilestoneOf(4).ShouldBe("Rings");
        MilestoneOf(6).ShouldBe(IdeaIds.Milestone);

        // The milestone exists by then, so the other one joins it and nothing more is made.
        (await Run(Verbs.AcceptMilestones, Issue(6))).Ok.ShouldBeTrue();
        MilestoneOf(6).ShouldBe("Rings");
        GitHub.MilestonesMade.Where(m => m.Title == "Rings").Count().ShouldBe(1);
    }

    [Fact]
    public async Task AnIssueThatChangedOnGitHubSinceTheSuggestionIsNotMovedAndTheOthersAre()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Unsorted);
        GitHub.ChangeElsewhere(Repo, 4, i => i with { Title = "Ring glow, reworded" });

        var result = await Run(Verbs.AcceptMilestones, Verbs.RepoTarget("pilot"), Verbs.AllArg);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("moved #1");
        result.Error.ShouldContain("#4 (");
        result.Error.ShouldContain("changed on GitHub since");
        MilestoneOf(1).ShouldBe("v1");
        MilestoneOf(4).ShouldBe(IdeaIds.Milestone);
        MilestoneOf(6).ShouldBe("Rings");
        GitHub.MilestonesMade.Where(m => m.Title == "Rings").Count().ShouldBe(1);
    }

    [Fact]
    public async Task AcceptingNeedsASuggestionAndAKnownTarget()
    {
        (await Run(Verbs.AcceptMilestones, Issue(3))).Error.ShouldNotBeNull().ShouldContain("no suggestion is kept");
        (await Run(Verbs.AcceptMilestones, Verbs.RepoTarget("pilot"))).Error.ShouldNotBeNull().ShouldContain(Verbs.AllArg);
        (await Run(Verbs.AcceptMilestones, "flight/PIL1")).Error.ShouldNotBeNull().ShouldContain("issue target");
        (await Run(Verbs.SuggestMilestones, Issue(7))).Error.ShouldNotBeNull().ShouldContain("closed");
        GitHub.Moves.ShouldBeEmpty();
    }

    [Fact]
    public void TheSuggestionIsReadFromTheJsonInClaudesWordsAndHeldToTheIssuesAndMilestonesThatExist()
    {
        var read = ClaudeMilestoneSuggester.Read("""
            ```json
            {"items": [
              {"issue": 1, "milestone": "V1", "reason": "gpu"},
              {"issue": 2, "newMilestone": "Rings", "reason": "r"},
              {"issue": 3, "newMilestone": "rings", "reason": "r"},
              {"issue": 4, "milestone": "v9", "reason": "not open"},
              {"issue": 5, "newMilestone": "v2", "reason": "an open one"},
              {"issue": 99, "milestone": "v1", "reason": "never asked"},
              {"issue": 1, "milestone": "v2", "reason": "twice"}],
             "newMilestones": [{"title": "Rings", "description": "Draw them"}, {"title": "Unused"}]}
            ```
            """, [1, 2, 3, 4, 5], ["v1", "v2"]).ShouldNotBeNull();

        read.Items.Select(i => (i.Number, i.Milestone, i.NewMilestone)).ShouldBe(
            [(1, "v1", (string?)null), (2, (string?)null, "Rings"), (3, (string?)null, "Rings"), (4, (string?)null, (string?)null), (5, "v2", (string?)null)]);
        read.New.Single().ShouldBe(new SuggestedNew("Rings", "Draw them"));
        ClaudeMilestoneSuggester.Read("""{"items": []}""", [1], ["v1"]).ShouldBeNull();
        ClaudeMilestoneSuggester.Read("""{"nothing": 1}""", [1], ["v1"]).ShouldBeNull();
        ClaudeMilestoneSuggester.Read("not json", [1], ["v1"]).ShouldBeNull();
        ClaudeMilestoneSuggester.Read("{ broken", [1], ["v1"]).ShouldBeNull();
    }

    [Fact]
    public async Task DecliningDropsTheKeptSuggestionAndALaterAcceptIsRefused()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Unsorted);
        State.Issues().Single(i => i.Number == 1).Suggestion.ShouldNotBeNull();

        var result = await Run(Verbs.DeclineMilestones, Issue(1));

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("pilot #1");
        State.Issues().Single(i => i.Number == 1).Suggestion.ShouldBeNull();
        State.Issues().Single(i => i.Number == 4).Suggestion.ShouldNotBeNull();
        (await Run(Verbs.AcceptMilestones, Issue(1))).Error.ShouldNotBeNull().ShouldContain("no suggestion is kept");
        GitHub.Moves.ShouldBeEmpty();
    }

    [Fact]
    public async Task DecliningWithNoneKeptIsRefusedNamingTheIssueAndDeclinesNoneOfTheOthers()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Issue(1));

        var refused = (await Run(Verbs.DeclineMilestones, Verbs.RepoTarget("pilot"), "1", "3")).Error.ShouldNotBeNull();

        refused.ShouldContain("#3");
        refused.ShouldNotContain("#1,");
        State.Issues().Single(i => i.Number == 1).Suggestion.ShouldNotBeNull();
    }

    [Fact]
    public async Task EachSuggestAcceptAndDeclineWritesOneNodeLogLineNamingVerbTargetWhoAndOutcome()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Issue(1));
        Suggester.Fails = "it timed out";
        await Run(Verbs.SuggestMilestones, Issue(3));
        await Run(Verbs.AcceptMilestones, Issue(1));
        await Run(Verbs.AcceptMilestones, Issue(1));
        SuggestRings();
        Suggester.Fails = null;
        await Run(Verbs.SuggestMilestones, Issue(4));
        await Run(Verbs.DeclineMilestones, Issue(4));

        var lines = LogLines;
        lines.Length.ShouldBe(6);
        lines[0].ShouldBe($"suggest-milestones {Issue(1)}, asked by tests: #1 suggested v1");
        lines[1].ShouldStartWith($"suggest-milestones {Issue(3)}, asked by tests: none: no suggestion: it timed out");
        lines[2].ShouldBe($"accept-milestones {Issue(1)}, asked by tests: moved pilot #1");
        lines[3].ShouldStartWith($"accept-milestones {Issue(1)}, asked by tests: refused: ");
        lines[4].ShouldBe($"suggest-milestones {Issue(4)}, asked by tests: #4 suggested new Rings");
        lines[5].ShouldBe($"decline-milestones {Issue(4)}, asked by tests: declined pilot #4");
    }

    [Fact]
    public async Task AnAcceptThatCannotMoveAnIssueIsLoggedAsNotMoved()
    {
        SuggestRings();
        await Run(Verbs.SuggestMilestones, Issue(1));
        GitHub.ChangeElsewhere(Repo, 1, i => i with { Title = "Fix the GPU crash, reworded" });

        await Run(Verbs.AcceptMilestones, Issue(1));

        LogLines.Last().ShouldContain("not moved:");
    }

    [Fact]
    public async Task TheBlackBoxHoldsTheSuggestsResultAndTheAnswerNamesTheNode()
    {
        SuggestRings();

        var result = await Run(Verbs.SuggestMilestones, Issue(1));

        result.Suggestions.ShouldNotBeNull().Node.ShouldBe("SE1");
        State.Issues().Single(i => i.Number == 1).Suggestion.ShouldNotBeNull().Node.ShouldBe("SE1");
        var recorded = _journal.Results.Single(r => r.Verb == Verbs.SuggestMilestones);
        (recorded.Who, recorded.Target, recorded.Ok, recorded.Error).ShouldBe(("tests", Issue(1), true, null));
        _journal.Results.Count(r => r.Verb == Verbs.SuggestMilestones).ShouldBe(1);
    }

    [Fact]
    public async Task ARepoTheNodeDoesNotReadIsRefusedNamingTheNode()
    {
        var refused = (await Run(Verbs.SuggestMilestones, IssueIds.Target("elsewhere", 1))).Error.ShouldNotBeNull();

        refused.ShouldStartWith("SE1 does not read elsewhere: ");
        LogLines.Single().ShouldContain("refused: SE1 does not read elsewhere");
    }
}
