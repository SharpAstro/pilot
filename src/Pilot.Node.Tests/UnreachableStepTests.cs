using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A flight's next step that finds GitHub unreachable waits and asks again at every sweep (#1934): no miss counted, no latch, no card; the
/// flight's line says it waits; one card about the node says an outage that goes on. A real refusal still rings at its second miss.
/// Driven through AdvanceAllAsync, in memory, on a shifted clock; no process and no wall-clock wait.
/// </summary>
public sealed class UnreachableStepTests : LegCommanderTestsBase
{
    private const string PrHead = "cafe0000aaaabbbbccccdddd";
    private const string PrUrl = "https://github.com/x/tianwen/pull/63";
    private const string Down = "error connecting to api.github.com";

    private static readonly GitHubUnreachableException Unreachable = new("gh could not turn auto-merge off on #63: error connecting to api.github.com");

    private readonly GitHubReach _reach;

    public UnreachableStepTests()
    {
        _legs.Models = new RoleModels(new NodeSettings());
        _legs.GhBudget = new GhBudget(_clock);
        _reach = new GitHubReach(_clock);
        _legs.GitHubReach = _reach;
    }

    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    private FlightRow Flight() => _state.Flights().Single();

    private async Task PrOpenNextLegPlanned()
    {
        await FlightWithTwoLegs();
        _state.PutLeg(L("parser") with { State = LegState.Done });
        _state.PutFlight(Flight() with
        {
            PullRequest = 63, PullRequestUrl = PrUrl,
            Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-tia1-review", ReviewedHead = PrHead, StartedAt = DateTimeOffset.UtcNow },
        });
        _github.Pr = GhAnswers.PullRequestByBranch(number: 63, head: PrHead, url: PrUrl);
    }

    // One sweep, with the armed read the start's guard asks first (each ask uses one).
    private async Task Sweep()
    {
        _github.AutoMergeArmed.Enqueue((63, PrHead, "squash"));
        await _legs.AdvanceAllAsync(Ct);
    }

    [Fact]
    public async Task AStartMetByTheOutageWaitsSweepAfterSweepWithNoMissAndNoCardAndTakesTheStepOnceGitHubAnswers()
    {
        await PrOpenNextLegPlanned();
        _reach.Saw(1, Down);
        _github.DisarmFailure = Unreachable;
        var first = _clock.GetUtcNow();

        await Sweep();
        var since = Flight().GitHubAwaySince.ShouldNotBeNull();
        since.ShouldBeGreaterThanOrEqualTo(first);
        for (var i = 0; i < 4; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(2));
            await Sweep();
        }

        L("render").State.ShouldBe(LegState.Planned);
        StepCards().ShouldBeEmpty();
        _legs.MissedOnceOf("TIA1").ShouldBeNull();
        Flight().GitHubAwaySince.ShouldBe(since);

        // GitHub answers: the first sweep after takes the step, and the line stops saying it waits.
        _github.DisarmFailure = null;
        _reach.Saw(0, "");
        await Sweep();

        (L("render").State != LegState.Planned || L("render").Validation != LegValidation.None).ShouldBeTrue();
        Flight().GitHubAwaySince.ShouldBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheLineSaysTheFlightWaitsForGitHubAndSinceWhenForAPlannedLegAndAHoldingFlight()
    {
        await PrOpenNextLegPlanned();
        _reach.Saw(1, Down);
        _github.DisarmFailure = Unreachable;
        await Sweep();
        var since = Flight().GitHubAwaySince.ShouldNotBeNull();

        var legs = _state.Legs("TIA1");
        var line = FlightPlaces.Describe(Flight(), legs, TimeZoneInfo.Utc, _clock.GetUtcNow());
        line.WaitsFor.ShouldBe("waiting for GitHub to be reachable");
        // The clock is real time shifted, so a run near midnight UTC crosses into the next day and the line then
        // carries the date too (FlightPlaces.Time); expect the form it picks.
        var sinceFormat = since.UtcDateTime.Date == _clock.GetUtcNow().UtcDateTime.Date ? "HH:mm" : "yyyy-MM-dd HH:mm";
        line.Since.ShouldBe(since.UtcDateTime.ToString(sinceFormat, System.Globalization.CultureInfo.InvariantCulture));

        // In a holding pattern too (PIL1776's case): the wait for GitHub is said, not the holding.
        var holding = Flight() with { Holding = new FlightHolding { Reason = "the review notes are being made", Since = since.AddMinutes(-5) } };
        FlightPlaces.Describe(holding, legs, TimeZoneInfo.Utc, _clock.GetUtcNow()).WaitsFor.ShouldBe("waiting for GitHub to be reachable");

        // Once the step goes it is no longer said.
        _github.DisarmFailure = null;
        _reach.Saw(0, "");
        await Sweep();
        FlightPlaces.Describe(Flight(), _state.Legs("TIA1"), TimeZoneInfo.Utc, _clock.GetUtcNow()).WaitsFor.ShouldNotBe("waiting for GitHub to be reachable");
    }

    [Fact]
    public async Task AStepThatKeepsComingBackUnreachableWhileGitHubAnswersOtherCallsCountsAsAMissAndRingsAtTheSecond()
    {
        await PrOpenNextLegPlanned();
        _reach.Saw(1, Down);
        _github.DisarmFailure = Unreachable;
        await Sweep();
        _legs.MissedOnceOf("TIA1").ShouldBeNull();

        // A long outage of this step alone: GitHub answered another call since, so the step's own trouble counts like any refusal.
        _clock.Advance(GitHubReach.LongOutage + TimeSpan.FromMinutes(1));
        _reach.Saw(0, "");
        await Sweep();
        _legs.MissedOnceOf("TIA1").ShouldNotBeNull();
        StepCards().ShouldBeEmpty();

        await Sweep();
        StepCards().ShouldHaveSingleItem().Title.ShouldBe("TIA1 could not start render");
    }

    [Fact]
    public async Task AStepThatIsUnreachableForLongWithNoAnswerFromGitHubAtAllStillWaits()
    {
        await PrOpenNextLegPlanned();
        _reach.Saw(1, Down);
        _github.DisarmFailure = Unreachable;
        await Sweep();

        _clock.Advance(GitHubReach.LongOutage + TimeSpan.FromMinutes(5));
        await Sweep();
        await Sweep();

        _legs.MissedOnceOf("TIA1").ShouldBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARealRefusalWithAnHttpStatusStillRingsAtItsSecondMiss()
    {
        await PrOpenNextLegPlanned();
        _github.DisarmFails = "HTTP 500: Internal Server Error (https://api.github.com/graphql)";

        await Sweep();
        StepCards().ShouldBeEmpty();
        Flight().GitHubAwaySince.ShouldBeNull();
        await Sweep();

        StepCards().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("will not try again by itself");
    }

    [Fact]
    public async Task ALongOutageNoFlightWaitsForRaisesNoCard()
    {
        _reach.Saw(1, Down);
        _clock.Advance(GitHubReach.LongOutage + TimeSpan.FromMinutes(1));

        await _legs.AdvanceAllAsync(Ct);

        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task TwoFlightsWaitingThroughALongOutageMakeOneCardTheNodeClosesWhenGitHubAnswers()
    {
        await PrOpenNextLegPlanned();
        var one = Flight();
        _state.PutFlight(one with { Code = "TIA2", Issue = 2, Branch = "flight/tia2", Worktree = Path.Combine(_root, "tia2"), PullRequest = null, PullRequestUrl = null, Review = null });
        var since = _clock.GetUtcNow();
        foreach (var f in _state.Flights())
        {
            _state.PutFlight(f with { GitHubAwaySince = since });
        }
        _reach.Saw(1, Down);
        var down = _reach.DownSince.ShouldNotBeNull();

        // Short of the long outage: no card.
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards().Where(c => c.Kind == LegCommander.GitHubUnreachableKind).ShouldBeEmpty();

        _clock.Advance(GitHubReach.LongOutage + TimeSpan.FromMinutes(1));
        foreach (var f in _state.Flights())
        {
            _state.PutFlight(f with { GitHubAwaySince = since });
        }
        await _legs.AdvanceAllAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);

        var card = _state.Cards().Where(c => c.Kind == LegCommander.GitHubUnreachableKind).ShouldHaveSingleItem();
        (card.Bin, card.Subject, card.State).ShouldBe((CardBin.ForYou, Verbs.NodeTarget, CardState.Open));
        card.Summary.ShouldNotBeNull().ShouldContain("githubstatus.com");
        card.Summary.ShouldContain(down.UtcDateTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        card.Summary.ShouldContain("go on by themselves");
        _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ShouldBeEmpty();

        // A restarted node that has seen no answer yet does not close it.
        _legs.GitHubReach = new GitHubReach(_clock);
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards().Single(c => c.Kind == LegCommander.GitHubUnreachableKind).State.ShouldBe(CardState.Open);

        // GitHub answers: the card closes.
        _legs.GitHubReach = _reach;
        _clock.Advance(TimeSpan.FromSeconds(1));
        _reach.Saw(0, "");
        await _legs.AdvanceAllAsync(Ct);
        _state.Cards().Single(c => c.Kind == LegCommander.GitHubUnreachableKind).State.ShouldBe(CardState.Closed);
    }
}

/// <summary>
/// The same wait on the steps that need a flight's PR and review: an open-pr that GitHub cannot be reached for, and an unread head whose
/// push meets the outage (#1934). In memory, no process.
/// </summary>
public sealed class UnreachableStepTestsOfOpenPrAndUnreadHead : ReviewTestsBase
{
    private const string Down = "error connecting to api.github.com";

    private readonly GitHubReach _reach;

    public UnreachableStepTestsOfOpenPrAndUnreadHead()
    {
        _legs.GhBudget = new GhBudget(_clock);
        _reach = new GitHubReach(_clock);
        _legs.GitHubReach = _reach;
    }

    private CardRow[] StepCards() => [.. _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind)];

    [Fact]
    public async Task AnOpenPrMetByTheOutageIsAskedAgainEverySweepWithNoMissNoCardAndOpensOnTheFirstSweepAfterGitHubAnswers()
    {
        var flight = await NewFlight("401", "parser");
        NodeAdvances();
        _reach.Saw(1, Down);
        _github.CreateThrows = new GitHubUnreachableException("gh could not open flight/x's PR: error connecting to api.github.com");
        await Fly(flight, "parser");
        var code = flight.Code;
        F(code).PullRequest.ShouldBeNull();
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await _legs.AdvanceAllAsync(Ct);
        }

        StepCards().ShouldBeEmpty();
        _legs.MissedOnceOf(code).ShouldBeNull();
        F(code).GitHubAwaySince.ShouldNotBeNull();
        F(code).PullRequest.ShouldBeNull();
        // The open asked by hand: a gh open that cannot connect says that GitHub cannot be reached and the node asks again, with gh's words kept.
        // GitHub answered a read meanwhile, so the push guard passes and the open itself is what fails.
        _reach.Saw(0, "");
        var byHand = await Run(Verbs.OpenPr, Verbs.FlightTarget(code), "controller");
        byHand.Way.ShouldBe(RefusalWays.Unreachable);
        var said = byHand.Error.ShouldNotBeNull();
        said.ShouldContain("error connecting to api.github.com");
        said.ShouldContain("GitHub cannot be reached");
        said.ShouldContain("asks again");

        _github.CreateThrows = null;
        _reach.Saw(0, "");
        await _legs.AdvanceAllAsync(Ct);

        F(code).PullRequest.ShouldNotBeNull();
        F(code).GitHubAwaySince.ShouldBeNull();
        StepCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUnreadHeadWhoseGuardMetTheOutageWaitsWithNoMissNoCardAndNoQueuedWriteAndStartsTheReviewerOnceGitHubAnswers()
    {
        var flight = await NewFlight("401", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        var code = flight.Code;
        _state.PutLeg(_state.Legs(code).Single() with { ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        (await Run(Verbs.Review, $"flight/{code}", Reviewer(code), "changes", "fix it")).Ok.ShouldBeTrue();
        NodeAdvances();
        var read = Git(flight.Worktree, "rev-parse", "HEAD");
        _state.PutFlight(F(code) with { Review = F(code).Review.ShouldNotBeNull() with { ReviewedHead = read } });
        File.WriteAllText(Path.Combine(flight.Worktree, "later.txt"), "more\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "later");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");

        _github.ArmedUnknown = true;
        _reach.Saw(1, Down);
        var started = _workers.Started.Count;
        var queued = F(code).Queued;

        for (var i = 0; i < 4; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(2));
            await _legs.AdvanceAllAsync(Ct);
        }

        StepCards().ShouldBeEmpty();
        _legs.MissedOnceOf(code).ShouldBeNull();
        var since = F(code).GitHubAwaySince.ShouldNotBeNull();
        var line = FlightPlaces.Describe(F(code), _state.Legs(code), TimeZoneInfo.Utc, _clock.GetUtcNow());
        line.WaitsFor.ShouldBe("waiting for GitHub to be reachable");
        // The clock is real time shifted, so a run near midnight UTC crosses into the next day and the line then
        // carries the date too (FlightPlaces.Time); expect the form it picks.
        var sinceFormat = since.UtcDateTime.Date == _clock.GetUtcNow().UtcDateTime.Date ? "HH:mm" : "yyyy-MM-dd HH:mm";
        line.Since.ShouldBe(since.UtcDateTime.ToString(sinceFormat, System.Globalization.CultureInfo.InvariantCulture));
        F(code).Queued.ShouldBe(queued);
        _workers.Started.Count.ShouldBe(started);
        F(code).Review.ShouldNotBeNull().ReviewedHead.ShouldBe(read);

        _github.ArmedUnknown = false;
        _reach.Saw(0, "");
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, code);

        StepCards().ShouldBeEmpty();
        F(code).GitHubAwaySince.ShouldBeNull();
        _workers.Started.Count.ShouldBe(started + 1);
        F(code).Review.ShouldNotBeNull().ReviewedHead.ShouldBe(head);
    }

    private int ArmedReads() => _github.Reads.Where(r => r.Key.Call == nameof(IGitHub.AutoMergeArmedAsync)).Sum(r => r.Value);

    // GitHub is down for the guard that takes the merge back: its armed read, the last of its reads, has no answer.
    private void GoesDown()
    {
        _github.Queue = GhAnswers.MergeQueue("idle", _github.PrOrThrow.Head);
        _github.ArmedUnknown = true;
        _reach.Saw(1, Down);
    }

    private void Answers()
    {
        _github.ArmedUnknown = false;
        _reach.Saw(0, "");
    }

    [Fact]
    public async Task AFindingsRoundWhoseSendMeetsTheOutageIsKeptWithItsFindingsAndSentOnceGitHubAnswers()
    {
        // One flight per repo: TIA2's flying leg holds it, so the round TIA1's review asks for waits and the sweep sends it.
        const string findings = "## Blocking\n- the parser drops a token";
        var settings = NodeSettings.With(new NodeSettings(), "opus-cap", ["0"]).Settings.ShouldNotBeNull();
        _legs.Models = new RoleModels(NodeSettings.With(settings, "one-flight-per-repo", ["on"]).Settings.ShouldNotBeNull());
        var flight = await NewFlight("1", "parser");
        var code = flight.Code;
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(code), "controller")).Error.ShouldBeNull();
        var other = await NewFlight("2", "other");
        var holds = _state.Legs(other.Code).Single();
        _state.PutLeg(holds with { State = LegState.Flying, Worker = "du1-tia2-other", StartedAt = DateTimeOffset.UtcNow });
        (await Run(Verbs.Review, Verbs.FlightTarget(code), Reviewer(code), "changes", findings)).Error.ShouldBeNull();
        F(code).Queued.ShouldNotBeNull();

        // TIA2 lands during an outage, so nothing else takes the repo: admission lets the round go, and taking the merge back is what cannot
        // reach GitHub.
        _state.PutLeg(holds with { State = LegState.Done });
        _state.PutFlight(F(other.Code) with { State = FlightState.Landed });
        GoesDown();
        var reads = ArmedReads();
        for (var i = 0; i < 3; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(1));
            await _legs.AdvanceAllAsync(Ct);

            ArmedReads().ShouldBeGreaterThan(reads, "each sweep sends the round again");
            reads = ArmedReads();
            var parser = _state.Legs(code).Single();
            (parser.State, parser.GoArounds).ShouldBe((LegState.Done, 0));
            Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
            StepCards().ShouldBeEmpty();
            _legs.MissedOnceOf(code).ShouldBeNull();
        }

        Answers();
        await _legs.AdvanceAllAsync(Ct);
        await Started(_legs, code);

        _state.Legs(code).Single().State.ShouldBe(LegState.Flying);
        _state.Legs(code).Single().GoArounds.ShouldBe(1);
        // Said as a findings round: its findings were kept with the command.
        _state.Cards().Count(c => c.Kind == LegCommander.NodeFixRoundKind).ShouldBe(1);
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
    }

    [Fact]
    public async Task AReviewNotesPlanThatMeetsTheOutageTellsNobodyAndIsMadeAtTheFirstLookGitHubAnswers()
    {
        NodeAdvances();
        var flight = await NewFlight("501", "parser");
        var code = flight.Code;
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(code), "controller")).Error.ShouldBeNull();
        var checks = new PrChecks(_state, _github, _clock, _flights, _legs) { WatchtowerLive = () => true };
        bool Planned() => _state.Legs(code).Any(l => l.Name.StartsWith(LegCommander.ReviewNotesLeg, StringComparison.Ordinal));
        GoesDown();

        (await Run(Verbs.Review, Verbs.FlightTarget(code), Reviewer(code), "pass", "Checked.\n\n## Not blocking\n- rename `x` to `count`")).Error.ShouldBeNull();
        for (var i = 0; i < 3; i++)
        {
            Planned().ShouldBeFalse();
            F(code).Holding.ShouldNotBeNull().By.ShouldBe("node");
            Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
            StepCards().ShouldBeEmpty();
            _legs.MissedOnceOf(code).ShouldBeNull();
            var reads = ArmedReads();
            _clock.Advance(TimeSpan.FromMinutes(1));
            await checks.LookAsync(Ct);
            ArmedReads().ShouldBeGreaterThan(reads, "each look asks for the plan again");
        }

        Answers();
        await checks.LookAsync(Ct);

        Planned().ShouldBeTrue();
        Open().ShouldNotContain(c => c.Kind == LegCommander.NotesUnmadeKind);
    }

    // Merges from the given one on cannot reach GitHub.
    private void MergesUnreachableFrom(int nth)
    {
        var merges = 0;
        _github.OnCall = call => call == nameof(IGitHub.MergeAsync) && ++merges >= nth
            ? throw new GitHubUnreachableException("gh could not merge the PR: error connecting to api.github.com")
            : Task.CompletedTask;
    }

    [Theory]
    [InlineData(1, "rebase")]
    [InlineData(2, "squash")]
    public async Task ALandingThatMeetsTheOutageAtItsMergeOrAtItsSquashInsteadOfARebaseIsAskedAgainNeverRefused(int nth, string method)
    {
        if (nth == 2)
        {
            _github.MergeScript.Enqueue("GraphQL: This branch can't be rebased (mergePullRequest)");
        }
        MergesUnreachableFrom(nth);

        var outcome = await LegCommander.LandPrAsync(_github, "repo", 5, "abc1234", "rebase", Ct);

        outcome.Kind.ShouldBe(LandKind.RetryLater);
        outcome.Method.ShouldBe(method);
        outcome.Said.ShouldNotBeNull().ShouldContain("error connecting to api.github.com");
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMergeThatMeetsTheOutageRaisesNoCardAndLandsAtTheFirstLookGitHubAnswers()
    {
        var (flight, _) = await Passed("1");
        var code = flight.Code;
        _github.Checks = ChoiceStatus.Passing;
        MergesUnreachableFrom(1);

        (await Run(Verbs.Merge, Verbs.FlightTarget(code), "controller", _github.PrOrThrow.Head)).Error.ShouldBeNull();
        var checks = new PrChecks(_state, _github, _clock, _flights, _legs);
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        F(code).State.ShouldNotBe(FlightState.Landed);
        F(code).MergeWhenGreen.ShouldNotBeNull();
        LandingAnswers.NothingAsks(_state);
        _legs.MissedOnceOf(code).ShouldBeNull();

        _github.OnCall = null;
        await checks.LookAsync(Ct);

        _github.Merged.ShouldHaveSingleItem();
        LandingAnswers.NothingAsks(_state);
    }
}
