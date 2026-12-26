using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2155 (DOT243): a failed-checks send-back waits for the finish's push, so the head whose checks failed may be replaced by then.
/// Origin's branch head is asked first: a head it has moved past is not sent round, and the next look judges the new one.
/// </summary>
public sealed class ReplacedHeadTests : ReviewTestsBase
{
    private async Task<(FlightRow Flight, string Head)> DoneWithAPr(string issue)
    {
        NodeAdvances();
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        // No review yet: the row is gone and the reviewer the open PR started has ended.
        foreach (var session in _state.Sessions().Where(s => s.Name == Reviewer(flight.Code)))
        {
            _state.PutSession(session with { State = SessionState.Ended });
        }
        _state.UpdateFlight(flight.Code, f => f with { Review = null });
        _github.Checks = ChoiceStatus.Failing;
        return (flight, _github.Pr.ShouldNotBeNull().Head);
    }

    private PrChecks Checks() => new(_state, _github, TimeProvider.System, _flights, _legs);

    private LegRow Parser(string code) => _state.Legs(code).Single(l => l.Name == "parser");

    // A push of the flight's branch from its plane, which GitHub's answer for the PR does not say yet.
    private string Push(FlightRow flight)
    {
        File.WriteAllText(Path.Combine(flight.Worktree, $"late-{Guid.NewGuid():N}.txt"), "late\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "late work");
        Git(flight.Worktree, "push", "-q", "origin", flight.Branch);
        return Git(flight.Worktree, "rev-parse", "HEAD").Trim();
    }

    private void NothingSent(string code, int cards, int drafts)
    {
        F(code).Review.ShouldBeNull();
        F(code).FailedTests.ShouldBeNull();
        Parser(code).GoArounds.ShouldBe(0);
        _github.DraftCalls.Count.ShouldBe(drafts);
        _state.Cards().Length.ShouldBe(cards, string.Join(" | ", _state.Cards().Select(c => $"{c.Kind}:{c.Title}")));
    }

    [Fact]
    public async Task APushBetweenTheLooksReadAndTheSendBackSendsNothingAndTheNextLookSendsTheNewHeadRound()
    {
        var (flight, old) = await DoneWithAPr("1");
        var cards = _state.Cards().Length;
        var drafts = _github.DraftCalls.Count;
        string? pushed = null;
        _github.OnCall = call =>
        {
            if (call == nameof(FakeGitHub.PullRequestAsync) && pushed is null)
            {
                pushed = Push(flight);
            }
            return Task.CompletedTask;
        };
        var checks = Checks();

        await checks.LookAsync(Ct);

        var head = pushed.ShouldNotBeNull();
        head.ShouldNotBe(old);
        NothingSent(flight.Code, cards, drafts);

        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = head };
        await checks.LookAsync(Ct);
        await Started(_legs, flight.Code);
        await checks.LookAsync(Ct);

        Parser(flight.Code).GoArounds.ShouldBe(1);
        Parser(flight.Code).GoAroundReasons.ShouldHaveSingleItem().Why.ShouldContain(CommitRefs.Short(head));
    }

    [Fact]
    public async Task AFixRoundsFinishThatReplacedTheHeadWhileItsReviewWaitsIsNotSentBack()
    {
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        PrHeadAsPushed(flight);
        var old = _github.Pr.ShouldNotBeNull().Head;
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "## Blocking\n- the parser drops a token")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
        // Another flight takes the repo while the round flies, so the review of the round's finish waits for admission.
        await NewFlight("2", "other");
        _state.PutLeg(_state.Legs("TIA2").Single(l => l.Name == "other") with { State = LegState.Flying, Worker = "du1-tia2-other", StartedAt = DateTimeOffset.UtcNow });
        await FixRound(flight.Code, "fix.txt");
        F(flight.Code).Review.ShouldBeNull();
        var cards = _state.Cards().Length;
        var drafts = _github.DraftCalls.Count;
        _github.Checks = ChoiceStatus.Failing;

        var why = await _legs.ChecksFailedAsync(flight.Code, old, Ct);

        why.ShouldBe(LegCommander.ChecksHeadReplaced);
        LegCommander.IsNotSent(why).ShouldBeTrue();
        F(flight.Code).Review.ShouldBeNull();
        F(flight.Code).FailedTests.ShouldBeNull();
        _github.DraftCalls.Count.ShouldBe(drafts);
        _state.Cards().Length.ShouldBe(cards);
    }

    [Fact]
    public async Task AHeadPushedFromOutsideTheNodeIsStillSentRound()
    {
        var (flight, old) = await DoneWithAPr("3");
        var head = Push(flight);
        F(flight.Code).PushedHead.ShouldNotBe(head);
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = head };

        await Checks().LookAsync(Ct);
        await Started(_legs, flight.Code);

        head.ShouldNotBe(old);
        Parser(flight.Code).GoArounds.ShouldBe(1);
    }

    [Fact]
    public async Task WhenOriginCannotBeAskedTheRoundIsSentAsBefore()
    {
        var (flight, _) = await DoneWithAPr("4");
        Git(Repo, "remote", "set-url", "origin", "https://github.com/x/unreachable.git");

        await Checks().LookAsync(Ct);
        await Started(_legs, flight.Code);

        Parser(flight.Code).GoArounds.ShouldBe(1);
    }
}
