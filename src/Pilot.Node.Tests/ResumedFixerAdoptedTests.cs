using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer session the node ended with its round and a message then resumed is put back on the row by the next sweep (pilot #2022, tianwen#2859):
/// the row and the session agree, no fix round is spent, its push is reviewed once, and one that pushes nothing ends quietly.
/// </summary>
public sealed class ResumedFixerAdoptedTests : PrFixTestsBase
{
    private string _name = "";
    private string _job = "";

    /// <summary>The PR's one fixer ends with the head unmoved: the row stops naming it.</summary>
    private async Task RoundEndsWithoutAPushAsync()
    {
        await Review("acme/widget#7", "changes", "README.md:1 hello is not a greeting");
        (_name, _job) = (Row.Fixer.ShouldNotBeNull(), Row.FixerJob.ShouldNotBeNull());
        _state.PutSession(Fixer(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        Row.Fixer.ShouldBeNull();
    }

    private SessionRow Fixer(SessionState state) =>
        Session(_name, state, _job) with { Role = SessionRole.Fixer, Pr = 7, Repo = "widget", Cwd = FixWorktree, LastResponseAt = DateTimeOffset.UtcNow.AddMinutes(1) };

    private int Reviews => _workers.Started.Count(s => !s.Name.Contains("-fix-"));

    private int EndedCards => _state.Cards().Count(c => c.Kind == PrReviews.FixEndedKind);

    [Fact]
    public async Task AResumedFixerIsPutBackOnTheRowWithNoRoundSpentAndItsPushStartsOneReview()
    {
        await RoundEndsWithoutAPushAsync();
        var round = Row.FixRound;
        _state.PutSession(Fixer(SessionState.Working));

        await _reviews.SweepAsync(Ct);

        (Row.Fixer, Row.FixerJob, Row.FixRound).ShouldBe((_name, _job, round));
        Fixers.Length.ShouldBe(1);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);

        var reviews = Reviews;
        var moved = FixerPushes("the resumed fix");
        _state.PutSession(Fixer(SessionState.Ended));
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Reviews.ShouldBe(reviews + 1);
        (Row.Head, Row.State, Row.Fixer, Row.FixRound).ShouldBe((moved, PrReviewState.Reviewing, null, round));
        Row.FixPushes.ShouldBe(0, "an adopted fixer's push is no round's push");
    }

    [Fact]
    public async Task AResumedFixerThatPushesNothingIsEndedQuietly()
    {
        var nudged = new List<string>();
        await RoundEndsWithoutAPushAsync();
        _reviews.ResumeFixer = (_, message, _) =>
        {
            nudged.Add(message);
            return Task.FromResult<string?>(null);
        };
        var cards = EndedCards;
        var reviews = Reviews;
        _state.PutSession(Fixer(SessionState.Working));
        await _reviews.SweepAsync(Ct);
        Row.Fixer.ShouldBe(_name);

        _state.PutSession(Fixer(SessionState.Idle));
        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        nudged.ShouldBeEmpty();
        EndedCards.ShouldBe(cards);
        Reviews.ShouldBe(reviews);
        _workers.Stopped.ShouldContain(_job);
    }

    [Fact]
    public async Task AFixerSessionOfAPrThatIsNotOpenIsNotPutBackOnTheRow()
    {
        await RoundEndsWithoutAPushAsync();
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "CLOSED" };
        _state.PutSession(Fixer(SessionState.Working));

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
    }
}
