using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #867: <c>pilot merges</c> shows how long an entry's PR has been in GitHub's merge queue against the queue's check timeout, so an entry heading
/// for a timeout drop shows before it happens. The time comes from the queue read the node already makes (the PR's last join of the queue), the
/// timeout from the base's rules, read at most once an hour.
/// </summary>
public sealed class QueueTimeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FakeGitHub _github = new();

    private static readonly string Head = new('a', 40);

    // The join time in Fixtures/gh/queue-queued.json.
    private static readonly DateTimeOffset Joined = new(2026, 10, 26, 9, 0, 0, TimeSpan.Zero);

    private static MergeRow Entry(DateTimeOffset? since = null, int? timeout = null) => new()
    {
        Flight = "TIA90", Repo = "tianwen", Pr = 90, Head = Head, Method = "squash", State = MergeEntryState.Merging, Place = 1,
        AddedAt = Joined.AddMinutes(-1), InQueueSince = since, QueueTimeoutMinutes = timeout,
    };

    private void FlightInQueue()
    {
        _state.PutFlight(new FlightRow
        {
            Code = "TIA90", Repo = "tianwen", RepoPath = "/r/tianwen", Issue = 1, Branch = "flight/tia90", Worktree = "/r/plane",
            Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow, PullRequest = 90, PullRequestUrl = "https://github.com/x/tianwen/pull/90",
        });
        _state.PutLeg(new LegRow { Flight = "TIA90", Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
        _state.PutMerge(Entry());
    }

    [Fact]
    public void TheQueueReadSaysWhenThePrLastJoinedTheQueue()
    {
        GhAnswers.MergeQueue("queued", Head, 2).JoinedAt.ShouldBe(Joined);
        GhAnswers.MergeQueue("idle", Head).JoinedAt.ShouldBeNull();
    }

    [Fact]
    public void TheCheckTimeoutIsReadFromTheMergeQueueRule()
    {
        // The shape of SharpAstro/pilot's rules for main, 2026-12-02.
        GhCli.ParseQueueCheckTimeout("""
            [{"type":"pull_request","parameters":{}},{"type":"merge_queue","parameters":{"check_response_timeout_minutes":45,"grouping_strategy":"ALLGREEN","max_entries_to_build":5,"merge_method":"SQUASH"}}]
            """).ShouldBe(45);
        GhCli.ParseQueueCheckTimeout("""[{"type":"pull_request","parameters":{}}]""").ShouldBeNull();
        GhCli.ParseQueueCheckTimeout("not json").ShouldBeNull();
    }

    [Fact]
    public async Task AnEntryInGitHubsQueueCarriesItsJoinAndTheTimeoutAndLosesThemWhenItLeaves()
    {
        FlightInQueue();
        _github.QueueCheckTimeout = 20;
        _github.Queue = GhAnswers.MergeQueue("queued", Head, 2);

        await new PrChecks(_state, _github, TimeProvider.System).LookAsync(Ct);

        var entry = _state.Merges().Single();
        entry.InQueueSince.ShouldBe(Joined);
        entry.QueueTimeoutMinutes.ShouldBe(20);

        _github.Queue = GhAnswers.MergeQueue("idle", Head);
        await new PrChecks(_state, _github, TimeProvider.System).LookAsync(Ct);

        entry = _state.Merges().Single();
        entry.InQueueSince.ShouldBeNull();
        entry.QueueTimeoutMinutes.ShouldBeNull();
    }

    [Fact]
    public void TheMergesLineSaysTheTimeInGitHubsQueueAgainstItsTimeout()
    {
        var now = Joined.AddMinutes(14).AddSeconds(30);
        var lead = $"TIA90  #90  tianwen  1  {Head[..9]}  merging";

        PilotCommand.MergeLine(Entry(Joined, 20), now).ShouldBe($"{lead}  · in GitHub's queue 14 of 20 min");
        PilotCommand.MergeLine(Entry(Joined), now).ShouldBe($"{lead}  · in GitHub's queue 14 min");
        PilotCommand.MergeLine(Entry(), now).ShouldBe(lead);
    }
}
