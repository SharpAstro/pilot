using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #1412: the fleet summary follows changes with the one-off call while a client is attached, and never asks the watchtower: there is no
/// brain in these tests at all. Every test runs the follower one look at a time (<see cref="SummaryFollower.StepAsync"/>) on a clock the
/// test moves, against a fake one-off call, so nothing waits and nothing runs <c>claude</c>.
/// </summary>
public sealed class SummaryFollowerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 11, 9, 9, 0, 0, TimeSpan.Zero);

    private const string Said = "The one-off call says all is quiet.";

    /// <summary>The one-off call: counted, so a test can say how often it ran; or failing with a reason.</summary>
    private sealed class FakeCall : ISummaryModel
    {
        public int Calls { get; private set; }

        public string? FailsWith { get; set; }

        /// <summary>When set, the next call throws this once: something the summary's own error handling does not expect.</summary>
        public Exception? StrayOnce { get; set; }

        public string Model => "sonnet";

        public Task<SummaryAnswer> AskAsync(string prompt, CancellationToken cancellationToken)
        {
            Calls++;
            if (StrayOnce is { } stray)
            {
                StrayOnce = null;
                throw stray;
            }
            return FailsWith is { } why
                ? throw new InvalidOperationException(why)
                : Task.FromResult(new SummaryAnswer($"## Needs you\nNothing.\n\n## Where it is\n{Said}", 900, 0.002));
        }
    }

    private sealed class ListSink : INodeEventSink
    {
        public int Capacity => 1000;

        public bool TryWrite(byte[] message) => true;

        public void Overflowed()
        {
        }
    }

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeCall _call = new();
    private bool _held;
    private readonly Summaries _summaries;
    private readonly SummaryFollower _follower;

    public SummaryFollowerTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _summaries = new Summaries(_state, _call, _time);
        _follower = new SummaryFollower(_state, _summaries, _time) { Held = () => _held };
        _state.PutFlight(Flight("TIA1611"));
    }

    private static FlightRow Flight(string code) => new()
    {
        Code = code, Repo = "tianwen", RepoPath = "/r", Issue = 1611, Title = "Plate-solve the guide frame", Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = $"/r/.claude/worktrees/{code}", Base = "origin/main", State = FlightState.Flying, CreatedAt = Start - TimeSpan.FromHours(3),
    };

    private IDisposable Attach() => _state.Subscribe(null, null, new ListSink());

    private void Change(string title = "A change") => _state.RaiseCard(CardBin.Ring, "pr-ready", "flight/TIA1611", title);

    private async Task AfterAsync(TimeSpan by)
    {
        _time.Advance(by);
        await _follower.StepAsync(Ct);
    }

    private SummaryRow? Kept() => _state.Summaries().FirstOrDefault(s => s.Scope == SummaryRow.FleetScope);

    [Fact]
    public async Task AChangeWithAClientAttachedAsksTheCallOnceAfterTheQuietSpell()
    {
        // The "change" here is that no summary has been made since the node started (the node asks once after a restart);
        // ChangesCloseTogetherNeverAskMoreOftenThanTheMinimumGap covers a change after a kept summary.
        using var client = Attach();
        await _follower.StepAsync(Ct);

        await AfterAsync(SummaryFollower.Quiet - TimeSpan.FromSeconds(1));
        _call.Calls.ShouldBe(0);
        Kept().ShouldBeNull();

        await AfterAsync(TimeSpan.FromSeconds(2));
        _call.Calls.ShouldBe(1);
        Kept().ShouldNotBeNull().Markdown.ShouldContain("The one-off call says all is quiet.");
        Kept().ShouldNotBeNull().NotFollowing.ShouldBeNull();

        // Nothing changed since: nothing more is asked, however long it stays that way.
        await AfterAsync(SummaryFollower.MinGap * 2);
        await AfterAsync(SummaryFollower.MinGap * 2);
        _call.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task ABurstOfChangesAsksOnce()
    {
        using var client = Attach();
        await _follower.StepAsync(Ct);
        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));
        _call.Calls.ShouldBe(1);

        // A burst every ten seconds keeps the quiet spell from ever ending, so nothing is asked in the middle of it...
        for (var i = 0; i < 20; i++)
        {
            // A new flight each time: every one is a change in what the summary reads.
            _state.PutFlight(Flight($"TIA{2000 + i}"));
            await AfterAsync(TimeSpan.FromSeconds(10));
        }
        _call.Calls.ShouldBe(1);

        // ...and once it is over, the one ask covers all of it.
        await AfterAsync(SummaryFollower.MinGap);
        _call.Calls.ShouldBe(2);
        await AfterAsync(SummaryFollower.MinGap);
        _call.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task ChangesCloseTogetherNeverAskMoreOftenThanTheMinimumGap()
    {
        using var client = Attach();
        await _follower.StepAsync(Ct);
        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));
        _call.Calls.ShouldBe(1);

        Change();
        await _follower.StepAsync(Ct);
        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));
        _call.Calls.ShouldBe(1);

        await AfterAsync(SummaryFollower.MinGap);
        _call.Calls.ShouldBe(2);
    }

    [Fact]
    public async Task WithNoClientAttachedNothingIsAsked()
    {
        Change();
        for (var i = 0; i < 12; i++)
        {
            await AfterAsync(TimeSpan.FromMinutes(1));
            Change($"Change {i}");
        }

        _call.Calls.ShouldBe(0);
        Kept().ShouldBeNull();
    }

    [Fact]
    public async Task AClientThatLeavesStopsTheAsks()
    {
        var client = Attach();
        await _follower.StepAsync(Ct);
        client.Dispose();

        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));

        _call.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task ADownOrMissingWatchtowerChangesNothing()
    {
        // There is no brain behind the follower at all: it asks the call the same on every look.
        using var client = Attach();
        await _follower.StepAsync(Ct);
        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));

        _call.Calls.ShouldBe(1);
        Kept().ShouldNotBeNull().NotFollowing.ShouldBeNull();
    }

    [Fact]
    public async Task AUsageHoldAsksNothingAndTheAskComesOnceItIsLifted()
    {
        _held = true;
        using var client = Attach();
        await _follower.StepAsync(Ct);
        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));
        await AfterAsync(SummaryFollower.MinGap * 2);
        _call.Calls.ShouldBe(0);
        Kept().ShouldBeNull();

        _held = false;
        await AfterAsync(TimeSpan.FromSeconds(1));
        _call.Calls.ShouldBe(1);
        Kept().ShouldNotBeNull();
    }

    [Fact]
    public async Task AFailedAskIsSaidOnTheKeptFleetRowAndTheNextMadeRowClearsIt()
    {
        await _summaries.MakeAsync(SummaryRow.FleetScope, Ct);
        using var client = Attach();
        await _follower.StepAsync(Ct);
        Change();
        await _follower.StepAsync(Ct);
        _call.FailsWith = "claude exited 1: out of credit";

        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));

        _call.Calls.ShouldBe(2);
        Kept().ShouldNotBeNull().NotFollowing.ShouldBe("the summary call failed: claude exited 1: out of credit");
        Kept().ShouldNotBeNull().Markdown.ShouldContain(Said);

        _call.FailsWith = null;
        await AfterAsync(SummaryFollower.MinGap);
        _call.Calls.ShouldBe(3);
        Kept().ShouldNotBeNull().NotFollowing.ShouldBeNull();
    }

    [Fact]
    public async Task AFailedAskWithNoKeptRowSaysNothing()
    {
        _call.FailsWith = "claude printed nothing";
        using var client = Attach();
        await _follower.StepAsync(Ct);

        await AfterAsync(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));

        _call.Calls.ShouldBe(1);
        Kept().ShouldBeNull();
    }

    [Fact]
    public async Task AnOlderNodesWatchtowerNoticeOnAnyKeptRowIsClearedAtTheFirstLook()
    {
        await _summaries.MakeAsync(SummaryRow.FleetScope, Ct);
        await _summaries.MakeAsync("TIA1611", Ct);
        foreach (var row in _state.Summaries().ToList())
        {
            _state.PutSummary(row with { NotFollowing = "the watchtower is down (it has no running process)" });
        }
        using var client = Attach();

        await _follower.StepAsync(Ct);

        _state.Summaries().ShouldNotBeEmpty();
        _state.Summaries().ShouldAllBe(s => s.NotFollowing == null);
    }

    [Fact]
    public async Task AStepThatThrowsDoesNotEndTheFollowerAndTheNextLookWorks()
    {
        using var client = Attach();
        await _follower.StepAsync(Ct);
        _call.StrayOnce = new NullReferenceException("something nobody expected");

        // The look that throws is swallowed (logged), not raised: raised, it would stop the node's host.
        _time.Advance(SummaryFollower.Quiet + TimeSpan.FromSeconds(1));
        var failed = await Record.ExceptionAsync(() => _follower.LookAsync(Ct));
        failed.ShouldBeNull();
        _call.Calls.ShouldBe(1);
        Kept().ShouldBeNull();

        // The next look, past the gap, asks again and keeps the summary.
        _time.Advance(SummaryFollower.MinGap);
        await _follower.LookAsync(Ct);
        _call.Calls.ShouldBe(2);
        Kept().ShouldNotBeNull().Markdown.ShouldContain("The one-off call says all is quiet.");
    }

    [Fact]
    public async Task AnExplicitSummariseAsksAtOnceAndTheFollowerHasNothingLeftToAsk()
    {
        using var client = Attach();
        await _follower.StepAsync(Ct);
        Change();

        var result = await _summaries.RunAsync(new CommandRequest { Verb = Verbs.Summarise, Target = Verbs.NodeTarget, Who = "tests" }, Ct);

        result.Ok.ShouldBeTrue();
        _call.Calls.ShouldBe(1);

        await AfterAsync(SummaryFollower.MinGap * 2);
        _call.Calls.ShouldBe(1);
    }

    [Fact]
    public void TheFingerprintFollowsWhatTheSummaryReadsAndNeverTheClock()
    {
        var before = SummaryRecords.Fingerprint(_state);

        _time.Advance(TimeSpan.FromHours(5));
        SummaryRecords.Fingerprint(_state).ShouldBe(before);

        Change();
        SummaryRecords.Fingerprint(_state).ShouldNotBe(before);
    }

    [Fact]
    public void ClientsAttachedCountsTheFeedsSubscribersAndDropsThemOnDispose()
    {
        _state.ClientsAttached.ShouldBe(0);
        var one = Attach();
        var two = Attach();
        _state.ClientsAttached.ShouldBe(2);
        one.Dispose();
        _state.ClientsAttached.ShouldBe(1);
        two.Dispose();
        _state.ClientsAttached.ShouldBe(0);
    }
}
