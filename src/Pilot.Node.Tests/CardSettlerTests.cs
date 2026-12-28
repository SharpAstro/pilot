using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2220: a card closes by itself once the node sees the fact that settles it: the one its raiser said, or what <see cref="StaleCards"/> can check,
/// from what the node holds when something changes, and from GitHub and the peers on the slow look. Unknown is never a yes. An in-memory journal, a fake
/// GitHub and a manual clock: no process.
/// </summary>
public sealed class CardSettlerTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 28, 9, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Repo = "SharpAstro/pilot";

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeGitHub _github = new();
    private readonly RepoInfo[] _repos = [new RepoInfo { Name = "pilot", Path = "C:/repos/pilot", GitHub = Repo }];
    private FlightCommander.PeerFlight? _peer;
    private Exception? _peerFails;
    private bool _held;

    public CardSettlerTests() => _state = new NodeState(new InMemoryJournal(), _time) { CardRecords = new MemoryCardRecords() };

    private CardFacts Facts() => new(_state, _github, () => _repos)
    {
        FlownByPeer = (_, _, _) => _peerFails is { } ex ? Task.FromException<FlightCommander.PeerFlight?>(ex) : Task.FromResult(_peer),
    };

    private CardSettler Settler(TimeSpan? gather = null) => new(_state, new StaleCards(_state, _github), Facts(), _time)
    {
        OutsideHeld = () => _held,
        Gather = gather ?? CardSettler.DefaultGather,
    };

    private CardRow Raise(string said)
    {
        var fact = Facts().Parse(said).Fact.ShouldNotBeNull();
        return _state.RaiseCard(CardBin.ForYou, Watchtower.RaisedKind, "node", said, settledBy: fact);
    }

    private static FlightRow Flight(string code, FlightState state = FlightState.Flying, int issue = 2215) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "C:/repos/pilot", Issue = issue, Title = "Something", Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = $"C:/repos/pilot/.claude/worktrees/{code}", Base = "origin/main", State = state, CreatedAt = Start - TimeSpan.FromHours(1),
    };

    private void ShouldBeClosed(CardRow card, string fact)
    {
        var closed = _state.FindCard(card.Id).ShouldNotBeNull();
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain(fact);
        var line = _state.Cards().Where(c => c.Kind == StaleCards.HandledKind && (c.Detail ?? "").Contains(card.Id, StringComparison.Ordinal)).ShouldHaveSingleItem();
        line.Title.ShouldContain(fact);
        line.Detail.ShouldNotBeNull().ShouldContain("the node saw the fact");
    }

    private void ShouldBeOpen(CardRow card) => _state.FindCard(card.Id).ShouldNotBeNull().State.ShouldBe(CardState.Open);

    [Fact]
    public async Task AFlightOnTheIssueClosesItFromWhatTheNodeHolds()
    {
        var card = Raise("flight:pilot#2215");
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeOpen(card);

        _state.PutFlight(Flight("PIL2215"));
        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, "PIL2215 flies SharpAstro/pilot#2215");
    }

    [Fact]
    public async Task AFlightThatLandedBeforeTheCardDoesNotCountAndOneMadeAfterItDoes()
    {
        _state.PutFlight(Flight("PIL2215", FlightState.Landed));
        var card = Raise("flight:pilot#2215");
        await Settler().LookAsync(slow: true, Ct);
        ShouldBeOpen(card);

        _state.PutFlight(Flight("PIL2300", FlightState.Landed) with { CreatedAt = Start + TimeSpan.FromMinutes(1) });
        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, "PIL2300 flies");
    }

    [Fact]
    public async Task APeersFlightClosesItOnTheSlowLookOnly()
    {
        var card = Raise("flight:pilot#2215");
        _peer = new FlightCommander.PeerFlight("SE1", "PIL2215");

        await Settler().LookAsync(slow: false, Ct);
        ShouldBeOpen(card);
        await Settler().LookAsync(slow: true, Ct);

        ShouldBeClosed(card, "SE1's PIL2215 flies");
    }

    [Fact]
    public async Task APeerThatDoesNotAnswerLeavesItOpen()
    {
        var card = Raise("flight:pilot#2215");
        _peerFails = new HttpRequestException("no route to host");

        await Settler().LookAsync(slow: true, Ct);

        ShouldBeOpen(card);
    }

    [Fact]
    public async Task ALandedFlightClosesItsCard()
    {
        _state.PutFlight(Flight("PIL2215"));
        var card = Raise("landed:pil2215");
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeOpen(card);

        _state.PutFlight(Flight("PIL2215", FlightState.Landed));
        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, "PIL2215 landed");
    }

    [Fact]
    public async Task AMergeTheQueueHoldsClosesItWithoutAskingGitHub()
    {
        var card = Raise($"merged:{Repo}#7");
        _state.PutMerge(new MergeRow { Flight = "PIL7", Repo = "pilot", Pr = 7, Head = "abc", Method = "squash", State = MergeEntryState.Merged, AddedAt = Start });

        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, $"{Repo}#7 merged");
        _github.PrReads.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("MERGED", true)]
    [InlineData("OPEN", false)]
    [InlineData("CLOSED", false)]
    public async Task AMergeOnGitHubClosesItOnTheSlowLookOnly(string state, bool closes)
    {
        var card = Raise($"merged:{Repo}#7");
        _github.Prs[$"{Repo}#7"] = GhAnswers.PullRequestByNumber(number: 7, prState: state);

        await Settler().LookAsync(slow: false, Ct);
        _github.PrReads.ShouldBeEmpty();
        await Settler().LookAsync(slow: true, Ct);

        if (closes)
        {
            ShouldBeClosed(card, "merged on GitHub");
        }
        else
        {
            ShouldBeOpen(card);
        }
    }

    [Fact]
    public async Task AClosedIssueClosesIt()
    {
        var issue = _github.AddIssue("C:/repos/pilot", "An issue", null, open: false);
        var card = Raise($"closed:pilot#{issue.Number}");

        await Settler().LookAsync(slow: true, Ct);

        ShouldBeClosed(card, $"issue {Repo}#{issue.Number} is closed");
    }

    [Fact]
    public async Task AnOpenOrUnreadableIssueLeavesItOpen()
    {
        var issue = _github.AddIssue("C:/repos/pilot", "An issue", null);
        var open = Raise($"closed:pilot#{issue.Number}");
        var unknown = Raise("closed:pilot#4040");

        await Settler().LookAsync(slow: true, Ct);

        ShouldBeOpen(open);
        ShouldBeOpen(unknown);
    }

    [Fact]
    public async Task GitHubThatFailsOrIsHeldLeavesItOpen()
    {
        var failing = Raise($"merged:{Repo}#8");
        await Settler().LookAsync(slow: true, Ct);
        ShouldBeOpen(failing);

        _github.Prs[$"{Repo}#8"] = GhAnswers.PullRequestByNumber(number: 8, prState: "MERGED");
        _held = true;
        var reads = _github.PrReads.Count;
        _time.Advance(CardSettler.AskEvery);
        await Settler().LookAsync(slow: true, Ct);

        ShouldBeOpen(failing);
        _github.PrReads.Count.ShouldBe(reads);
    }

    [Fact]
    public async Task ACardAsksOutsideAtMostEveryFiveMinutes()
    {
        Raise($"merged:{Repo}#9");
        _github.Prs[$"{Repo}#9"] = GhAnswers.PullRequestByNumber(number: 9, prState: "OPEN");
        var settler = Settler();

        await settler.LookAsync(slow: true, Ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        await settler.LookAsync(slow: true, Ct);
        _github.PrReads[$"{Repo}#9"].ShouldBe(1);

        _time.Advance(CardSettler.AskEvery);
        await settler.LookAsync(slow: true, Ct);
        _github.PrReads[$"{Repo}#9"].ShouldBe(2);
    }

    [Fact]
    public async Task AFlightsCardsCloseAfterItsLandingWithNoSummary()
    {
        _state.PutFlight(Flight("PIL2215"));
        var card = _state.RaiseCard(CardBin.Ring, LegWatch.Stopped, "flight/PIL2215", "Stopped");
        await Settler().LookAsync(slow: false, Ct);
        ShouldBeOpen(card);

        _state.PutFlight(Flight("PIL2215", FlightState.Landed));
        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, "PIL2215 landed");
    }

    [Fact]
    public async Task AReviewStallClosesAfterItsVerdict()
    {
        _state.PutFlight(Flight("PIL2215"));
        var card = _state.RaiseCard(CardBin.Ring, LegWatch.ReviewStalled, "flight/PIL2215", "Stalled");
        _state.PutFlight(Flight("PIL2215") with { Review = new ReviewRow { State = ReviewState.Passed, Reviewer = "r", StartedAt = Start, FinishedAt = Start + TimeSpan.FromMinutes(1) } });

        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, "its review passed");
    }

    [Fact]
    public async Task AFlightsPrCardClosesAfterItsMergeFromWhatTheNodeHolds()
    {
        _state.PutFlight(Flight("PIL2215") with { PullRequest = 7 });
        var card = _state.RaiseCard(CardBin.Ring, LegCommander.MergeFailed, "flight/PIL2215", "Merge failed");
        _state.PutMerge(new MergeRow { Flight = "PIL2215", Repo = "pilot", Pr = 7, Head = "abc", Method = "squash", State = MergeEntryState.Merged, AddedAt = Start });

        await Settler().LookAsync(slow: false, Ct);

        ShouldBeClosed(card, "#7 merged on GitHub");
    }

    [Theory]
    [InlineData(PrReviews.LostKind)]
    [InlineData(PrReviews.WaitingKind)]
    [InlineData(PrReviews.QueueDroppedKind)]
    public async Task AGonePrsCardsCloseOnceItIsReadAsClosed(string kind)
    {
        var card = _state.RaiseCard(CardBin.ForYou, kind, Verbs.PrTarget("SharpAstro/tianwen", 2983), "A card of a PR");
        _github.Prs["SharpAstro/tianwen#2983"] = GhAnswers.PullRequestByNumber(number: 2983, prState: "CLOSED");

        await Settler().LookAsync(slow: false, Ct);
        ShouldBeOpen(card);
        await Settler().LookAsync(slow: true, Ct);

        ShouldBeClosed(card, "SharpAstro/tianwen#2983 closed without a merge");
    }

    [Fact]
    public async Task ADecisionIsNeverClosedSo()
    {
        _state.PutFlight(Flight("PIL2215", FlightState.Landed));
        var card = _state.RaiseCard(CardBin.ForYou, LegCommander.ReviewChanges, "flight/PIL2215", "Changes");

        await Settler().LookAsync(slow: true, Ct);

        ShouldBeOpen(card);
    }

    [Fact]
    public async Task AHeldCardIsLeftUntilItIsShownAndThenItsFactIsCheckedFirst()
    {
        var card = _state.RaiseCard(CardBin.ForYou, Watchtower.RaisedKind, "node", "needs a flight",
            settledBy: Facts().Parse("flight:pilot#2215").Fact, heldBack: new CardHeld { Bin = CardBin.ForYou, By = CardHeld.Investigator, Why = "it runs" });
        _state.PutFlight(Flight("PIL2215"));
        var settler = Settler();

        await settler.LookAsync(slow: true, Ct);
        ShouldBeOpen(card);
        settler.ShowHeld(card.Id, "its investigator had ended");
        await settler.SettledAsync();

        ShouldBeClosed(card, "PIL2215 flies");
    }

    [Fact]
    public async Task AHeldCardWhoseFactCannotBeReadIsShown()
    {
        var card = _state.RaiseCard(CardBin.ForYou, Watchtower.RaisedKind, "node", "needs a merge",
            settledBy: Facts().Parse($"merged:{Repo}#5").Fact, heldBack: new CardHeld { Bin = CardBin.ForYou, By = CardHeld.Investigator, Why = "it runs" });
        var settler = Settler();

        settler.ShowHeld(card.Id, "its investigator had ended");
        await settler.SettledAsync();

        var shown = _state.FindCard(card.Id).ShouldNotBeNull();
        shown.Bin.ShouldBe(CardBin.ForYou);
        shown.Held.ShouldBeNull();
        shown.State.ShouldBe(CardState.Open);
    }

    [Fact]
    public async Task AChangeMakesTheHostedSettlerLook()
    {
        var card = Raise("flight:pilot#2215");
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watch = _state.Subscribe(since: null, stream: null, new OnChange(() =>
        {
            if (_state.FindCard(card.Id) is { State: CardState.Closed })
            {
                closed.TrySetResult();
            }
        }));
        await using var settler = Settler(gather: TimeSpan.Zero);
        await settler.StartAsync(Ct);

        _state.PutFlight(Flight("PIL2215"));

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(4), Ct);
    }

    // Called under the state's lock, which the same thread may take again to read the card.
    private sealed class OnChange(Action changed) : INodeEventSink
    {
        public int Capacity => int.MaxValue;

        public bool TryWrite(byte[] message)
        {
            changed();
            return true;
        }

        public void Overflowed()
        {
        }
    }
}
