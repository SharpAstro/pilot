using System.Collections.Concurrent;
using System.Text;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A merge entry says what really happens to its PR (#1873). Taken from the queue it is only looked at: 'brought up to date' is said
/// only where the node merges the base in and pushes, and never on a base with a GitHub merge queue, which builds the PR on the latest
/// base itself. The wrong words are on the entry and the card only for a moment, so every change of the state is recorded as it
/// is journaled, and the whole record is read, not the last row.
/// </summary>
// Slow, as ReviewTests4 which it copies from is: each flight is made, flown and passed through the in-memory git and fake GitHub, which is over 5 s on a loaded machine.
[Trait("Category", "Slow")]
public sealed class MergeEntryWordsTests : ReviewTestsBase
{
    private const string UpToDate = "up to date";

    // Every event the state writes, as the text it serialises to: the merge entries' whys and the cards' choice notes are in it.
    private sealed class Recording : INodeEventSink
    {
        public ConcurrentQueue<string> Events { get; } = [];

        public int Capacity => 100_000;

        public bool TryWrite(byte[] message)
        {
            Events.Enqueue(Encoding.UTF8.GetString(message));
            return true;
        }

        public void Overflowed()
        {
        }
    }

    private (Recording Record, IDisposable Subscription) Record()
    {
        var recording = new Recording();
        return (recording, _state.Subscribe(null, null, recording));
    }

    [Fact]
    public async Task ABehindFlightOnAMergeQueueBaseWithPendingChecksIsArmedAndNothingSaysItIsBroughtUpToDate()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);
        var (flight, _) = await Passed("1873");
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Pr!.Head);
        _github.Queues = true;
        MainMoves();
        var (recording, subscription) = Record();
        using var _ = subscription;

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr!.Head[..8]);

        result.Error.ShouldBeNull();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        _github.Merged.ShouldBeEmpty();
        recording.Events.ShouldNotContain(e => e.Contains(UpToDate, StringComparison.OrdinalIgnoreCase));
        // The merge entry was taken, so it was seen: said as a look at the PR.
        recording.Events.ShouldContain(e => e.Contains("taken from the queue: the PR is looked at, then merged", StringComparison.Ordinal));
        // Nothing merged in or pushed: the remote branch is where the flight left it.
        Git(Repo, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}").ShouldStartWith(head);
    }

    [Fact]
    public async Task ABehindFlightOnAMergeQueueBaseWithGreenChecksIsQueuedAndNothingSaysItIsBroughtUpToDate()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("1874");
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Pr!.Head);
        _github.Queues = true;
        MainMoves();
        var (recording, subscription) = Record();
        using var _ = subscription;

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr!.Head[..8]);

        result.Error.ShouldBeNull();
        // The merge only joined GitHub's queue.
        _github.Merged.ShouldHaveSingleItem();
        recording.Events.ShouldNotContain(e => e.Contains(UpToDate, StringComparison.OrdinalIgnoreCase));
        var remote = Git(Repo, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}");
        (remote.Length == 0 || remote.StartsWith(head, StringComparison.Ordinal)).ShouldBeTrue(remote);
    }

    [Fact]
    public async Task ABehindFlightWithNoMergeQueueStillSaysItIsBroughtUpToDateAndPushesTheMergedBase()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("1875");
        var head = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        MainMoves();
        var (recording, subscription) = Record();
        using var _ = subscription;

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr!.Head[..8]);

        result.Error.ShouldNotBeNull().ShouldContain("is behind its base");
        recording.Events.ShouldContain(e => e.Contains("brought up to date with its base", StringComparison.Ordinal));
        recording.Events.ShouldContain(e => e.Contains("being brought up to date", StringComparison.Ordinal));
        var newHead = Git(flight.Worktree, "rev-parse", "HEAD").Trim();
        newHead.ShouldNotBe(head);
        Git(flight.Worktree, "merge-base", "--is-ancestor", "origin/main", newHead);
        Git(flight.Worktree, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}").ShouldStartWith(newHead);
    }

    [Fact]
    public async Task AnArmedFlightOnAMergeQueueBaseSaysItsMergeQueueBuildsItOnTheLatestBase()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);
        var (flight, _) = await Passed("1876");
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Pr!.Head);
        _github.Queues = true;
        (await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr!.Head[..8])).Error.ShouldBeNull();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();

        await new PrChecks(_state, _github, TimeProvider.System, _flights, _legs).LookAsync(Ct);

        // Said whether or not the PR is behind, and it must not read as "in the merge queue", which FlightMarks and PrChecks match on.
        F(flight.Code).MergeQueue.ShouldBe("merges once its checks pass: the merge queue builds it on the latest main");
    }

    [Fact]
    public async Task AnArmedFlightWithNoMergeQueueKeepsTheShortNote()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);
        var (flight, _) = await Passed("1877");
        (await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr!.Head[..8])).Error.ShouldBeNull();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();

        await new PrChecks(_state, _github, TimeProvider.System, _flights, _legs).LookAsync(Ct);

        F(flight.Code).MergeQueue.ShouldBe("merges once its checks pass");
    }
}
