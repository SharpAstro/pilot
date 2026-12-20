using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A milestone suggestion lives on the issue's row (pilot #512): it survives a reload of the node's state from its journal, accept-milestones reads the
/// rows, the Suggesting mark is on the row while Claude works and gone after, and a restart or a newer <c>updated_at</c> turns what cannot be accepted into a note.
/// </summary>
public sealed class MilestoneSuggestRestartTests : IssueBoardFixture
{
    private static string Issue(int number) => IssueIds.Target("pilot", number);

    private static string Unsorted => IssueIds.SectionTarget("pilot", Verbs.SectionUnsorted);

    private readonly string _folder;
    private readonly FileJournal _journal;

    public MilestoneSuggestRestartTests() : this(Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8]))
    {
    }

    private MilestoneSuggestRestartTests(string folder) : this(folder, new FileJournal(folder))
    {
    }

    private MilestoneSuggestRestartTests(string folder, FileJournal journal) : base(journal)
    {
        _folder = folder;
        _journal = journal;
        Commander.Machine = "SE1";
    }

    public override void Dispose()
    {
        _journal.Dispose();
        base.Dispose();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task ASuggestionSurvivesAReloadOfTheStateAndAcceptingStillMovesTheIssueOnANewCommander()
    {
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(1, "v1", null, "gpu")], []);
        await Run(Verbs.SuggestMilestones, Unsorted);
        _journal.Dispose();

        using var again = new FileJournal(_folder);
        var reloaded = new NodeState(again, TimeProvider.System);
        reloaded.Issues().Single(i => i.Number == 1).Suggestion.ShouldNotBeNull().Item.Milestone.ShouldBe("v1");
        var commander = CommanderOver(reloaded);

        var result = await commander.RunAsync(new CommandRequest { Verb = Verbs.AcceptMilestones, Target = Issue(1), Who = "tests" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        GitHub.Moves.ShouldBe([(1, "v1")]);
        reloaded.Issues().Single(i => i.Number == 1).Suggestion.ShouldBeNull();
    }

    [Fact]
    public async Task TheRowIsMarkedSuggestingWhileClaudeWorksAndTheMarkIsGoneAfter()
    {
        var release = new TaskCompletionSource();
        Suggester.Gate = release.Task;
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(3, "v2", null, "next")], []);

        var running = Run(Verbs.SuggestMilestones, Issue(3));
        await Suggester.Entered.Task.WaitAsync(Ct);

        var during = State.Issues().Single(i => i.Number == 3);
        during.Suggesting.ShouldNotBeNull().AskedBy.ShouldBe("tests");
        during.Suggestion.ShouldBeNull();

        release.SetResult();
        (await running).Ok.ShouldBeTrue();
        var after = State.Issues().Single(i => i.Number == 3);
        after.Suggesting.ShouldBeNull();
        after.Suggestion.ShouldNotBeNull().Item.Milestone.ShouldBe("v2");
    }

    [Fact]
    public async Task TheFirstOfTwoSuggestsByTheSameAskerLeavesTheSecondsMarkUntilItAnswers()
    {
        var first = new TaskCompletionSource();
        var second = new TaskCompletionSource();
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(3, "v2", null, "next")], []);

        Suggester.Gate = first.Task;
        var one = Run(Verbs.SuggestMilestones, Issue(3));
        await Suggester.Entries.WaitAsync(Ct);
        Suggester.Gate = second.Task;
        var two = Run(Verbs.SuggestMilestones, Issue(3));
        await Suggester.Entries.WaitAsync(Ct);

        first.SetResult();
        (await one).Ok.ShouldBeTrue();
        var between = State.Issues().Single(i => i.Number == 3);
        between.Suggesting.ShouldNotBeNull("the second suggest by the same asker is still running").AskedBy.ShouldBe("tests");
        between.Suggestion.ShouldNotBeNull().Item.Milestone.ShouldBe("v2");

        second.SetResult();
        (await two).Ok.ShouldBeTrue();
        State.Issues().Single(i => i.Number == 3).Suggesting.ShouldBeNull();
    }

    [Fact]
    public async Task AMarkLeftByARestartBecomesTheNoteAndIsCleared()
    {
        var release = new TaskCompletionSource();
        Suggester.Gate = release.Task;
        var running = Run(Verbs.SuggestMilestones, Issue(3));
        await Suggester.Entered.Task.WaitAsync(Ct);
        _journal.Dispose();

        using var again = new FileJournal(_folder);
        var reloaded = new NodeState(again, TimeProvider.System);

        var row = reloaded.Issues().Single(i => i.Number == 3);
        row.Suggesting.ShouldBeNull();
        var note = row.Suggestion.ShouldNotBeNull();
        note.Item.Note.ShouldBe("the node restarted before Claude answered: suggest again");
        note.Node.ShouldBe("SE1", "the restart note names the node that was asked");
        // The old node is dead (its journal is closed): let its suggestion end so nothing is left hanging; its write into the closed journal is the death.
        release.SetResult();
        await Should.ThrowAsync<ObjectDisposedException>(async () => await running);
    }

    [Fact]
    public async Task AnUnexpectedExceptionFromClaudeLeavesANoteAndNoMark()
    {
        Suggester.Answer = _ => throw new InvalidOperationException("claude could not start");

        var result = await Run(Verbs.SuggestMilestones, Issue(3));

        result.Ok.ShouldBeTrue(result.Error);
        var row = State.Issues().Single(i => i.Number == 3);
        row.Suggesting.ShouldBeNull();
        row.Suggestion.ShouldNotBeNull().Item.Note.ShouldNotBeNull().ShouldContain("claude could not start");
    }

    [Fact]
    public async Task AReadOlderThanTheSuggestionKeepsIt()
    {
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(3, "v2", null, "next")], []);
        await Run(Verbs.SuggestMilestones, Issue(3));
        var suggestion = State.Issues().Single(i => i.Number == 3).Suggestion.ShouldNotBeNull();

        State.PutIssues("pilot", State.Issues().Where(i => i.Repo == "pilot").Select(i => i.Number == 3 ? i with { Suggestion = null, UpdatedAt = i.UpdatedAt.AddMinutes(-1) } : i with { Suggestion = null }));

        State.Issues().Single(i => i.Number == 3).Suggestion.ShouldBe(suggestion);
    }

    [Fact]
    public async Task AReadWithTheSameUpdatedAtKeepsTheSuggestionAndANewerOneTurnsItIntoANote()
    {
        Suggester.Answer = _ => new SuggestAnswer([new SuggestedItem(3, "v2", null, "next")], []);
        await Run(Verbs.SuggestMilestones, Issue(3));
        var row = State.Issues().Single(i => i.Number == 3);
        var suggestion = row.Suggestion.ShouldNotBeNull();

        State.PutIssues("pilot", State.Issues().Where(i => i.Repo == "pilot").Select(i => i with { Suggestion = null }));
        State.Issues().Single(i => i.Number == 3).Suggestion.ShouldBe(suggestion);

        State.PutIssues("pilot", State.Issues().Where(i => i.Repo == "pilot").Select(i => i.Number == 3 ? i with { Suggestion = null, UpdatedAt = i.UpdatedAt.AddMinutes(1) } : i with { Suggestion = null }));
        var turned = State.Issues().Single(i => i.Number == 3).Suggestion.ShouldNotBeNull();
        turned.Item.Milestone.ShouldBeNull();
        turned.Item.Note.ShouldBe("#3 changed on GitHub after it was suggested: suggest again");
        (await Run(Verbs.AcceptMilestones, Issue(3))).Error.ShouldNotBeNull().ShouldContain("changed on GitHub");
    }
}
