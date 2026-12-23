using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// An author's claim on a PR head (pilot #2100): <c>review claim</c>, or a verdict's <c>--author-fixing</c>, holds the fixer at that head until it
/// moves, the claim is given up or its time is past. All on the model git and a fake GitHub with the clock frozen, save the claim made while a
/// fixer works, whose patch is git's.
/// </summary>
public sealed class FixClaimTests : PrFixTestsBase
{
    private const string Author = "du1-author";
    private const string Why = "I am rewriting that method";

    public FixClaimTests() => _clock.Freeze();

    private Task<CommandResult> Claim(params string[] args) => Run(Verbs.ClaimPr, "acme/widget#7", Author, args.Length > 0 ? args : [Why]);

    private async Task<PrReviewRow> ReviewingAsync()
    {
        (await Run(Verbs.ReviewPr, "acme/widget#7", "controller")).Error.ShouldBeNull();
        return Row;
    }

    private Task<PrReviewRow> ChangesAsync(PrReviewRow row, params string[] flags) =>
        GiveVerdict(row, "acme/widget#7", "changes", [.. flags, "README.md:1 wrong"]);

    private async Task ClaimedAsync()
    {
        var row = await ReviewingAsync();
        (await Claim()).Error.ShouldBeNull();
        await ChangesAsync(row);
    }

    private CardRow[] ClaimLines() => [.. _state.Cards().Where(c => c.Kind == PrReviews.FixClaimedKind)];

    private void NoFixCard() => _state.Cards().ShouldNotContain(c => c.Kind == PrReviews.FixEndedKind || c.Kind == PrReviews.NoFixerKind
        || c.Kind == PrReviews.FixOfferKind || c.Kind == PrReviews.FixFailedKind || c.Kind == PrReviews.FixCappedKind);

    [Fact]
    public async Task AChangesVerdictAtAClaimedHeadStartsNoFixerAndLeavesOneLine()
    {
        await ClaimedAsync();
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        NoFixCard();
        var line = ClaimLines().ShouldHaveSingleItem();
        line.Kind.ShouldBe(PrReviews.FixClaimedKind);
        line.Bin.ShouldBe(CardBin.Handled);
        var detail = line.Detail.ShouldNotBeNull();
        detail.ShouldContain(Author);
        detail.ShouldContain(Why);
        detail.ShouldContain($"{_clock.GetUtcNow() + TimeSpan.FromHours(2):u}");
    }

    [Fact]
    public async Task TheSameForAVerdictGivenWithAuthorFixing()
    {
        var row = await ReviewingAsync();

        await ChangesAsync(row, Verbs.AuthorFixingFlag, "they said so on the PR");
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        NoFixCard();
        var detail = ClaimLines().ShouldHaveSingleItem().Detail.ShouldNotBeNull();
        detail.ShouldContain(row.Reviewer);
        detail.ShouldContain("they said so on the PR");
        Row.FixClaim.ShouldNotBeNull().Head.ShouldBe(row.Head);
    }

    [Fact]
    public async Task AuthorFixingGoesWithChangesOnly()
    {
        var row = await ReviewingAsync();

        (await Run(Verbs.PrVerdict, "acme/widget#7", row.Reviewer, "approve", "Fine.", Verbs.AuthorFixingFlag, "said so")).Error.ShouldNotBeNull().ShouldContain("changes");
        (await Run(Verbs.PrVerdict, "acme/widget#7", row.Reviewer, "changes", "Wrong.", Verbs.AuthorFixingFlag)).Error.ShouldNotBeNull().ShouldContain("why");
        Row.FixClaim.ShouldBeNull();
    }

    [Fact]
    public async Task TheNodesPressTheWatchtowerAndARecheckStartNoneAndRingNone()
    {
        await ClaimedAsync();

        (await _reviews.WhyNodeNoFixerAsync(Seven, Ct)).ShouldNotBeNull().ShouldContain(Author);
        var watchtower = await _reviews.RunAsync(new CommandRequest { Verb = Verbs.FixPr, Target = "pr/acme/widget#7", Args = [], Who = "du1-watchtower", Autopilot = true }, Ct);
        watchtower.Error.ShouldNotBeNull().ShouldContain(Author);
        var why = (await _reviews.WhyNoFixerAsync(Seven, Row, Ct)).ShouldNotBeNull();
        _reviews.RingNoFixer(Seven, Row, why);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldBeEmpty();
        NoFixCard();
    }

    [Fact]
    public async Task TheNextHeadIsReviewedAndItsChangesVerdictStartsAFixer()
    {
        await ClaimedAsync();
        SomeoneElsePushes("two");

        await Review("acme/widget#7", "changes", "README.md:1 wrong still");

        Fixers.ShouldHaveSingleItem();
        Row.FixClaim.ShouldBeNull();
    }

    [Fact]
    public async Task UnclaimStartsTheFixerAtTheUnchangedHead()
    {
        await ClaimedAsync();

        (await Run(Verbs.UnclaimPr, "acme/widget#7", Author)).Error.ShouldBeNull();

        Fixers.ShouldHaveSingleItem();
        Row.FixClaim.ShouldBeNull();
        ClaimLines().Length.ShouldBe(2);
        (await Run(Verbs.UnclaimPr, "acme/widget#7", Author)).Error.ShouldNotBeNull().ShouldContain("not claimed");
    }

    [Fact]
    public async Task TheTimeRunningOutStartsTheFixer()
    {
        var row = await ReviewingAsync();
        (await Claim(Verbs.ForFlag, "90m", Why)).Error.ShouldBeNull();
        await ChangesAsync(row);

        _clock.Advance(TimeSpan.FromMinutes(89));
        await _reviews.SweepAsync(Ct);
        Fixers.ShouldBeEmpty();

        _clock.Advance(TimeSpan.FromMinutes(1));
        await _reviews.SweepAsync(Ct);
        await _reviews.SweepAsync(Ct);

        Fixers.ShouldHaveSingleItem();
        Row.FixClaim.ShouldBeNull();
        ClaimLines().Length.ShouldBe(2);
    }

    [Fact]
    public async Task AClaimMadeAgainMovesTheTimeAndTwelveHoursIsTheMost()
    {
        await ReviewingAsync();
        (await Claim()).Error.ShouldBeNull();
        _clock.Advance(TimeSpan.FromHours(1));

        (await Claim(Verbs.ForFlag, "12h", Why)).Error.ShouldBeNull();
        Row.FixClaim.ShouldNotBeNull().Until.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromHours(12));
        (await Claim(Verbs.ForFlag, "13h", Why)).Error.ShouldNotBeNull().ShouldContain("12");
        (await Claim(Verbs.ForFlag, "soon")).Error.ShouldNotBeNull().ShouldContain("soon");
    }

    [Fact]
    public async Task APersonsFixItGoesThroughAndEndsTheClaim()
    {
        await ClaimedAsync();

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldBeNull();

        Fixers.ShouldHaveSingleItem();
        Row.FixClaim.ShouldBeNull();
    }

    [Fact]
    public async Task AClaimIsRefusedWhereItSaysNothing()
    {
        (await Claim()).Error.ShouldNotBeNull().ShouldContain("no review");

        var row = await ReviewingAsync();
        (await Run(Verbs.ClaimPr, "acme/widget#7", row.Reviewer, Why)).Error.ShouldNotBeNull().ShouldContain(Verbs.AuthorFixingFlag);
        var head = SomeoneElsePushes("two");
        var refused = (await Claim()).Error.ShouldNotBeNull();
        refused.ShouldContain("comes next");
        refused.ShouldContain(CommitRefs.Short(head));

        _state.PutFlight(new FlightRow
        {
            Code = "WID1", Repo = "widget", RepoPath = WidgetClone, Issue = 1, Branch = "feature/seven", Worktree = Path.Combine(_root, "plane-WID1"),
            Base = "main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 7, PullRequestUrl = "https://github.com/acme/widget/pull/7",
        });
        (await Claim()).Error.ShouldNotBeNull().ShouldContain("flight owns");
        Row.FixClaim.ShouldBeNull();
    }

    [Fact]
    public async Task TheWatchtowerOnItsOwnAndAFlightsSessionAreRefused()
    {
        var row = await ReviewingAsync();
        foreach (var verb in new[] { Verbs.ClaimPr, Verbs.UnclaimPr })
        {
            var command = new CommandRequest { Verb = verb, Target = "pr/acme/widget#7", Args = [], Who = "du1-watchtower", Agent = true };
            Standing.Of(command, _state, "du1-watchtower").Refusal(command, _state).ShouldNotBeNull();
            var reviewer = command with { Who = row.Reviewer };
            Standing.Of(reviewer, _state, "du1-watchtower").Refusal(reviewer, _state).ShouldNotBeNull();
            var author = command with { Who = Author };
            Standing.Of(author, _state, "du1-watchtower").Refusal(author, _state).ShouldBeNull();
        }
    }

    [Fact]
    public async Task TheClaimIsStoredSoItSurvivesARestartAndStatusShowsIt()
    {
        await ClaimedAsync();

        var restarted = new NodeState(_journal, _clock);
        var stored = restarted.PrReviews().ShouldHaveSingleItem().FixClaim.ShouldNotBeNull();
        stored.By.ShouldBe(Author);
        stored.Why.ShouldBe(Why);

        var snapshot = new SnapshotEvent { Seq = 1, At = _clock.GetUtcNow(), Stream = "s", Notes = [], Cards = [], Sessions = [], PrReviews = [Row] };
        PilotCommand.Status(snapshot).ShouldContain($"claimed by {Author} until");
        StatusMarkdown.Build(snapshot).ShouldContain($"claimed by {Author} until");
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the patch of the stopped fixer's work is written by git itself
    public async Task AClaimMadeWhileAFixerWorksStopsItKeepsItsWorkAndPushesNothing()
    {
        RealGit();
        var row = await ReviewingAsync();
        await ChangesAsync(row);
        Fixers.ShouldHaveSingleItem();
        File.AppendAllText(Path.Combine(FixWorktree, "README.md"), "half a fix\n");
        PrOrigins.Git(FixWorktree, "add", "README.md");
        PrOrigins.Git(FixWorktree, "-c", "user.name=fixer", "-c", "user.email=fixer@example.com", "commit", "-q", "-m", "half a fix");
        var head = _github.Prs["acme/widget#7"].Head;
        var log = new StringWriter();
        _reviews.Error = log;

        (await Claim()).Error.ShouldBeNull(log.ToString());

        Row.Fixer.ShouldBeNull(log.ToString());
        Directory.Exists(FixWorktree).ShouldBeFalse();
        var patch = Row.FixCarriedPatch.ShouldNotBeNull(log.ToString());
        File.ReadAllText(patch).ShouldContain("half a fix");
        ClaimLines().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain(patch);
        PrOrigins.Git(Path.Combine(_root, "github", "widget.git"), "rev-parse", "refs/heads/feature/seven").Trim().ShouldBe(head);

        (await Run(Verbs.UnclaimPr, "acme/widget#7", Author)).Error.ShouldBeNull();

        Fixers.Length.ShouldBe(2);
        var brief = Fixers[^1].Brief.ShouldNotBeNull();
        brief.ShouldContain(patch);
        brief.ShouldNotContain("said its work is superseded");
        // Off the local branch, which still holds the commit the patch carries.
        PrOrigins.Git(FixWorktree, "rev-parse", "HEAD").Trim().ShouldBe(head);
    }

    [Fact]
    public async Task ARefusedPressLeavesTheClaimAndTheStatement()
    {
        await ClaimedAsync();
        SomeoneElsePushes("two");

        (await Run(Verbs.FixPr, "acme/widget#7", "controller")).Error.ShouldNotBeNull().ShouldContain("head");

        Row.FixClaim.ShouldNotBeNull().By.ShouldBe(Author);
    }
}
