using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A fixer that ends on purpose (pilot #2100) says so with <c>review end-fix</c>: the node ends it once its turn is over, raises no
/// pr-fix-ended card and starts no fixer by itself at that head, and leaves one Handled line with the reason. All on the model git and a
/// fake GitHub, save the superseded case, whose patch is git's.
/// </summary>
public sealed class FixerStatedEndTests : PrFixTestsBase
{
    private const string Reason = "the author is fixing it";

    private void Commit(string message) =>
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "--allow-empty", "-m", message);

    private async Task<PrReviewRow> StartedAsync()
    {
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        Fixers.ShouldHaveSingleItem();
        return Row;
    }

    private async Task SayEndAsync(params string[] args)
    {
        var said = await Run(Verbs.EndFix, "acme/widget#7", Row.Fixer.ShouldNotBeNull(), args.Length > 0 ? args : [Reason]);
        said.Error.ShouldBeNull();
    }

    private void TurnOver(SessionState state = SessionState.Ended) => _state.PutSession(FixerSession(state) with { LastResponseAt = _clock.GetUtcNow() });

    private CardRow OnPurpose() => _state.Cards().Where(c => c.Kind == PrReviews.FixEndedOnPurposeKind).ShouldHaveSingleItem();

    private void NoEndedCard() => _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind || c.Kind == PrReviews.NoFixerKind);

    private Task<CommandResult> WatchtowersFix() =>
        _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = "pr/acme/widget#7", Args = [], Who = "du1-watchtower", Autopilot = true }, Ct);

    [Theory]
    [InlineData(SessionState.Ended)]
    [InlineData(SessionState.Idle)]
    public async Task AFixerThatSaidItEndsIsEndedWithOneHandledLineAndNoEndedCard(SessionState state)
    {
        await StartedAsync();
        var resumed = new List<string>();
        _reviews.ResumeFixer = (id, _, _) => { resumed.Add(id); return Task.FromResult<string?>(null); };
        await SayEndAsync();

        // Still in its turn: nothing is done to it.
        _state.PutSession(FixerSession(SessionState.Working));
        await _reviews.SweepAsync(Ct);
        Row.Fixer.ShouldNotBeNull();

        TurnOver(state);
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        Row.FixRound.ShouldBe(1);
        resumed.ShouldBeEmpty();
        NoEndedCard();
        var card = OnPurpose();
        card.Kind.ShouldBe(PrReviews.FixEndedOnPurposeKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Detail.ShouldNotBeNull().ShouldContain(Reason);
        Directory.Exists(FixWorktree).ShouldBeFalse();
    }

    [Fact]
    public async Task NoFixerStartsAtThatHeadAndNothingRingsButAPersonsPressStartsOne()
    {
        await StartedAsync();
        await SayEndAsync();
        TurnOver();
        await _reviews.SweepAsync(Ct);

        (await _reviews.WhyNodeNoFixerAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain(Reason);
        (await WatchtowersFix()).Error.ShouldNotBeNull().ShouldContain(Reason);
        // A recheck: the same question, then the ring it makes of the answer.
        var why = (await _reviews.WhyNoFixerAsync(Seven, Row, Ct)).ShouldNotBeNull();
        why.ShouldContain(Reason);
        _reviews.RingNoFixer(Seven, Row, why);
        // And a re-review of the same head, with the same verdict.
        await Review("acme/widget#7", "changes", "README.md:1 wrong");
        await _reviews.SweepAsync(Ct);

        Fixers.Length.ShouldBe(1);
        NoEndedCard();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrReviews.FixOfferKind || c.Kind == PrReviews.FixFailedKind);

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        Fixers.Length.ShouldBe(2);
        Row.FixStatedEnd.ShouldBeNull();
        // The next fixer's brief gives why the one before pushed nothing, and nothing about superseded work.
        var brief = Fixers[^1].Brief.ShouldNotBeNull();
        brief.ShouldContain("ended its round on purpose at");
        brief.ShouldContain(Reason);
        brief.ShouldNotContain("said its work is superseded");
    }

    [Fact]
    public async Task ANewHeadIsReviewedAndItsChangesVerdictStartsAFixer()
    {
        await StartedAsync();
        await SayEndAsync();
        TurnOver();
        await _reviews.SweepAsync(Ct);
        SomeoneElsePushes("two");

        await Review("acme/widget#7", "changes", "README.md:1 wrong still");

        Fixers.Length.ShouldBe(2);
        Row.FixStatedEnd.ShouldBeNull();
    }

    [Fact]
    public async Task AnAuthorsPushBeforeTheSweepEndsItQuietly()
    {
        await StartedAsync();
        await SayEndAsync();
        SomeoneElsePushes("two");
        _state.PutSession(FixerSession(SessionState.Working));

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixHeadMovedKind);
        NoEndedCard();
        OnPurpose().Detail.ShouldNotBeNull().ShouldContain(Reason);
    }

    [Fact]
    public async Task ItsOwnPushAfterItSaidSoVoidsTheStatementAndIsReviewed()
    {
        await StartedAsync();
        await SayEndAsync();
        var head = FixerPushes("one");
        TurnOver();

        await _reviews.SweepAsync(Ct);

        Row.Head.ShouldBe(head);
        Row.State.ShouldBe(PrReviewState.Reviewing);
        Row.FixStatedEnd.ShouldBeNull();
        _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedOnPurposeKind);
    }

    [Fact]
    public async Task AnyOtherSessionOrNoReasonIsRefused()
    {
        var fixer = (await StartedAsync()).Fixer.ShouldNotBeNull();

        (await Run(Verbs.EndFix, "acme/widget#7", "controller", Reason)).Error.ShouldNotBeNull().ShouldContain(fixer);
        (await Run(Verbs.EndFix, "acme/widget#7", fixer)).Error.ShouldNotBeNull().ShouldContain("reason");
        (await Run(Verbs.EndFix, "acme/widget#7", fixer, Verbs.SupersededFlag)).Error.ShouldNotBeNull().ShouldContain("reason");
        Row.FixStatedEnd.ShouldBeNull();
    }

    [Fact]
    public async Task ADesignAnswerAskingForNoCodeIsRefused()
    {
        var fixer = (await StartedAsync()).Fixer.ShouldNotBeNull();
        _state.PutPrReview(Row with { DesignAnswer = "close it" });

        (await Run(Verbs.EndFix, "acme/widget#7", fixer, Reason)).Error.ShouldNotBeNull().ShouldContain("close");
        Row.FixStatedEnd.ShouldBeNull();
    }

    [Fact]
    public async Task CommitsLeftStayInTheWorktreeAndTheLineSaysHowToPushThem()
    {
        await StartedAsync();
        Commit("half a fix");
        await SayEndAsync();
        TurnOver();

        await _reviews.SweepAsync(Ct);

        Directory.Exists(FixWorktree).ShouldBeTrue();
        var detail = OnPurpose().Detail.ShouldNotBeNull();
        detail.ShouldContain(FixWorktree);
        detail.ShouldContain("half a fix");
        detail.ShouldContain("pilot review push-fix acme/widget#7");
        NoEndedCard();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the patch of superseded work is written by git itself
    public async Task SupersededWorkOffersNoPush()
    {
        RealGit();
        await StartedAsync();
        File.AppendAllText(Path.Combine(FixWorktree, "README.md"), "a fix nobody needs\n");
        PrOrigins.Git(FixWorktree, "add", "README.md");
        Commit("a fix nobody needs");
        await SayEndAsync(Verbs.SupersededFlag, "superseded by another PR");
        TurnOver();
        var log = new StringWriter();
        _reviews.Error = log;

        await _reviews.SweepAsync(Ct);

        Row.Fixer.ShouldBeNull(log.ToString());
        Directory.Exists(FixWorktree).ShouldBeFalse();
        OnPurpose().Detail.ShouldNotBeNull().ShouldContain("superseded by another PR");
        foreach (var card in _state.Cards())
        {
            (card.Title + card.Detail).ShouldNotContain("push-fix");
            card.Choices.ShouldNotContain(c => c.Verb == Verbs.PushFix);
        }
    }

    [Fact]
    public async Task TheResumeSaysHowToEndOnPurpose()
    {
        await StartedAsync();
        string? text = null;
        _reviews.ResumeFixer = (_, words, _) => { text = words; return Task.FromResult<string?>(null); };
        TurnOver();

        await _reviews.SweepAsync(Ct);

        text.ShouldNotBeNull().ShouldContain("pilot review end-fix acme/widget#7");
        text.ShouldContain("PR comment");
    }
}
