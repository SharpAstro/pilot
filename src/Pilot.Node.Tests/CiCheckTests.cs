using System.Collections.Concurrent;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL987: a leg's check on CI. <see cref="CiChecks"/> over a fake GitHub, a fake keeper's count and a clock whose timers fire at once and move it on, so
/// the 30 second polls, the 10 and 60 minute limits cost no time and nothing spins.
/// </summary>
public sealed class CiCheckTests : IDisposable
{
    private const string Workflow = """
        name: v2 (.NET)
        on:
          push:
            branches: [ main ]
          pull_request:
            branches: [ main ]
          merge_group:
          workflow_dispatch:
        jobs:
          changes:
            runs-on: ubuntu-latest
            steps:
            - run: echo
          build:
            runs-on: ubuntu-latest
            defaults:
              run:
                working-directory: src
            steps:
            - run: dotnet build Pilot.slnx -c Release
            - run: dotnet test Pilot.Node.Tests -c Release --no-build
          beta-publish:
            runs-on: ubuntu-latest
            steps:
            - run: echo
        """;

    private const string Check = "cd src && dotnet build Pilot.slnx -c Release && dotnet test Pilot.Node.Tests -c Release --no-build --filter FullyQualifiedName~CiCheckTests";
    private const string Head = "abcdef1234567890";
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    /// <summary>A clock whose timers fire when they are armed and move it on by their due time: a wait costs no time, and the code under test sees it pass.</summary>
    private sealed class JumpClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; private set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new JumpTimer(this, callback, state, dueTime);

        private sealed class JumpTimer : ITimer
        {
            private readonly JumpClock _clock;
            private readonly TimerCallback _callback;
            private readonly object? _state;

            public JumpTimer(JumpClock clock, TimerCallback callback, object? state, TimeSpan due)
            {
                (_clock, _callback, _state) = (clock, callback, state);
                Change(due, Timeout.InfiniteTimeSpan);
            }

            // Armed: the clock moves on by the due time and the callback runs on the pool, as a real timer's would, never inside the call that armed it.
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _clock.Now += dueTime;
                    ThreadPool.QueueUserWorkItem(_ => _callback(_state));
                }
                return true;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private readonly string _plane = Path.Combine(Path.GetTempPath(), "pilot-cicheck-" + Guid.NewGuid().ToString("N"));
    private readonly JumpClock _time = new(T0);
    private readonly FakeGitHub _github = new() { CiRepos = [new CiRepo("O/r", "main", T0.AddHours(-1))] };
    private readonly NodeState _state;
    private readonly CiReservations _reservations;
    private readonly CiKeeper _keeper;
    private int _pushes;
    private bool _pushFails;
    private bool _auto = true;
    private TimeSpan? _slowest = TimeSpan.FromMinutes(15);
    private string? _waits;
    private bool _stopping;

    public CiCheckTests()
    {
        Directory.CreateDirectory(Path.Combine(_plane, ".github", "workflows"));
        File.WriteAllText(Path.Combine(_plane, ".github", "workflows", "dotnet.yml"), Workflow);
        _state = new NodeState(new InMemoryJournal(), _time);
        _github.CiRunsByRepo["O/r"] = [];
        _reservations = new CiReservations(new CiCountReader(_github, _time), _time, () => 16);
        _keeper = new CiKeeper("SE1", _reservations, () => null);
    }

    public void Dispose()
    {
        if (Directory.Exists(_plane))
        {
            Directory.Delete(_plane, recursive: true);
        }
    }

    private CiChecks Checks() => new(_github, _keeper, _state, _time, new CiChecks.Host(() => _auto, (_, _) => _slowest, (_, _) => _waits, () => _stopping));

    private CiCheckRequest Request(string head = Head, string check = Check, bool prOpen = true, string? notSent = null) =>
        new("PIL987", "ci-checks", check, _plane, "O/r", _plane, "flight/pil987", head, "main", prOpen, notSent, () =>
        {
            _pushes++;
            return _pushFails ? Task.FromException(new FlightException("rejected")) : Task.CompletedTask;
        });

    private static WorkflowRun RunOf(long id, string status, string? conclusion = null, string @event = "pull_request") =>
        GhAnswers.WorkflowRun(id, "v2 (.NET)", status, conclusion, $"https://github.com/O/r/actions/runs/{id}", @event);

    [Fact]
    public async Task ALongCheckWithRoomGoesToCiAndAGreenRunIsItsResult()
    {
        _github.RunsHook = _ => [RunOf(7, "completed", "success")];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Choice.OnCi.ShouldBeTrue();
        outcome.Run.ShouldNotBeNull().Passed.ShouldBeTrue();
        outcome.Run.Tail.ShouldContain("https://github.com/O/r/actions/runs/7");
        _pushes.ShouldBe(1);
        _github.Dispatched.ShouldBeEmpty();
        var row = _state.Jobs().ShouldHaveSingleItem();
        row.IsOnCi.ShouldBeTrue();
        row.State.ShouldBe(JobState.Succeeded);
        // It took no place here: the local readers do not see it.
        _state.LocalJobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACheckThatWouldWaitHereGoesToCiToo()
    {
        _slowest = TimeSpan.FromMinutes(1);
        _waits = "another job is running";
        _github.RunsHook = _ => [RunOf(7, "completed", "success")];
        (await Checks().TryAsync(Request(), CancellationToken.None)).Choice.OnCi.ShouldBeTrue();
    }

    [Fact]
    public async Task ARedRunRefusesWithTheFailedLogInItsTail()
    {
        _github.RunsHook = _ => [RunOf(7, "completed", "failure")];
        _github.RunLogs[7] = "build\tTest\t2026-12-18T12:00:00Z   Failed Pilot.Node.Tests.CiCheckTests.Something [12 ms]";
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        var run = outcome.Run.ShouldNotBeNull();
        run.Passed.ShouldBeFalse();
        run.Tail.ShouldContain("Failed Pilot.Node.Tests.CiCheckTests.Something");
        outcome.FellBack.ShouldBeNull();
        _state.Jobs().Single().State.ShouldBe(JobState.Failed);
    }

    [Fact]
    public async Task TheCiRowCarriesTheWordsTheChoiceSaidAndAFallbackSaysItRanHere()
    {
        _github.RunsHook = _ => [RunOf(7, "completed", "success")];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Words.ShouldBe(outcome.Choice.Words);
        _state.Jobs().Single().Side.ShouldBe(outcome.Choice.Words);
        outcome.Words.ShouldStartWith("on CI: ");

        var fell = new CiCheckOutcome(outcome.Choice, null, "the CI run was cancelled");
        fell.Words.ShouldBe("here: the check was sent to CI and ran here instead: the CI run was cancelled");
    }

    [Fact]
    public async Task UnderAFixedMaxJobsTheRowAndTheOutcomeCarryNoSide()
    {
        _auto = false;
        var checks = Checks();
        checks.Auto.ShouldBeFalse();
        (await checks.TryAsync(Request(), CancellationToken.None)).Choice.OnCi.ShouldBeFalse();
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACheckWithNoPrDispatchesTheWorkflowOnTheBranchOnce()
    {
        var polls = 0;
        _github.RunsHook = _ => ++polls < 3 ? [] : [RunOf(8, "completed", "success", "workflow_dispatch")];
        var outcome = await Checks().TryAsync(Request(prOpen: false), CancellationToken.None);
        outcome.Run.ShouldNotBeNull().Passed.ShouldBeTrue();
        _github.Dispatched.ShouldBe(["dotnet.yml@flight/pil987"]);
    }

    [Fact]
    public async Task ARunThatStandsForTheHeadIsUsedAndNothingIsDispatched()
    {
        _github.RunsHook = _ => [RunOf(9, "in_progress"), RunOf(5, "completed", "failure")];
        var calls = 0;
        _github.CiJobsByRun[9] = [new CiCountJob("completed", "success", false), new CiCountJob("in_progress", null, false)];
        var hook = _github.RunsHook;
        _github.RunsHook = c => ++calls < 3 ? hook(c) : [RunOf(9, "completed", "success")];
        (await Checks().TryAsync(Request(prOpen: false), CancellationToken.None)).Run.ShouldNotBeNull().Passed.ShouldBeTrue();
        _github.Dispatched.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheRowShowsTheRunItsStateAndJobsDone()
    {
        var seen = new List<JobCi>();
        var calls = 0;
        _github.CiJobsByRun[9] = [new CiCountJob("completed", "success", false), new CiCountJob("in_progress", null, false), new CiCountJob("queued", null, false)];
        _github.RunsHook = _ =>
        {
            if (_state.Jobs().FirstOrDefault(j => j.IsOnCi)?.Ci is { } ci)
            {
                seen.Add(ci);
            }
            return ++calls < 3 ? [RunOf(9, "in_progress")] : [RunOf(9, "completed", "success")];
        };
        await Checks().TryAsync(Request(), CancellationToken.None);
        seen.ShouldContain(c => c.RunId == 9 && c.JobsDone == 1 && c.JobsTotal == 3 && c.RunState == "in progress" && c.Url != null && c.Url.EndsWith("/9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenCiIsFullTheCheckRunsHereAndNothingIsPushed()
    {
        _github.CiRunsByRepo["O/r"] = [new CiCountRun(1, 1, "pull_request", "flight/A1", "ha", "in_progress")];
        _github.CiJobsByRun[1] = [.. Enumerable.Range(0, 16).Select(_ => new CiCountJob("in_progress", null, false))];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Choice.OnCi.ShouldBeFalse();
        outcome.Choice.Words.ShouldStartWith("here: CI full (16 of 16 in use), run here");
        outcome.Run.ShouldBeNull();
        _pushes.ShouldBe(0);
        _state.Jobs().ShouldBeEmpty();
    }

    [Fact]
    public async Task AShortCheckThatStartsAtOnceRunsHereAndTheKeeperIsNotAsked()
    {
        _slowest = TimeSpan.FromMinutes(2);
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Choice.OnCi.ShouldBeFalse();
        _github.CiCalls.ShouldBe(0);
        _reservations.Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFixedMaxJobsNeverReservesPushesOrDispatches()
    {
        _auto = false;
        var outcome = await Checks().TryAsync(Request(prOpen: false), CancellationToken.None);
        outcome.Choice.OnCi.ShouldBeFalse();
        outcome.Run.ShouldBeNull();
        _github.CiCalls.ShouldBe(0);
        _pushes.ShouldBe(0);
        _github.Dispatched.ShouldBeEmpty();
        _reservations.Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACancelledRunFallsBackToOneLocalRunThatSaysWhy()
    {
        _github.RunsHook = _ => [RunOf(7, "completed", "cancelled")];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Run.ShouldBeNull();
        outcome.FellBack.ShouldNotBeNull().ShouldStartWith("the CI run was cancelled");
        outcome.Note.ShouldNotBeNull().ShouldContain("ran here instead");
    }

    [Fact]
    public async Task ARunNeverStartedInTenMinutesFallsBack()
    {
        _github.RunsHook = _ => [];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Run.ShouldBeNull();
        outcome.FellBack.ShouldBe("CI started no run of it in 10 minutes");
        (_time.Now - T0).ShouldBeLessThan(TimeSpan.FromMinutes(11));
    }

    [Fact]
    public async Task AQueuedRunThatNeverStartsInTenMinutesIsCancelledAndFallsBack()
    {
        _github.RunsHook = _ => [RunOf(7, "queued")];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.FellBack.ShouldBe("the CI run never started in 10 minutes");
        _github.CancelledRuns.ShouldContain(7);
    }

    [Fact]
    public async Task ARunNotEndedInSixtyMinutesIsCancelledAndFallsBack()
    {
        _github.RunsHook = _ => [RunOf(7, "in_progress")];
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.FellBack.ShouldBe("the CI run did not end in 60 minutes");
        _github.CancelledRuns.ShouldContain(7);
        (_time.Now - T0).ShouldBeLessThan(TimeSpan.FromMinutes(62));
    }

    [Fact]
    public async Task ARefusedPushFallsBackWithTheReason()
    {
        _pushFails = true;
        var outcome = await Checks().TryAsync(Request(), CancellationToken.None);
        outcome.Run.ShouldBeNull();
        outcome.FellBack.ShouldNotBeNull().ShouldContain("rejected");
    }

    [Fact]
    public async Task ARestartedNodeTakesUpTheRunOfThePushedHeadAndStartsNoSecond()
    {
        // The row a node left open, for this head.
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = Check, Cwd = _plane, Kind = JobKind.Check, Flight = "PIL987", Leg = "ci-checks", State = JobState.Running, LogPath = "",
            Timeout = TimeSpan.FromMinutes(60), StartedAt = T0, Ci = new JobCi { Repo = "O/r", Head = Head, RunId = 7 },
        });
        _github.RunsHook = _ => [RunOf(7, "completed", "success")];
        var outcome = await Checks().TryAsync(Request(prOpen: false), CancellationToken.None);
        outcome.Run.ShouldNotBeNull().Passed.ShouldBeTrue();
        _pushes.ShouldBe(0);
        _github.Dispatched.ShouldBeEmpty();
        _reservations.Held.ShouldBeEmpty();
        _state.Jobs().ShouldHaveSingleItem().State.ShouldBe(JobState.Succeeded);
    }

    [Fact]
    public async Task ANewerFinishCancelsTheRunOfTheOlderHead()
    {
        _state.PutJob(new JobRow
        {
            Id = "j1", Command = Check, Cwd = _plane, Kind = JobKind.Check, Flight = "PIL987", Leg = "ci-checks", State = JobState.Running, LogPath = "",
            Timeout = TimeSpan.FromMinutes(60), StartedAt = T0, Ci = new JobCi { Repo = "O/r", Head = "older", RunId = 3 },
        });
        _github.RunsHook = c => c == Head ? [RunOf(7, "completed", "success")] : null;
        await Checks().TryAsync(Request(), CancellationToken.None);
        _github.CancelledRuns.ShouldContain(3);
        _state.Jobs().Single(j => j.Id == "j1").State.ShouldBe(JobState.Cancelled);
    }

    [Fact]
    public async Task JobCancelCancelsTheRunAndTheCheckFallsBack()
    {
        var checks = Checks();
        _github.RunsHook = _ =>
        {
            checks.Cancel(_state.Jobs().Single().Id, "pilot job cancel").ShouldBeNull();
            return [RunOf(7, "in_progress")];
        };
        var outcome = await checks.TryAsync(Request(), CancellationToken.None);
        outcome.Run.ShouldBeNull();
        outcome.FellBack.ShouldNotBeNull().ShouldContain("cancelled by pilot job cancel");
        _state.Jobs().Single().State.ShouldBe(JobState.Cancelled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFinishCancelledWhileTheNodeRunsEndsItsRowAndCancelsTheRunButAStoppingNodeLeavesThemForTheNext(bool stopping)
    {
        _stopping = stopping;
        using var finish = new CancellationTokenSource();
        _github.RunsHook = _ =>
        {
            finish.Cancel();
            return [RunOf(7, "in_progress")];
        };

        await Should.ThrowAsync<OperationCanceledException>(() => Checks().TryAsync(Request(), finish.Token));

        var row = _state.Jobs().ShouldHaveSingleItem();
        if (stopping)
        {
            (row.State, row.EndedAt).ShouldBe((JobState.Running, null), "the next node takes the run up by its head");
            _github.CancelledRuns.ShouldNotContain(7);
        }
        else
        {
            row.State.ShouldBe(JobState.Cancelled);
            row.Step.ShouldNotBeNull().ShouldContain("the finish that waited on it was cancelled");
            _github.CancelledRuns.ShouldContain(7);
        }
    }

    private static FlightRow FlightRowOf(FlightState state) => new()
    {
        Code = "PIL987", Repo = "pilot", RepoPath = "/r/pilot", Issue = 987, Branch = "flight/pil987", Worktree = "/w/PIL987", Base = "main", State = state,
        CreatedAt = T0,
    };

    private static LegRow LegOf(LegState state, bool rechecking) => new()
    {
        Flight = "PIL987", Name = "ci-checks", Order = 1, Goal = "g", DoneWhen = "d", State = state,
        Recheck = rechecking ? new LegRecheck { Check = Check, Since = T0 } : null,
    };

    private void OpenCiRow(string id, long run) => _state.PutJob(new JobRow
    {
        Id = id, Command = Check, Cwd = _plane, Kind = JobKind.Check, Flight = "PIL987", Leg = "ci-checks", State = JobState.Running, LogPath = "",
        Timeout = TimeSpan.FromMinutes(60), StartedAt = T0, Ci = new JobCi { Repo = "O/r", Head = Head, RunId = run },
    });

    [Theory]
    [InlineData("landed", "PIL987 landed")]
    [InlineData("withdrawn", "its flight is gone")]
    [InlineData("leg done", "PIL987/ci-checks is done")]
    [InlineData("finish over", "PIL987/ci-checks's finish no longer waits on it")]
    public async Task TheSweepEndsACiRowNoFinishWaitsOnAndCancelsItsRun(string how, string why)
    {
        if (how != "withdrawn")
        {
            _state.PutFlight(FlightRowOf(how == "landed" ? FlightState.Landed : FlightState.Flying));
            _state.PutLeg(LegOf(how == "leg done" ? LegState.Done : LegState.Flying, rechecking: how != "finish over"));
        }
        OpenCiRow("j1", 7);

        await Checks().EndOrphansAsync(CancellationToken.None);

        var row = _state.Jobs().ShouldHaveSingleItem();
        row.State.ShouldBe(JobState.Cancelled);
        row.Step.ShouldBe($"cancelled: {why}");
        row.EndedAt.ShouldNotBeNull();
        _github.CancelledRuns.ShouldContain(7);
    }

    [Fact]
    public async Task TheSweepLeavesARowWhoseLegsFinishStillWaitsOnIt()
    {
        _state.PutFlight(FlightRowOf(FlightState.Flying));
        _state.PutLeg(LegOf(LegState.Flying, rechecking: true));
        OpenCiRow("j1", 7);

        await Checks().EndOrphansAsync(CancellationToken.None);

        _state.Jobs().ShouldHaveSingleItem().EndedAt.ShouldBeNull();
        _github.CancelledRuns.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("hold")]
    [InlineData("private")]
    [InlineData("differs")]
    [InlineData("step")]
    public async Task ACheckTheNodeMayNotSendOrCiCannotRunStaysHere(string why)
    {
        var notSent = why switch { "hold" => "PIL987 is on the owner's hold", "differs" => "the check was planned to differ from CI", _ => null };
        _github.RepoIsPublic = why != "private";
        var check = why == "step" ? "cd src && dotnet build Pilot.slnx -c Release && dotnet publish Pilot.Node -c Release" : Check;
        var outcome = await Checks().TryAsync(Request(check: check, notSent: notSent), CancellationToken.None);
        outcome.Choice.OnCi.ShouldBeFalse();
        _pushes.ShouldBe(0);
        _reservations.Held.ShouldBeEmpty();
    }

    [Fact]
    public void CiCoversAnExactCopyOfCisStepsAndNotADifferentConfigurationOrProject()
    {
        CiCovers.WhyNot(Check, _plane, prOpen: true, "main").ShouldBeNull();
        CiCovers.WhyNot(Check.Replace("-c Release", "-c Debug"), _plane, true, "main").ShouldNotBeNull();
        CiCovers.WhyNot("cd src && dotnet test Pilot.Gui.Tests -c Release", _plane, true, "main").ShouldNotBeNull().ShouldContain("does not test");
    }

    [Fact]
    public void ARunCannotBeStartedWithoutAPrOrDispatch()
    {
        File.WriteAllText(Path.Combine(_plane, ".github", "workflows", "dotnet.yml"), Workflow.Replace("  workflow_dispatch:\n", "").Replace("  workflow_dispatch:\r\n", ""));
        CiCovers.WhyNot(Check, _plane, prOpen: false, "main").ShouldNotBeNull().ShouldContain("no PR is open");
        CiCovers.WhyNot(Check, _plane, prOpen: true, "main").ShouldBeNull();
        CiCovers.WhyNot(Check, _plane, prOpen: true, "release").ShouldNotBeNull();
    }

    [Fact]
    public void TheBetaJobsAreNotCountedInTheRunsJobs() => CiCovers.JobsOf(_plane, "dotnet.yml").ShouldBe(2);

    // Shaped like pilot's own dotnet.yml: changes, build on two systems, slow in five shards with their own keys, gate, and a beta matrix that a PR never runs.
    private const string MatrixWorkflow = """
        name: v2 (.NET)
        on:
          pull_request:
          workflow_dispatch:
        jobs:
          changes:
            runs-on: ubuntu-latest
            steps:
            - run: echo
          build:
            needs: changes
            timeout-minutes: 25
            strategy:
              fail-fast: false
              matrix:
                include:
                  - os: ubuntu-latest
                    rid: linux-x64
                  - os: windows-latest
                    rid: win-x64
            runs-on: ${{ matrix.os }}
            steps:
            - run: dotnet build Pilot.slnx -c Release
          slow:
            strategy:
              fail-fast: false
              matrix:
                include:
                  - os: ubuntu-latest
                    shard: all
                    # a comment between entries
                    filter: 'Category=Slow'
                  - os: windows-latest
                    shard: landing-review
                  - os: windows-latest
                    shard: hold-overlap-job
                  - os: windows-latest
                    shard: m-to-z
                  - os: windows-latest
                    shard: rest
            name: slow (${{ matrix.os }}, ${{ matrix.shard }})
            runs-on: ${{ matrix.os }}
            steps:
            - run: echo
          gate:
            runs-on: ubuntu-latest
            steps:
            - run: echo
          beta-publish:
            strategy:
              matrix:
                include:
                  - os: ubuntu-latest
                  - os: windows-latest
            runs-on: ${{ matrix.os }}
            steps:
            - run: echo
        """;

    [Fact]
    public void AMatrixJobCountsOncePerEntryAsARunStartsIt() => CiCovers.JobsIn(MatrixWorkflow).ShouldBe(9);

    // Each case's lines are joined by "|", indented from the matrix's own keys.
    [Theory]
    [InlineData("os: [ubuntu-latest, windows-latest]|dotnet: [ '8.0', '9.0', '10.0' ]", 6)]
    [InlineData("os:|  - ubuntu-latest|  - windows-latest|exclude:|  - os: windows-latest", 1)]
    [InlineData("os: [a, b]|include:|  - os: c|    extra: yes", 3)]
    [InlineData("os: ${{ fromJSON(needs.plan.outputs.systems) }}", 1)]
    public void TheAxesMultiplyLessTheirExcludesPlusTheirIncludes(string matrix, int jobs) => CiCovers.JobsIn($"""
        on: pull_request
        jobs:
          build:
            strategy:
              matrix:
                {matrix.Replace("|", "\n        ")}
            steps:
            - run: echo
        """.Replace("\r", "")).ShouldBe(jobs);

    // #2240: a push that gives up on its own time limit ends the row as failed and the check runs here, instead of leaving the row open.
    [Fact]
    public async Task APushCancelledBySomethingElseEndsTheRowFailedAndFallsBack()
    {
        var request = Request() with { Push = () => throw new OperationCanceledException("git took too long") };

        var outcome = await Checks().TryAsync(request, CancellationToken.None);

        outcome.Run.ShouldBeNull();
        outcome.FellBack.ShouldNotBeNull().ShouldContain("git took too long");
        var row = _state.Jobs().ShouldHaveSingleItem();
        row.State.ShouldBe(JobState.Failed);
        row.EndedAt.ShouldNotBeNull();
    }
}
