using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL987: a flight's push keeps to the CI share. <see cref="CiShare"/> over a fake GitHub count and a fake clock: a push that starts CI takes room or waits with the
/// keeper's words; the room of the merge queue and main is never taken; a push that starts no run, and a fixed max-jobs, ask for nothing; flights waiting go in priority order,
/// then the longest waiting; an hour of waiting is said with since when. No process and no wall-clock wait.
/// </summary>
public sealed class CiShareTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private const string Workflow = """
        name: CI
        on:
          pull_request:
            branches: [ main ]
          push:
            branches: [ main ]
        jobs:
          a:
            runs-on: ubuntu-latest
          b:
            runs-on: ubuntu-latest
          c:
            runs-on: ubuntu-latest
        """;

    private readonly CiCapacityTests.FakeTime _time = new(T0);
    private readonly FakeGitHub _github = new() { CiRepos = [new CiRepo("O/r", "main", T0.AddHours(-1))] };
    private readonly string _plane = Path.Combine(Path.GetTempPath(), "pilot-cishare-" + Guid.NewGuid().ToString("N"));
    private readonly CiShare _share;
    private bool _auto = true;

    public CiShareTests()
    {
        _github.CiRunsByRepo["O/r"] = [];
        var reservations = new CiReservations(new CiCountReader(_github, _time), _time, () => 16);
        _share = new CiShare(new CiKeeper("SE1", reservations, () => null), _time, () => _auto);
    }

    public void Dispose()
    {
        if (Directory.Exists(_plane))
        {
            Directory.Delete(_plane, recursive: true);
        }
    }

    private void Live(long id, string @event, string branch, int jobs)
    {
        _github.CiRunsByRepo["O/r"] = [.. _github.CiRunsByRepo["O/r"], new CiCountRun(id, id, @event, branch, $"h{id}", "in_progress")];
        _github.CiJobsByRun[id] = [.. Enumerable.Range(0, jobs).Select(_ => new CiCountJob("in_progress", null, false))];
    }

    private Task Take(string code = "PIL1", int rank = 3, int jobs = 3, string head = "abc") =>
        _share.TakeAsync(code, rank, "O/r", $"flight/{code.ToLowerInvariant()}", head, jobs, CancellationToken.None);

    [Fact]
    public async Task WithCiFullAPushIsNotMadeAndSaysItWaitsForCi()
    {
        Live(1, "pull_request", "flight/x1", 16);
        var refused = await Should.ThrowAsync<WaitsForCiException>(() => Take());
        refused.Why.ShouldBe("CI full (16 of 16 in use)");
        refused.Message.ShouldBe("waits for CI: CI full (16 of 16 in use)");
        refused.Refusal.ShouldBe(MergeRefusals.Passing);
        _share.WaitOf("PIL1").ShouldNotBeNull().Why.ShouldBe("CI full (16 of 16 in use)");
    }

    [Fact]
    public async Task ThePushGoesAtALaterAskOnceThereIsRoomAndTheWaitEnds()
    {
        Live(1, "pull_request", "flight/x1", 16);
        await Should.ThrowAsync<WaitsForCiException>(() => Take());
        _github.CiRunsByRepo["O/r"] = [];
        _time.Now = T0.AddMinutes(1);
        await Take();
        _share.WaitOf("PIL1").ShouldBeNull();
    }

    [Fact]
    public async Task APushNeverTakesTheRoomOfTheMergeQueueOrMainWhetherItsJobsAreLiveOrQueued()
    {
        // 10 queue jobs (8 live, 2 queued) and 8 flight jobs: 18 of 20 in use leaves 2, whatever the 16 of the share would leave.
        Live(1, "merge_group", "gh-readonly-queue/main/pr-1", 8);
        Live(2, "push", "main", 0);
        Live(3, "pull_request", "flight/x1", 8);
        _github.CiJobsByRun[2] = [new CiCountJob("queued", null, false), new CiCountJob("queued", null, false)];
        (await Should.ThrowAsync<WaitsForCiException>(() => Take(jobs: 3))).Why.ShouldBe("CI has 2 of 16 free, the run needs 3 jobs");
        await Take("PIL2", jobs: 2);
    }

    [Fact]
    public async Task APushThatStartsNoRunAndAFixedMaxJobsAskForNothing()
    {
        Live(1, "pull_request", "flight/x1", 16);
        await Take(jobs: 0);
        _auto = false;
        await Take();
        _share.WaitOf("PIL1").ShouldBeNull();
        _github.CiCalls.ShouldBe(0);
    }

    [Fact]
    public async Task ACountThatCouldNotBeReadHoldsThePush()
    {
        _github.CiRunsByRepo.TryRemove("O/r", out _);
        (await Should.ThrowAsync<WaitsForCiException>(() => Take())).Why.ShouldBe(CiCapacity.Unreadable);
    }

    [Fact]
    public async Task FlightsWaitingAreServedByPriorityThenTheLongestWaiting()
    {
        Live(1, "pull_request", "flight/x1", 16);
        await Should.ThrowAsync<WaitsForCiException>(() => Take("PIL1", rank: 3));
        _time.Now = T0.AddSeconds(30);
        await Should.ThrowAsync<WaitsForCiException>(() => Take("PIL2", rank: 0));
        _time.Now = T0.AddSeconds(60);
        await Should.ThrowAsync<WaitsForCiException>(() => Take("PIL3", rank: 3));
        _share.Queue().ShouldBe(["PIL2", "PIL1", "PIL3"]);

        // Room appears: the later and lower ones are held back while the first in line still asks, and go after it.
        _github.CiRunsByRepo["O/r"] = [];
        _time.Now = T0.AddSeconds(90);
        (await Should.ThrowAsync<WaitsForCiException>(() => Take("PIL1", rank: 3))).Why.ShouldBe("PIL2 waits for CI ahead of it");
        await Take("PIL2", rank: 0);
        _time.Now = T0.AddSeconds(120);
        (await Should.ThrowAsync<WaitsForCiException>(() => Take("PIL3", rank: 3))).Why.ShouldBe("PIL1 waits for CI ahead of it");
        await Take("PIL1", rank: 3);
    }

    [Fact]
    public async Task AFlightThatStoppedAskingDoesNotHoldTheOthersBack()
    {
        Live(1, "pull_request", "flight/x1", 16);
        await Should.ThrowAsync<WaitsForCiException>(() => Take("PIL1", rank: 0));
        _github.CiRunsByRepo["O/r"] = [];
        _time.Now = T0 + CiShare.Fresh + TimeSpan.FromSeconds(1);
        await Take("PIL2", rank: 3);
    }

    [Fact]
    public async Task AnHourOfWaitingIsSaidWithSinceWhen()
    {
        Live(1, "pull_request", "flight/x1", 16);
        await Should.ThrowAsync<WaitsForCiException>(() => Take());
        _time.Now = T0.AddMinutes(59);
        (await Should.ThrowAsync<WaitsForCiException>(() => Take())).Why.ShouldBe("CI full (16 of 16 in use)");
        _time.Now = T0.AddMinutes(61);
        (await Should.ThrowAsync<WaitsForCiException>(() => Take())).Why.ShouldBe("CI full (16 of 16 in use); waiting since 2026-12-18 12:00Z");
    }

    [Fact]
    public void TheFlightsLineSaysItWaitsForCi()
    {
        var flight = new FlightRow
        {
            Code = "PIL987", Repo = "pilot", RepoPath = "C:/r", Issue = 987, Branch = "flight/pil987", Worktree = "C:/r/w", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = T0, CiWaitSince = T0, CiWaitWhy = "CI full (16 of 16 in use)",
        };
        // The status line puts a flight's words inside brackets, so its own brackets are commas (AdmissionReasons.Unbracket), as for every other wait; the words are the keeper's.
        FlightPlaces.Describe(flight, [], TimeZoneInfo.Utc, T0.AddMinutes(5)).WaitsFor.ShouldBe("waits for CI: CI full, 16 of 16 in use");
        CiShare.Line("CI full (16 of 16 in use)").ShouldBe("waits for CI: CI full (16 of 16 in use)");
    }

    [Fact]
    public void OnlyTheWorkflowsThatTriggerOnThePushCountAndAPrCountsOnlyWhenOneIsOpenOrOpening()
    {
        Directory.CreateDirectory(Path.Combine(_plane, ".github", "workflows"));
        File.WriteAllText(Path.Combine(_plane, ".github", "workflows", "ci.yml"), Workflow);
        // On main only a push to main starts it; a flight branch starts it only through a pull request into main.
        CiShare.JobsStarted(_plane, "flight/pil1", "main", prOpening: true).ShouldBe(3);
        CiShare.JobsStarted(_plane, "flight/pil1", "main", prOpening: false).ShouldBe(0);
        CiShare.JobsStarted(_plane, "flight/pil1", "release", prOpening: true).ShouldBe(0);
        CiShare.JobsStarted(Path.Combine(_plane, "nothing"), "flight/pil1", "main", prOpening: true).ShouldBe(0);
    }

    [Fact]
    public void APrOpenedOverAHeadAlreadyOnOriginCountsItsPullRequestRunsAlone()
    {
        Directory.CreateDirectory(Path.Combine(_plane, ".github", "workflows"));
        File.WriteAllText(Path.Combine(_plane, ".github", "workflows", "ci.yml"), Workflow);
        File.WriteAllText(Path.Combine(_plane, ".github", "workflows", "lint.yml"), "on:\n  push:\n    branches: [ 'flight/**' ]\njobs:\n  lint:\n    runs-on: ubuntu-latest\n");
        CiShare.JobsStarted(_plane, "flight/pil1", "main", prOpening: true).ShouldBe(4, "the push starts lint, the PR starts ci");
        CiShare.JobsStarted(_plane, "flight/pil1", "main", prOpening: true, pushes: false).ShouldBe(3, "an early push started lint already; the PR's opening starts ci");
        CiShare.JobsStarted(_plane, "flight/pil1", "main", prOpening: false, pushes: false).ShouldBe(0);
    }
}
