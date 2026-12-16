using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer paused or ended by the account's usage limit is never read as 'ended without a push', and no PR reviewer or fixer starts while the
/// node knows the account is on its limit (pilot #1439). Over the in-memory git and fakes: no real process, no wall-clock wait (the limit is
/// opened and lifted on the gate's <see cref="TurnOutage"/>, and the base's clock is frozen, so a reset passes only when a test moves it).
/// </summary>
public sealed class FixerUsageLimitTests : PrFixTestsBase
{
    private TurnOutage? _outageOrNull;
    private TurnOutage _outage { get => _outageOrNull ?? throw new InvalidOperationException("_outage is read before OpenLimit() set it"); set => _outageOrNull = value; }

    public FixerUsageLimitTests() => _clock.Freeze();

    /// <summary>The PR's fixer session in <paramref name="state"/>, begun at the frozen clock's now (the base's row reads the wall clock).</summary>
    private SessionRow Fixer(SessionState state) => FixerSession(state) with { StartedAt = _clock.GetUtcNow() };

    /// <summary>The account limit opens, resetting in an hour.</summary>
    private void OpenLimit()
    {
        _outage = new TurnOutage(_state);
        _reviews.Gate = new StartGate(_state, _clock) { Outage = _outage };
        var now = _clock.GetUtcNow();
        _outage.OpenLimit(now.AddHours(1), "usage limit reached", now);
        _outage.LimitUntil.ShouldNotBeNull();
    }

    /// <summary>The limit is lifted a minute on, before its reset: the lift's cut falls after every row the test began.</summary>
    private void LiftLimit()
    {
        _clock.Advance(TimeSpan.FromMinutes(1));
        _outage.Lift(_clock.GetUtcNow(), "test", "the limit has passed").ShouldBeTrue();
    }

    private List<string> ResumesRecorded()
    {
        var said = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { said.Add(id); return Task.FromResult<string?>(null); };
        return said;
    }

    private SessionRow IdleSession() => Fixer(SessionState.Idle) with { LastResponseAt = _clock.GetUtcNow().AddMinutes(-10) };

    private void NoFixEndedCard() => _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind);

    [Theory]
    [InlineData(SessionState.Ended)]
    [InlineData(SessionState.Idle)]
    public async Task WhileTheAccountLimitIsOpenAnEndedOrIdleFixerRaisesNoCardEndsNothingAndPressesNothing(SessionState state)
    {
        var said = ResumesRecorded();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var stopped = _workers.Stopped.ToArray();
        var fixer = Row.Fixer.ShouldNotBeNull();
        _state.PutSession(state == SessionState.Idle ? IdleSession() : Fixer(SessionState.Ended));
        OpenLimit();

        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        NoFixEndedCard();
        Row.Fixer.ShouldBe(fixer);
        said.ShouldBeEmpty();
        _workers.Stopped.ShouldBe(stopped);
        Fixers.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnEndedFixerWhoseLastTurnDiedOnAUsageLimitIsNotFinishedAsAnIdleOneIsNot()
    {
        var said = ResumesRecorded();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var stopped = _workers.Stopped.ToArray();
        var fixer = Row.Fixer.ShouldNotBeNull();
        _state.PutSession(Fixer(SessionState.Ended) with { ApiError = "usage_limit_reached", ApiErrorResetsAt = _clock.GetUtcNow().AddHours(1), LastTurnEnd = "usage_limit_reached" });

        // The account limit is not open here: the session's own error, with its reset still ahead, says it was paused.
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        NoFixEndedCard();
        Row.Fixer.ShouldBe(fixer);
        said.ShouldBeEmpty();
        _workers.Stopped.ShouldBe(stopped);
    }

    [Fact]
    public async Task AnEndedFixerWhoseLimitResetHasPassedIsResumedOnceThenTheCardIsRaised()
    {
        var said = ResumesRecorded();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        // An ended session takes no more turns, so its error stays: once the clock passes the reset it is finished, not paused.
        var session = Fixer(SessionState.Ended) with { ApiError = "usage_limit_reached", ApiErrorResetsAt = _clock.GetUtcNow().AddHours(1), LastTurnEnd = "usage_limit_reached" };
        _state.PutSession(session);
        await _reviews.SweepAsync(Ct);
        said.ShouldBeEmpty();
        _clock.Advance(TimeSpan.FromHours(2));

        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem().ShouldBe(session.Id);
        NoFixEndedCard();

        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem();
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnEndedFixerWhoseLastTurnDiedOnANonLimitApiErrorIsResumedOnceThenTheCardIsRaised()
    {
        var said = ResumesRecorded();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var session = Fixer(SessionState.Ended) with { ApiError = "overloaded_error", LastTurnEnd = "overloaded_error" };
        _state.PutSession(session);

        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem().ShouldBe(session.Id);

        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem();
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFixerTheLedgerRecordsAsCrashedIsResumedOnceLikeAFinishedOneNotTreatedAsStoppedOnPurpose()
    {
        var said = ResumesRecorded();
        var ledger = new Pilot.Node.Sessions.SessionLedger();
        _reviews.Ledger = ledger;
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        var session = Fixer(SessionState.Ended);
        _state.PutSession(session);
        ledger.Adopt(session);
        ledger.Stopped([session.Id], SessionEndReasons.Crashed, "claude");

        await _reviews.SweepAsync(Ct);

        said.ShouldHaveSingleItem().ShouldBe(session.Id);
        NoFixEndedCard();
    }

    [Fact]
    public async Task OnceTheLimitHasLiftedAnEndedFixerIsResumedOnceThenTheCardIsRaised()
    {
        var said = ResumesRecorded();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutSession(Fixer(SessionState.Ended));
        OpenLimit();
        await _reviews.SweepAsync(Ct);
        said.ShouldBeEmpty();
        NoFixEndedCard();

        LiftLimit();
        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem();
        NoFixEndedCard();

        // Ended again after its one resume: the card, as before.
        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem();
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFixerPausedByALimitLiftedBeforeItsStoredResetIsResumedOnceThenTheCardIsRaised()
    {
        var said = ResumesRecorded();
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        OpenLimit();
        var reset = _outage.LimitUntil.ShouldNotBeNull();
        // The fixer's own row names the limit's reset, still ahead when the limit is lifted (another login, pilot node lift-limit).
        var session = Fixer(SessionState.Ended) with { ApiError = "usage_limit_reached", ApiErrorResetsAt = reset, LastTurnEnd = "usage_limit_reached" };
        _state.PutSession(session);
        await _reviews.SweepAsync(Ct);
        said.ShouldBeEmpty();
        NoFixEndedCard();

        LiftLimit();
        _clock.GetUtcNow().ShouldBeLessThan(reset);
        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem().ShouldBe(session.Id);
        NoFixEndedCard();

        await _reviews.SweepAsync(Ct);
        said.ShouldHaveSingleItem();
        _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AReviewStartWhileTheLimitIsOpenWaitsWithAHandledLineNamingTheResetAndStartsOnASweepAfterIt()
    {
        OpenLimit();

        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        _workers.Started.ShouldBeEmpty();
        var line = _state.Cards().Where(c => c.Kind == PrReviews.WaitingKind).ShouldHaveSingleItem();
        line.Bin.ShouldBe(CardBin.Handled);
        (line.Detail ?? "").ShouldContain("usage limit");

        // Still open: asked again by the sweep, said once, nothing started.
        await _reviews.SweepAsync(Ct);
        _workers.Started.ShouldBeEmpty();
        _state.Cards().Count(c => c.Kind == PrReviews.WaitingKind).ShouldBe(1);

        LiftLimit();
        await _reviews.SweepAsync(Ct);
        _workers.Started.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFixItStartWhileTheLimitIsOpenWaitsAndStartsOnASweepAfterTheReset()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Fixers.ShouldHaveSingleItem();
        _state.PutPrReview(Row with { Fixer = null, FixerJob = null, FixWorktree = null, FixWorktreeBorrowed = null, FixDetached = null, FixResumedWork = null });
        var before = Fixers.Length;
        OpenLimit();

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(before);
        _state.Cards().Where(c => c.Kind == PrReviews.WaitingKind).ShouldHaveSingleItem().Bin.ShouldBe(CardBin.Handled);

        LiftLimit();
        await _reviews.SweepAsync(Ct);
        Fixers.Length.ShouldBe(before + 1);
    }

    [Fact]
    public async Task TheNodePressesNoFixItOnAFixEndedCardWhileTheLimitIsOpen()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        _state.PutSession(Fixer(SessionState.Ended));
        // No resume path and the limit closed: the card is raised.
        await _reviews.SweepAsync(Ct);
        var card = _state.Cards(openOnly: true).Where(c => c.Kind == PrReviews.FixEndedKind).ShouldHaveSingleItem();
        var ran = new List<CommandRequest>();
        var press = new NodePress(_state, (command, _) =>
        {
            ran.Add(command);
            return Task.FromResult(new CommandResult { Ok = true, Verb = command.Verb, Target = command.Target, Who = "node", Seq = 1 });
        }, _clock)
        {
            WhyNoFixer = (pr, cancellationToken) => _reviews.WhyNodeNoFixerAsync(pr, cancellationToken),
        };

        OpenLimit();
        (await press.PressAsync(Ct)).ShouldBe(0);
        ran.ShouldBeEmpty();

        LiftLimit();
        (await press.PressAsync(Ct)).ShouldBe(1);
        ran.ShouldHaveSingleItem().Target.ShouldContain(card.Id.ToString());
    }
}
