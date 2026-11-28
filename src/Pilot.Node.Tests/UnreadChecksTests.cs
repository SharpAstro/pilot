using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1429: a checks read GitHub did not answer is unread, not "no checks". The node's merge of a passed PR waits for a read (nothing asked of
/// GitHub, no card, no decision, the head not tried), and a merge pressed by hand with the checks unread arms as for pending checks.
/// </summary>
public sealed class UnreadChecksTests : ReviewTestsBase
{
    private const string NoChecks = "no checks reported on the 'flight/x' branch";

    [Fact]
    public void AnEmptyArrayIsNoChecks() => GhCli.ParseChecks("[]").ShouldBeNull();

    [Fact]
    public void GhsOwnNoChecksAnswerIsNoChecks() => GhCli.ParseChecks("", NoChecks).ShouldBeNull();

    [Fact]
    public void NoAnswerIsUnread()
    {
        var budget = new GhBudget(TimeProvider.System);
        budget.Refused(null);
        var held = budget.Holds(["pr", "checks", "1"]).ShouldNotBeNull();

        GhCli.ParseChecks("").ShouldBeSameAs(ChecksSummary.Unread);
        GhCli.ParseChecks("", "GraphQL: API rate limit already exceeded for user ID 1.").ShouldBeSameAs(ChecksSummary.Unread);
        GhCli.ParseChecks("", held).ShouldBeSameAs(ChecksSummary.Unread);
        GhCli.ParseChecks("not json").ShouldBeSameAs(ChecksSummary.Unread);
        ChecksSummary.Unread.IsUnread.ShouldBeTrue();
        ChecksSummary.Unread.Status.ShouldNotBeOneOf(ChoiceStatus.Failing, ChoiceStatus.Pending, ChoiceStatus.Passing);
    }

    [Fact]
    public void ReadChecksParseAsBefore()
    {
        GhCli.ParseChecks("""[{"bucket":"pass","name":"build","link":"l"},{"bucket":"pending","name":"test","link":"m"}]""")
            .ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Pending);
        GhCli.ParseChecks("""[{"bucket":"pass","name":"build","link":"l"}]""").ShouldNotBeNull().Status.ShouldBe(ChoiceStatus.Passing);
        var failing = GhCli.ParseChecks("""[{"bucket":"fail","name":"build","link":"l"}]""").ShouldNotBeNull();
        failing.Status.ShouldBe(ChoiceStatus.Failing);
        failing.FailedName.ShouldBe("build");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassedFlightWithUnreadChecksIsNotMergedBlindAndMergesOnceTheyPass()
    {
        NodeAdvances();
        _github.Summary = ChecksSummary.Unread;
        var (flight, _) = await Passed("90");
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        _state.Cards().Any(c => c.Kind == PrChecks.NodeMergeRefused).ShouldBeFalse();
        _state.Merges().ShouldBeEmpty();
        _state.Decisions(flight.Code, DecisionKinds.Merge).ShouldBeEmpty();
        foreach (var card in _state.Cards())
        {
            card.Choices.Any(c => c.Status == ChecksSummary.UnreadStatus).ShouldBeFalse();
        }

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        await checks.LookAsync(Ct);

        _github.Merged.ShouldNotBeEmpty();
        _state.Decisions(flight.Code, DecisionKinds.Merge).ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergePressedWhileTheChecksAreUnreadArmsAndMergesNothing()
    {
        NodeAdvances();
        var (flight, _) = await Passed("91");
        _github.Summary = ChecksSummary.Unread;
        var pr = _github.Pr.ShouldNotBeNull();

        var result = await _legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [pr.Head], Who = "controller" }, Ct);

        result.Error.ShouldBeNull();
        result.Way.ShouldBe(MergeWays.Armed);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        _github.Merged.ShouldBeEmpty();
    }
}
