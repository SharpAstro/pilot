using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2167: a planner that finds the whole fix in an open PR says so (<c>nothing-to-plan --pr</c>), and the flight waits for that PR: no card, no ring,
/// no fresh planner, the repo free for others, the wait kept in the journal and said in the status line. All on fakes: no process, no wall-clock wait.
/// </summary>
public sealed class FixPrWaitTests : LegCommanderTestsBase
{
    private const string Fix = "e7320fad0c1b2a3948576655443322110099aabb";
    private const string Other = "0123456789abcdef0123456789abcdef01234567";
    private const string Evidence = "PR #12 holds the whole fix";

    private readonly List<CommandRequest> _ran = [];

    private FlightRow Flight(Func<FlightRow, FlightRow>? shape = null)
    {
        var flight = new FlightRow
        {
            Code = "PIL9", Repo = "pilot", RepoPath = "/r", Issue = 9, Branch = "flight/pil9", Worktree = "/r/pil9", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = _clock.GetUtcNow().AddHours(-3), AdmittedAt = _clock.GetUtcNow().AddHours(-3),
        };
        flight = shape?.Invoke(flight) ?? flight;
        _state.PutFlight(flight);
        return flight;
    }

    private void Planner(SessionState state) => _state.PutSession(new SessionRow
    {
        Id = "e5f6a7b8", SessionId = "e5f6a7b8-0000-4000-8000-000000000000", Name = "du1-pil9-plan", Kind = SessionKind.Background, Cwd = "/r/pil9",
        Role = SessionRole.Planner, Flight = "PIL9", ContextTokens = 1000, ContextWindow = 200_000, State = state, SpendWeighted = 0,
        StartedAt = _clock.GetUtcNow().AddHours(-3), LastResponseAt = _clock.GetUtcNow().AddMinutes(-1),
    });

    private void Pr(int number, string state = "OPEN", string[]? commits = null, string mergeCommit = "", string? into = null) =>
        _github.PrCommits[number] = new PullRequestCommits(
            GhAnswers.RestPullRequest(state.ToLowerInvariant(), number, Fix, $"https://github.com/o/pilot/pull/{number}", mergeCommit.Length == 0 ? null : mergeCommit, into),
            commits ?? [Other, Fix]);

    private Task<CommandResult> Say(params string[] args) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.NothingToPlan, Target = "flight/PIL9", Args = args, Who = "planner" }, Ct);

    private Task<CommandResult> Wait(int number, string? commit = null) =>
        Say([Verbs.FixPrArg + number, .. commit is null ? Array.Empty<string>() : [Verbs.FixPrCommitArg + commit], Evidence]);

    private FlightRow Read() => _state.Flights().Single();

    private CardRow[] OpenCards() => [.. _state.Cards(openOnly: true).Where(c => c.Subject == "flight/PIL9")];

    private LegWatch Watch() => new(_state, (command, _) =>
    {
        _ran.Add(command);
        return Task.FromResult(_state.Complete(command, null));
    }, _clock)
    {
        Pilot = "pilot --node-socket \"/tmp/n.sock\"",
        StartedPlanner = _ => null,
        StopPlanner = (_, _) => Task.CompletedTask,
        RestartPlanner = (_, _) => Task.CompletedTask,
    };

    [Fact]
    public async Task AnOpenPrRecordsTheWaitEndsThePlannerAndRaisesNoCard()
    {
        Flight();
        Planner(SessionState.Working);
        Pr(12);

        var said = await Wait(12, "e7320fa");

        said.Ok.ShouldBeTrue(said.Error);
        said.Made.ShouldNotBeNull().ShouldContain("waits for the open PR #12 (commit e7320fa) to merge");
        var wait = Read().PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull();
        (wait.Number, wait.Commit, wait.Url, wait.MergedAs).ShouldBe((12, Fix, "https://github.com/o/pilot/pull/12", null));
        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        _workers.StopReasons.ShouldContain(r => r.Reason == SessionEndReasons.NothingToPlan && r.By == "node");
        _state.Cards().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheWatchStartsNoPlannerAndRaisesNothingAndTheFlightHoldsNoRepo()
    {
        Flight();
        Planner(SessionState.Working);
        Pr(12);
        await Wait(12);
        Planner(SessionState.Ended);
        var watch = Watch();

        for (var i = 0; i < 8; i++)
        {
            await watch.LookAsync(Ct);
            _clock.Advance(watch.PlanGrace + watch.IdleGrace);
        }

        _ran.ShouldBeEmpty();
        _state.Cards().ShouldBeEmpty();
        FlightWaiting.WaitsForFixPr(Read()).ShouldBeTrue();
        AdmissionPhases.Of(Read(), _state.Sessions(), [], [], asking: false).ShouldBe(AdmissionPhase.Held);
    }

    [Fact]
    public async Task TheWaitSurvivesARestartAndTheStatusLineNamesThePrAndTheCommit()
    {
        Flight();
        Pr(12);
        await Wait(12, Fix);

        var restarted = new NodeState(_journal, TimeProvider.System).Flights().Single();

        restarted.PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull().Commit.ShouldBe(Fix);
        var words = FlightPlaces.StateWords(restarted, [], [], [], TimeZoneInfo.Utc, _clock.GetUtcNow());
        // A status line sits in brackets, so its own brackets are commas (#1891).
        words.ShouldContain("found the whole fix in the open PR #12, commit e7320fa: it waits for the merge");
        words.ShouldNotContain("withdraw");
    }

    [Theory]
    [InlineData("CLOSED", null, "closed without merging")]
    [InlineData("OPEN", "abcdef1", "has no commit abcdef1")]
    [InlineData("MERGED", "abcdef1", "has no commit abcdef1")]
    public async Task APrThatCannotBeWaitedForIsRefusedAndChangesNothing(string state, string? commit, string why)
    {
        Flight();
        Planner(SessionState.Working);
        Pr(12, state);

        var said = await Wait(12, commit);

        said.Ok.ShouldBeFalse();
        said.Error.ShouldNotBeNull().ShouldContain(why);
        ShouldBeUnchanged();
    }

    [Fact]
    public async Task APrMergedIntoAnotherBranchIsRefusedAndChangesNothing()
    {
        Flight();
        Planner(SessionState.Working);
        Pr(12, "MERGED", into: "feature/parent");

        var said = await Wait(12, "e7320fa");

        said.Ok.ShouldBeFalse();
        said.Error.ShouldNotBeNull().ShouldContain("merged into feature/parent, not main");
        ShouldBeUnchanged();
    }

    [Fact]
    public async Task TheCliSendsThePrAndTheCommitAsLeadingArguments()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        // The node has no PIL9 and refuses it: what reached it is what is asked.
        await Pilot.Commands.PilotCommand.RunAsync(
            ["--node-socket", node.SocketPath, "flight", "nothing-to-plan", "PIL9", "--pr", "12", "--commit", "e7320fa", "the", "fix"],
            node.Folder, TextWriter.Null, TextWriter.Null, Ct);

        node.Sent.All.Single(c => c.Verb == Verbs.NothingToPlan).Args.ShouldBe(["pr=12", "commit=e7320fa", "the", "fix"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task TheGhReadAsksForThePrThenItsCommitsAndAFailedListIsNoAnswer(int listExit)
    {
        var calls = new List<IReadOnlyList<string>>();
        var gh = new GhCli
        {
            Runner = (args, _, _) =>
            {
                calls.Add(args);
                return Task.FromResult(args.Contains("--paginate")
                    ? (listExit, $"{Other}\n{Fix}\n", listExit == 0 ? "" : "HTTP 502")
                    : (0, GhRecordingTests.Recording("rest-pull-request", "open"), ""));
            },
        };

        var read = () => gh.PullRequestWithCommitsAsync("/r", 12, Ct);

        if (listExit == 0)
        {
            (await read()).Commits.ShouldBe([Other, Fix]);
        }
        else
        {
            (await Should.ThrowAsync<FlightException>(read)).Message.ShouldContain("could not list the commits of PR #12: HTTP 502");
        }
        calls.Count.ShouldBe(2);
        calls[0].ShouldBe(["api", "repos/{owner}/{repo}/pulls/12"]);
        calls[1].ShouldBe(["api", "--paginate", "repos/{owner}/{repo}/pulls/12/commits?per_page=100", "--jq", ".[].sha"]);
    }

    [Fact]
    public async Task ACommitWithNoPrAnUnreadablePrAndABadNumberAreRefused()
    {
        Flight();
        Planner(SessionState.Working);

        (await Say(Verbs.FixPrCommitArg + Fix, Evidence)).Error.ShouldNotBeNull().ShouldContain("give --pr too");
        (await Wait(99)).Error.ShouldNotBeNull().ShouldContain("could not read PR #99");
        (await Say(Verbs.FixPrArg + "x", Evidence)).Error.ShouldNotBeNull().ShouldContain("PR's number");
        (await Say(Verbs.FixPrArg + "12", Verbs.FixPrCommitArg + "zz", Evidence)).Error.ShouldNotBeNull().ShouldContain("hex digits");
        ShouldBeUnchanged();
    }

    private void ShouldBeUnchanged()
    {
        Read().PlannerAsks.ShouldBeNull();
        _state.Cards().ShouldBeEmpty();
        _workers.StopReasons.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACommitAGitHubListCutShortDoesNotHoldIsKeptAsNotKnownRatherThanRefused()
    {
        Flight();
        Pr(12, commits: [.. Enumerable.Range(0, PullRequestCommits.ListedAtMost).Select(i => $"{i:x40}")]);

        var said = await Wait(12, "abcdef1");

        said.Ok.ShouldBeTrue(said.Error);
        Read().PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull().Commit.ShouldBe("abcdef1");
    }

    [Fact]
    public async Task AMergedPrWithTheFixGoesOnAsThePlainReportWithTheMergeInTheEvidence()
    {
        Flight();
        Pr(12, "MERGED", mergeCommit: "9999999aaaabbbb");

        var said = await Wait(12, "e7320fa");

        said.Ok.ShouldBeTrue(said.Error);
        var card = OpenCards().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegCommander.NothingToPlanKind);
        card.Detail.ShouldNotBeNull().ShouldContain($"(PR #12 merged as 9999999 with commit {Fix})");
        Read().PlannerAsks.ShouldNotBeNull().FixPr.ShouldBeNull();
    }

    [Fact]
    public async Task TheWaitClosesAnOpenNothingToPlanCardOfTheFlight()
    {
        Flight();
        Planner(SessionState.Working);
        await Say(Evidence);
        OpenCards().ShouldHaveSingleItem();
        Pr(12);

        var said = await Wait(12);

        said.Ok.ShouldBeTrue(said.Error);
        OpenCards().ShouldBeEmpty();
        _state.Cards().Single().Outcome.ShouldNotBeNull().ShouldContain("waits for PR #12");
    }

    [Fact]
    public async Task TheSamePrSaidAgainChangesNothingAndAnotherPrReplacesTheWait()
    {
        Flight();
        Pr(12);
        Pr(13);
        await Wait(12);
        var first = Read().PlannerAsks;

        var again = await Wait(12, Fix);

        again.Made.ShouldNotBeNull().ShouldContain("already: nothing changes");
        Read().PlannerAsks.ShouldBe(first);

        (await Wait(13)).Ok.ShouldBeTrue();
        Read().PlannerAsks.ShouldNotBeNull().FixPr.ShouldNotBeNull().Number.ShouldBe(13);
    }

    [Fact]
    public void ThePlannerBriefSaysWhenToWaitForAPrAndWhenToPlanAsUsual()
    {
        var brief = Briefs.Plan(Flight(), [], "pilot");

        brief.ShouldContain("When an open PR that is no flight's holds the WHOLE fix, run `pilot flight nothing-to-plan PIL9 --pr <n> --commit <sha>");
        brief.ShouldContain("When the PR is a flight's, connect to that flight; when it only shares files, plan as usual and name it.");
        brief.ShouldContain("Do not ask; plan as usual and name that PR");
        brief.ShouldContain("Only when that PR holds the WHOLE fix of this issue: do not plan it again");
    }
}
