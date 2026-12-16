using System.Collections.Concurrent;
using System.Reflection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1460: the merge path says in node.log what it did, one line per merge command: the flight, the PR, who asked and what became of it.
/// DOT242 had no line at all between the node's Merge decision and the restore failures an hour later. A merge answered queued behind the
/// commander's lock says what holds it, and its real result follows on its own line; the queued answer is never a merge line.
/// </summary>
public sealed class MergeLogTests : ReviewTestsBase
{
    private const string Limit = "GraphQL: API rate limit already exceeded for user ID 1.";

    private readonly StringWriter _log = new();

    public MergeLogTests() => _legs.Error = _log;

    private string[] Lines() => [.. _log.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith("merge ", StringComparison.Ordinal))];

    private string Only(FlightRow flight, int pr)
    {
        var line = Lines().ShouldHaveSingleItem();
        line.ShouldStartWith($"merge {flight.Code} PR #{pr}, asked by tests: ");
        return line;
    }

    private Task<CommandResult> MergeAsync(FlightRow flight) =>
        _legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [_github.Pr.ShouldNotBeNull().Head, "squash"], Who = "tests" }, Ct);

    [Fact]
    public async Task AMergeGitHubMergedSaysSo()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, pr) = await Passed("1");

        (await MergeAsync(flight)).Ok.ShouldBeTrue();

        Only(flight, pr).ShouldEndWith("merged by GitHub; the flight lands");
    }

    [Fact]
    public async Task AMergeFoundMergedAlreadySaysSo()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, pr) = await Passed("2");
        var head = _github.Pr.ShouldNotBeNull().Head;
        _github.Pr = _github.Pr with { State = "MERGED" };

        (await _legs.RunAsync(new CommandRequest { Verb = Verbs.Merge, Target = Verbs.FlightTarget(flight.Code), Args = [head, "squash"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();

        Only(flight, pr).ShouldEndWith("found merged already; the flight lands");
    }

    [Fact]
    public async Task AMergeLandedWithABatchNamesTheBatch()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, pr) = await Passed("3");
        var landed = (ConcurrentDictionary<string, string>)typeof(LegCommander).GetField("_landedInBatch", BindingFlags.Instance | BindingFlags.NonPublic).ShouldNotBeNull().GetValue(_legs).ShouldNotBeNull();
        landed[flight.Code] = "pilot/batch/tianwen-de1-s1-1";

        (await MergeAsync(flight)).Ok.ShouldBeTrue();

        Only(flight, pr).ShouldEndWith("merged with batch pilot/batch/tianwen-de1-s1-1; the flight lands");
        _github.Merged.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, "armed, GitHub waits for the checks")]
    [InlineData(false, "armed, the node waits for the checks")]
    public async Task AnArmedMergeSaysWhoWaits(bool githubArms, string expected)
    {
        NodeAdvances();
        var (flight, pr) = await Passed("4");
        _github.AutoMergeAllowed = githubArms;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);

        (await MergeAsync(flight)).Ok.ShouldBeTrue();

        Only(flight, pr).ShouldContain(expected);
        _state.Flights().Single(f => f.Code == flight.Code).State.ShouldBe(FlightState.Flying);
    }

    [Fact]
    public async Task AMergeThatJoinedTheMergeQueueSaysSo()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        _github.Queues = true;
        var (flight, pr) = await Passed("5");

        (await MergeAsync(flight)).Ok.ShouldBeTrue();

        Only(flight, pr).ShouldContain("joined the merge queue");
    }

    [Fact]
    public async Task AMergeRefusedForTheRateLimitNamesTheClassAndGitHubsWords()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, pr) = await Passed("6");
        _github.OnCall = call => call == nameof(IGitHub.MergeAsync)
            ? throw new RateLimitedException($"gh could not merge #{pr}: {Limit}", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30))
            : Task.CompletedTask;

        (await MergeAsync(flight)).Ok.ShouldBeFalse();

        var line = Only(flight, pr);
        line.ShouldContain("refused (");
        line.ShouldContain(Limit);
        line.ShouldNotContain("merged");
    }

    [Fact]
    public async Task AMergeQueuedBehindTheLockSaysWhatHoldsItAndItsRefusalFollowsOnItsOwnLine()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, pr) = await Passed("7");
        _github.OnCall = call => call == nameof(IGitHub.MergeAsync)
            ? throw new RateLimitedException($"gh could not merge #{pr}: {Limit}", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(30))
            : Task.CompletedTask;
        _legs.LockPatience = TimeSpan.Zero;
        await _legs.Lock.WaitAsync(Verbs.Merge, "flight/other", Ct);

        var queued = await MergeAsync(flight);

        queued.Ok.ShouldBeTrue();
        queued.Waiting.ShouldNotBeNull();
        var first = Lines().ShouldHaveSingleItem();
        first.ShouldStartWith($"merge {flight.Code} PR #{pr}, asked by tests: queued behind the commander's lock, ");
        first.ShouldContain(queued.Waiting);
        first.ShouldContain("flight/other");

        _legs.Lock.Release();
        (await queued.Later.ShouldNotBeNull()).Ok.ShouldBeFalse();

        var lines = Lines();
        lines.Length.ShouldBe(2);
        lines[1].ShouldStartWith($"merge {flight.Code} PR #{pr}, asked by tests: refused (");
        lines[1].ShouldContain(Limit);
        lines.ShouldNotContain(l => l.Contains("merged by GitHub", StringComparison.Ordinal) || l.Contains("the flight lands", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AMergeThatDiesOnAnUnexpectedExceptionSaysSoAndRethrows()
    {
        NodeAdvances();
        _github.Checks = ChoiceStatus.Passing;
        var (flight, pr) = await Passed("9");
        _github.OnCall = call => call == nameof(IGitHub.MergeAsync) ? throw new InvalidOperationException("gh exploded") : Task.CompletedTask;

        await Should.ThrowAsync<InvalidOperationException>(() => MergeAsync(flight));

        var line = Only(flight, pr);
        line.ShouldContain("failed (unexpected InvalidOperationException), the merge may have gone through");
        line.ShouldContain("gh exploded");
    }
}
