using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A reboot all the way through (#916): the request saves every session, the machine boots, a node made again on the same journal and data folder comes
/// up, and done starts each session once from its own file; a PR's fixer is due on its row, so that node starts it as well. In memory: fake launchers,
/// the git model, a clock the test moves.
/// </summary>
public sealed class RebootResumeTestsRestart : PrFixTestsBase
{
    private sealed record Node(NodeState State, FakeWorkers Workers, LegCommander Legs, PrReviews Reviews, LegWatch Watch, Watchtower Tower, RebootPrep Prep)
    {
        /// <summary>One round of every sweep the node runs.</summary>
        public async Task SweepAsync()
        {
            await Prep.TickAsync(Ct);
            await Legs.AdvanceAllAsync(Ct);
            await Watch.LookAsync(Ct);
            await Reviews.SweepAsync(Ct);
            await Tower.LookAsync(Ct);
        }
    }

    private string Folder => RebootPrep.FolderIn(_options.DataFolder);

    /// <summary>A node on the test's data folder: on <paramref name="state"/>, or come up afresh from the journal.</summary>
    private Node Made(NodeState? state = null, FakeWorkers? workers = null, PrReviews? reviews = null, Func<DateTimeOffset, DateTimeOffset?>? booted = null)
    {
        state ??= new NodeState(_journal, _clock);
        workers ??= new FakeWorkers();
        var hold = new RebootHold();
        var gate = new StartGate(state, _clock) { Reboot = hold };
        var planes = new Planes(_git);
        var legs = new LegCommander(state, workers, new FakeChecks(), _github, _git, planes, new FlightCommander(state, planes, _clock, workers, _github), _options, _clock) { Gate = gate, Models = new RoleModels(new NodeSettings()) };
        reviews ??= new PrReviews(state, workers, _github, _git, planes, new RepoCatalog(state, _options), _options, _clock) { SelfFinishGrace = TimeSpan.FromMilliseconds(1) };
        reviews.Gate = gate;
        var watch = new LegWatch(state, legs.RunAsync, _clock)
        {
            Gate = gate, StartedPlanner = legs.StartedPlanner, PlannerStarting = legs.PlannerStarting, LegsStarting = legs.LegsStarting, PlannerGateHeld = legs.PlannerGateHeld,
        };
        var tower = new Watchtower(state, workers, (command, _) => Task.FromResult(state.Complete(command, null)), _options, _clock) { Gate = gate };
        var prep = new RebootPrep(state, _clock, Folder, hold)
        {
            Say = (_, _, _) => Task.FromResult(true),
            EndKeepingJobs = (id, _, _) =>
            {
                state.PutSession(state.Sessions().Single(s => s.Id == id) with { State = SessionState.Ended });
                return Task.CompletedTask;
            },
            Restore = async (row, file, ct) =>
            {
                await legs.RebootSavedAsync(row, file, ct);
                await reviews.RebootSavedAsync(row, file, ct);
            },
            SetMaintenance = _ => { },
            BootedAfter = booted,
        };
        return new Node(state, workers, legs, reviews, watch, tower, prep);
    }

    private void Live(string id, string name, SessionRole role, string reason, string? flight = null, int? pr = null, string? repo = null) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = _root, Role = role, Flight = flight, Pr = pr, Repo = repo,
        ContextTokens = 1000, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = _clock.GetUtcNow().AddMinutes(-10), StartReason = reason,
    });

    private FlightRow Flight(string code)
    {
        var flight = new FlightRow
        {
            Code = code, Repo = "widget", RepoPath = WidgetClone, Issue = int.Parse(code[3..], System.Globalization.CultureInfo.InvariantCulture), Title = code, Branch = "flight/" + code.ToLowerInvariant(),
            Worktree = Path.Combine(WidgetClone, ".claude", "worktrees", code.ToLowerInvariant()), Base = "origin/main", State = FlightState.Flying, CreatedAt = _clock.GetUtcNow().AddHours(-1),
        };
        PrOrigins.Git(WidgetClone, "worktree", "add", "-q", "-b", flight.Branch, flight.Worktree, "origin/main");
        _state.PutFlight(flight);
        return flight;
    }

    private LegRow PutLeg(string flight, string name, int order, LegState state)
    {
        var leg = new LegRow { Flight = flight, Name = name, Order = order, Goal = "g", DoneWhen = "d", State = state, StartedAt = state == LegState.Planned ? null : _clock.GetUtcNow() };
        _state.PutLeg(leg);
        return leg;
    }

    // Every session writes its own file, with words only it has, and ends its turn.
    private void AllSave(Node node)
    {
        foreach (var expected in node.Prep.Sessions)
        {
            File.WriteAllText(expected.File, $"next step of {expected.Name}.");
            node.State.PutSession(node.State.Sessions().Single(s => s.Id == expected.SessionId) with { State = SessionState.Idle });
        }
    }

    private async Task FixerAtWork()
    {
        await Review("acme/widget#7", "changes", "README.md:1 hello is not a greeting");
        Fixers.ShouldHaveSingleItem();
        Live(Row.FixerJob.ShouldNotBeNull(), Row.Fixer.ShouldNotBeNull(), SessionRole.Fixer, SessionStartReasons.PrFix, pr: 7, repo: "widget");
    }

    private static PrReviewRow RowOn(Node node) => node.Reviews.Of(Seven).ShouldNotBeNull();

    [Fact]
    public async Task EachOfTheSevenKindsStartsOnceFromItsOwnFileOnTheNodeThatCameUpAfterTheReboot()
    {
        await FixerAtWork();
        (await Run(Verbs.ReviewPr, "acme/gadget#9", "controller")).Error.ShouldBeNull();
        var nine = _reviews.Of(new PrRef("acme", "gadget", 9)).ShouldNotBeNull();
        Live(nine.ReviewerJob.ShouldNotBeNull(), nine.Reviewer, SessionRole.Reviewer, SessionStartReasons.PrReview, pr: 9, repo: "gadget");
        var first = Made(_state, _workers, _reviews);

        // A flight each: its worker flying, its validator reading, its planner planning, its reviewer reviewing.
        var working = Flight("WID1");
        var parser = PutLeg("WID1", "parser", 1, LegState.Flying);
        _state.PutLeg(parser with { Worker = first.Legs.WorkerName(working, parser), WorkerJob = "w1", Validation = LegValidation.Go });
        Live("w1", first.Legs.WorkerName(working, parser), SessionRole.Worker, SessionStartReasons.LegLaunch, "WID1");
        var validating = Flight("WID2");
        PutLeg("WID2", "parser", 1, LegState.Done);
        var render = PutLeg("WID2", "render", 2, LegState.Planned);
        _state.PutLeg(render with { Validation = LegValidation.Pending, Validator = first.Legs.ValidatorName(validating, render), ValidatorJob = "v1" });
        Live("v1", first.Legs.ValidatorName(validating, render), SessionRole.Worker, SessionStartReasons.LegValidator, "WID2");
        Flight("WID3");
        Live("p1", "du1-wid3-plan", SessionRole.Planner, SessionStartReasons.Planner, "WID3");
        var reviewed = Flight("WID4");
        PutLeg("WID4", "parser", 1, LegState.Done);
        _github.PrOf[reviewed.Branch] = Pr("acme/widget", 41, PrOrigins.Git(reviewed.Worktree, "rev-parse", "HEAD"), "ada") with { HeadRef = reviewed.Branch };
        _state.PutFlight(reviewed with
        {
            PullRequest = 41, PullRequestUrl = "https://github.com/acme/widget/pull/41",
            Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "du1-wid4-review", ReviewerJob = "r1", StartedAt = _clock.GetUtcNow() },
        });
        Live("r1", "du1-wid4-review", SessionRole.Reviewer, SessionStartReasons.FlightReview, "WID4");
        Live("t1", "du1-watchtower", SessionRole.Watchtower, SessionStartReasons.WatchtowerStart);
        _clock.Freeze();

        await first.Prep.RequestAsync("seb", "Windows Update", Ct);
        first.Prep.Sessions.Count.ShouldBe(7);
        var saved = first.Prep.Sessions.ToDictionary(s => s.Name, s => s.File);
        saved.Values.Distinct().Count().ShouldBe(7, "each session has its own file");
        AllSave(first);
        await first.Prep.TickAsync(Ct);
        first.Prep.Ready.ShouldBeTrue(first.Prep.Status());
        var before = _workers.Started.Count;

        // The machine boots an hour later, and the node comes up on the same journal and data folder.
        _clock.Advance(TimeSpan.FromHours(1));
        var booted = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromMinutes(1));
        var next = Made(booted: _ => booted);
        await next.SweepAsync();
        next.Prep.Rebooted.ShouldBeTrue();
        next.Workers.Started.ShouldBeEmpty("nothing starts until done");

        next.Prep.Done("seb").Error.ShouldBeNull();
        await next.SweepAsync();
        await next.SweepAsync();

        _workers.Started.Count.ShouldBe(before, "the node before the reboot starts nothing more");
        next.Workers.Started.Select(s => s.Name).Order().ShouldBe(saved.Keys.Order(), "each of the seven, once");
        foreach (var start in next.Workers.Started)
        {
            start.Brief.ShouldContain($"next step of {start.Name}.", customMessage: start.Name);
            saved.Keys.Where(other => other != start.Name).ShouldAllBe(other => !start.Brief.Contains($"next step of {other}."), $"{start.Name} reads only its own file");
            File.Exists(RebootPrep.ReadPathOf(saved[start.Name])).ShouldBeTrue($"{start.Name}'s file is read");
        }
        next.State.Cards(openOnly: true).Where(c => c.Bin is CardBin.Ring or CardBin.ForYou).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFixerThatPushedAsItWasToldGoesOnFromItsOwnHeadInTheSameRoundWithNoCard(bool madeAgain)
    {
        await FixerAtWork();
        var node = Made(_state, _workers, _reviews);
        var round = Row.FixRound;
        await node.Prep.RequestAsync("seb", "", Ct);
        var pushed = FixerPushes("half of the fix");
        // A push moves the branch, which GitHub shows as the PR's head: the helper moves the PR's head alone.
        PrOrigins.Git(FixWorktree, "push", "-q", "origin", "HEAD:refs/heads/feature/seven");
        AllSave(node);
        await node.Prep.TickAsync(Ct);
        (Row.Fixer, Row.FixerDue).ShouldBe((null, true));
        await node.Reviews.SweepAsync(Ct);
        _workers.Started.Count(s => s.Name == "du1-fix-widget-7").ShouldBe(1, "nothing starts while the request stands");

        if (madeAgain)
        {
            node = Made();
        }
        node.Prep.Done("seb").Error.ShouldBeNull();
        await node.Reviews.SweepAsync(Ct);
        await node.Reviews.SweepAsync(Ct);

        var fixers = node.Workers.Started.Where(s => s.Name == "du1-fix-widget-7").ToList();
        fixers.Count.ShouldBe(madeAgain ? 1 : 2);
        fixers[^1].Brief.ShouldContain("next step of du1-fix-widget-7.");
        fixers[^1].Plane.ShouldBe("fix-widget-7");
        PrOrigins.Git(FixWorktree, "rev-parse", "HEAD").ShouldBe(pushed);
        var row = RowOn(node);
        (row.FixerDue, row.FixRound).ShouldBe((null, round));
        row.Fixer.ShouldBe("du1-fix-widget-7");
        node.State.Cards(openOnly: true).Where(c => c.Bin is CardBin.Ring or CardBin.ForYou).ShouldBeEmpty();

        // Listed and finished with no further push: what it pushed before the reboot is still reviewed.
        var job = row.FixerJob.ShouldNotBeNull();
        node.State.PutSession(node.State.Sessions().First(s => s.Role == SessionRole.Fixer) with { Id = job, SessionId = job + "-0000-4000-8000-000000000001", State = SessionState.Ended });
        await node.Reviews.SweepAsync(Ct);
        (RowOn(node).State, RowOn(node).Head, RowOn(node).Fixer).ShouldBe((PrReviewState.Reviewing, pushed, null));
    }

    [Fact]
    public async Task AHeadSomeoneElsePushedMeanwhileIsReviewedFirstWithNoCard()
    {
        await FixerAtWork();
        var node = Made(_state, _workers, _reviews);
        await node.Prep.RequestAsync("seb", "", Ct);
        AllSave(node);
        await node.Prep.TickAsync(Ct);
        var pushed = SomeoneElsePushes("another hand's change");

        node = Made();
        node.Prep.Done("seb").Error.ShouldBeNull();
        await node.Reviews.SweepAsync(Ct);

        var row = RowOn(node);
        (row.State, row.Head, row.FixerDue).ShouldBe((PrReviewState.Reviewing, pushed, null));
        node.Workers.Started.ShouldNotContain(s => s.Name == "du1-fix-widget-7");
        node.State.Cards(openOnly: true).Where(c => c.Bin is CardBin.Ring or CardBin.ForYou).ShouldBeEmpty();
    }

    [Fact]
    public async Task APrMergedWhileTheMachineWasDownNeedsNoFixer()
    {
        await FixerAtWork();
        var node = Made(_state, _workers, _reviews);
        await node.Prep.RequestAsync("seb", "", Ct);
        AllSave(node);
        await node.Prep.TickAsync(Ct);
        _github.Prs["acme/widget#7"] = _github.Prs["acme/widget#7"] with { State = "MERGED" };

        node = Made();
        node.Prep.Done("seb").Error.ShouldBeNull();
        await node.Reviews.SweepAsync(Ct);

        RowOn(node).FixerDue.ShouldBeNull();
        node.Workers.Started.ShouldBeEmpty();
        node.State.Cards(openOnly: true).Where(c => c.Bin is CardBin.Ring or CardBin.ForYou).ShouldBeEmpty();
    }

    [Fact]
    public async Task NoWatchtowerStartsOrRestartsWhileARequestStandsWhicheverWayItIsAsked()
    {
        Flight("WID1");
        PutLeg("WID1", "parser", 1, LegState.Flying);
        var streams = new WatchtowerStreamTests.FakeLauncher();
        var hold = new RebootHold();
        var workers = new FakeWorkers();
        var tower = new Watchtower(_state, workers, (command, _) => Task.FromResult(_state.Complete(command, null)), _options, _clock)
        {
            Gate = new StartGate(_state, _clock) { Reboot = hold }, Streams = streams, Ledger = new SessionLedger(SessionLedger.FileIn(_options.DataFolder), _clock),
        };
        hold.Set(_clock.GetUtcNow());

        await tower.LookAsync(Ct);
        var refused = await tower.RestartWithWayAsync("a person pressed restart", Ct);

        refused.Error.ShouldNotBeNull().ShouldContain(RebootHold.Words);
        streams.Started.ShouldBeEmpty();
        workers.Started.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == Watchtower.Down);

        hold.Set(null);
        await tower.LookAsync(Ct);
        (streams.Started.Count + workers.Started.Count).ShouldBe(1);
    }
}
