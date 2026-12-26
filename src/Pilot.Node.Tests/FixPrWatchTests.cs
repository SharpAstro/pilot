using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2167: the watch ends a flight's wait for a fix PR by itself: the merge with the fix in it brings the nothing-to-plan card, a PR closed unmerged or
/// merged without the named commit brings a fresh planner that is told why. All on fakes and the manual clock: no process, no wall-clock wait.
/// </summary>
public sealed class FixPrWatchTests : LegCommanderTestsBase
{
    private const string Fix = "e7320fad0c1b2a3948576655443322110099aabb";
    private const string Other = "0123456789abcdef0123456789abcdef01234567";
    private const string Merge = "9999999aaaabbbbccccddddeeeeffff000011112";
    private const string Evidence = "PR #12 holds the whole fix";
    private const int Number = 12;

    private readonly List<CommandRequest> _ran = [];
    private string _code = "";

    private async Task FlyAsync()
    {
        _flights.Plan = null;
        (await _flights.RunAsync(new CommandRequest { Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Args = ["1", "Work"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        await _flights.WhenAdvancedAsync();
        _code = Read().Code;
    }

    private void Pr(string state = "OPEN", string[]? commits = null, string? into = null) =>
        _github.PrCommits[Number] = new PullRequestCommits(
            GhAnswers.RestPullRequest(state.ToLowerInvariant(), Number, Fix, $"https://github.com/o/tianwen/pull/{Number}", state == "MERGED" ? Merge : null, into),
            commits ?? [Other, Fix]);

    private async Task WaitAsync(string? commit = null)
    {
        Pr();
        var said = await _legs.RunAsync(new CommandRequest
        {
            Verb = Verbs.NothingToPlan, Target = Verbs.FlightTarget(_code),
            Args = [Verbs.FixPrArg + Number, .. commit is null ? Array.Empty<string>() : [Verbs.FixPrCommitArg + commit], Evidence], Who = "planner",
        }, Ct);
        said.Ok.ShouldBeTrue(said.Error);
    }

    private FlightRow Read() => _state.Flights().Single();

    private CardRow[] OpenCards() => [.. _state.Cards(openOnly: true).Where(c => c.Subject == Verbs.FlightTarget(_code))];

    private LegWatch Watch(NodeState? state = null, LegCommander? legs = null, Func<CommandRequest, CancellationToken, Task<CommandResult>>? run = null)
    {
        var commander = legs ?? _legs;
        return new LegWatch(state ?? _state, async (command, token) =>
        {
            _ran.Add(command);
            return run is not null ? await run(command, token) : await commander.RunAsync(command, token);
        }, _clock)
        {
            Pilot = "pilot --node-socket \"/tmp/n.sock\"",
            StartedPlanner = _ => null,
            StopPlanner = (_, _) => Task.CompletedTask,
            RestartPlanner = (_, _) => Task.CompletedTask,
            ReadFixPr = commander.ReadFixPrAsync,
            FixPrMerged = commander.FixPrMergedAsync,
        };
    }

    private async Task LookAsync(LegWatch watch)
    {
        await watch.LookAsync(Ct);
        _clock.Advance(LegWatch.FixPrInterval);
    }

    [Fact]
    public async Task AnOpenPrKeepsTheWaitAndIsReadAtMostOncePerInterval()
    {
        await FlyAsync();
        await WaitAsync();
        var watch = Watch();
        var before = _github.PrCommitReads;

        await watch.LookAsync(Ct);
        _clock.Advance(LegWatch.FixPrInterval - TimeSpan.FromSeconds(1));
        await watch.LookAsync(Ct);
        (_github.PrCommitReads - before).ShouldBe(1);

        _clock.Advance(TimeSpan.FromSeconds(1));
        await watch.LookAsync(Ct);
        (_github.PrCommitReads - before).ShouldBe(2);
        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        OpenCards().ShouldBeEmpty();
        _ran.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("e7320fa", false)]
    [InlineData(null, false)]
    [InlineData("e7320fa", true)]
    public async Task AMergeWithTheFixRaisesOneCardNamingThePrTheMergeAndTheTime(string? commit, bool issueClosed)
    {
        await FlyAsync();
        await WaitAsync(commit);
        Pr("MERGED");
        if (issueClosed)
        {
            _github.CloseOnGitHub(Repo, 1);
        }
        var watch = Watch();

        await LookAsync(watch);
        await LookAsync(watch);

        var card = OpenCards().ShouldHaveSingleItem();
        (card.Kind, card.Bin).ShouldBe((LegCommander.NothingToPlanKind, CardBin.Ring));
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain("PR #12 merged as 9999999 at ");
        detail.ShouldContain(" UTC");
        // The evidence ends its sentence before the node's own words follow it.
        detail.ShouldContain(Evidence + ".");
        if (commit is not null)
        {
            detail.ShouldContain("with e7320fa in it");
        }
        card.Choices.Any(c => c.Args is [Verbs.CloseIssueArg, ..]).ShouldBe(!issueClosed);
        detail.Contains("is closed already").ShouldBe(issueClosed);
        var asks = Read().PlannerAsks.ShouldNotBeNull();
        asks.Question.ShouldStartWith("PR #12 merged as 9999999");
        asks.FixPr.ShouldNotBeNull().MergedAs.ShouldBe(Merge);
        FlightWaiting.PlannerAsksText(Read()).ShouldNotBeNull().ShouldContain("found nothing to plan");
        _ran.ShouldBeEmpty();
    }

    [Fact]
    public async Task AMergeWithACommitTheCutListDoesNotHoldSaysItCouldNotBeChecked()
    {
        await FlyAsync();
        await WaitAsync();
        var cut = Enumerable.Range(0, PullRequestCommits.ListedAtMost).Select(i => $"{i:x40}").ToArray();
        _state.UpdateFlight(_code, f => f with { PlannerAsks = f.PlannerAsks.ShouldNotBeNull() with { FixPr = f.PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull() with { Commit = "abcdef1" } } });
        Pr("MERGED", cut);

        await LookAsync(Watch());

        OpenCards().ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain("whether it holds commit abcdef1 could not be checked");
    }

    [Theory]
    [InlineData("CLOSED", null, "PR #12 closed without merging")]
    [InlineData("MERGED", "abcdef1", "PR #12 merged without commit abcdef1, so the fix it was to hold may not be on main")]
    [InlineData("MERGED", null, "PR #12 merged into feature/parent, not this flight's base", "feature/parent")]
    public async Task APrThatWillNotBringTheFixStartsOnePlannerThatIsToldWhy(string state, string? commit, string why, string? into = null)
    {
        await FlyAsync();
        await WaitAsync();
        if (commit is not null)
        {
            _state.UpdateFlight(_code, f => f with { PlannerAsks = f.PlannerAsks.ShouldNotBeNull() with { FixPr = f.PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull() with { Commit = commit } } });
        }
        Pr(state, into: into);
        var watch = Watch();

        await LookAsync(watch);
        await _legs.WhenNotStartingAsync(_code, TimeSpan.FromMinutes(5), Ct);
        await LookAsync(watch);

        _ran.Where(c => c.Verb == Verbs.PlanFlight).ShouldHaveSingleItem();
        var brief = _workers.Started.ShouldHaveSingleItem().Brief;
        brief.ShouldContain("waited for a PR");
        brief.ShouldContain("PR #12");
        brief.ShouldContain(why);
        brief.ShouldContain(Evidence);
        Read().PlannerAsks.ShouldBeNull();
        OpenCards().ShouldNotContain(c => c.Kind == LegCommander.NothingToPlanKind);
    }

    [Fact]
    public async Task ARefusedPlanFlightIsSentAgainAtALaterLook()
    {
        await FlyAsync();
        await WaitAsync();
        Pr("CLOSED");
        var watch = Watch(run: (command, _) => Task.FromResult(_state.Complete(command, "busy")));

        await LookAsync(watch);
        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        await LookAsync(watch);

        _ran.Count(c => c.Verb == Verbs.PlanFlight).ShouldBe(2);
    }

    [Theory]
    [InlineData("seb", false, "the person asked for the plan to be made again")]
    [InlineData("du1-watchtower", true, "du1-watchtower asked for the plan to be made again")]
    public async Task APlanAskedForDuringTheWaitSaysWhoAsked(string who, bool agent, string said)
    {
        await FlyAsync();
        await WaitAsync();

        var asked = await _legs.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(_code), Who = who, Agent = agent }, Ct);
        asked.Ok.ShouldBeTrue(asked.Error);
        await _legs.WhenNotStartingAsync(_code, TimeSpan.FromMinutes(5), Ct);

        _workers.Started.ShouldHaveSingleItem().Brief.ShouldContain(said);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitOnAQueuedFlightStartsNoPlannerAndLeavesTheRepoItsTurn(bool queuedBeforeTheWait)
    {
        await FlyAsync();
        void Queue() => _state.UpdateFlight(_code, f => f with { Queued = "waits its turn", QueuedAt = _clock.GetUtcNow(), QueuedSince = _clock.GetUtcNow() });
        if (queuedBeforeTheWait)
        {
            Queue();
        }
        await WaitAsync();
        if (!queuedBeforeTheWait)
        {
            // Queue words that reach a waiting flight all the same start nothing either.
            Queue();
        }
        else
        {
            Read().Queued.ShouldBeNull();
        }

        await _legs.AdvanceAllAsync(Ct);
        await _legs.WhenNotStartingAsync(_code, TimeSpan.FromMinutes(5), Ct);

        _workers.Started.ShouldBeEmpty();
        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        if (queuedBeforeTheWait)
        {
            AdmissionPhases.Of(Read(), _state.Sessions(), [], [], asking: false).ShouldBe(AdmissionPhase.Held);
        }
    }

    [Fact]
    public async Task APlannerStartStillOutWhenTheWaitIsRecordedIsStoppedAndTheWaitStays()
    {
        await FlyAsync();
        var up = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _workers.Hold = up.Task;
        _workers.OnStop = _ => stopped.TrySetResult();
        var asked = await _legs.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(_code), Who = "seb" }, Ct);
        asked.Ok.ShouldBeTrue(asked.Error);

        await WaitAsync();
        up.SetResult();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        OpenCards().ShouldBeEmpty();
    }

    [Fact]
    public async Task GitHubNotAnsweringConcludesNothingAndTheNextReadDecides()
    {
        await FlyAsync();
        await WaitAsync();
        _github.PrCommits.TryRemove(Number, out _);
        var watch = Watch();

        await LookAsync(watch);
        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        OpenCards().ShouldBeEmpty();
        _ran.ShouldBeEmpty();

        Pr("MERGED");
        await LookAsync(watch);
        OpenCards().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFlightOnHoldIsNotLookedAt()
    {
        await FlyAsync();
        await WaitAsync();
        Pr("MERGED");
        _state.UpdateFlight(_code, f => f with { OnHold = new FlightOnHold { Reason = "later", Since = _clock.GetUtcNow(), By = "seb" } });
        var reads = _github.PrCommitReads;

        await LookAsync(Watch());

        _github.PrCommitReads.ShouldBe(reads);
        OpenCards().ShouldNotContain(c => c.Kind == LegCommander.NothingToPlanKind);
    }

    [Fact]
    public async Task AWaitLoadedFromTheJournalIsStillEndedByTheMerge()
    {
        await FlyAsync();
        await WaitAsync("e7320fa");
        Pr("MERGED");
        var state = new NodeState(_journal, TimeProvider.System);
        var flights = new FlightCommander(state, new Planes(_git), TimeProvider.System);
        var legs = new LegCommander(state, _workers, _checks, _github, _git, new Planes(_git), flights, new NodeOptions(Path.Combine(Repo, "n.sock"), Path.Combine(Repo, "data"), MachinePrefix: "DU1"), _clock);

        await Watch(state, legs).LookAsync(Ct);

        state.Cards(openOnly: true).Where(c => c.Kind == LegCommander.NothingToPlanKind).ShouldHaveSingleItem();
        state.Flights().Single().PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull().MergedAs.ShouldBe(Merge);
    }
}
