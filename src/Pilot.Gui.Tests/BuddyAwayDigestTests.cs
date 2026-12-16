using Pilot.Buddy;
using Pilot.Contracts;
using Pilot.Ui;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>
/// #1846 on a fake desk presence and a fake clock (in memory, no process, no wait): while the person is away (locked, or idle for the away time),
/// whether or not a bubble stayed up, every new notice is held with no bubble and no wake; on return one digest shows, failures first, then asks, then landed.
/// </summary>
public sealed class BuddyAwayDigestTests
{
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class Presence : IDeskPresence
    {
        public bool Locked { get; set; }

        public TimeSpan IdleFor { get; set; }

        public event Action? Changed;

        public void Raise() => Changed?.Invoke();
    }

    private readonly Clock _clock = new();
    private readonly Presence _presence = new();
    private readonly BuddyModel _model;
    private readonly BuddyFeed _feed;
    private readonly BuddyRelay _relay;
    private readonly AwayWatch _watch;
    private BuddySettings _settings = new();
    private long _seq;

    public BuddyAwayDigestTests()
    {
        _model = new BuddyModel(_clock) { LongSleep = TimeSpan.FromMinutes(30) };
        _feed = new BuddyFeed(_model, _clock, () => _settings);
        _relay = new BuddyRelay(_model, _feed, _clock);
        _watch = new AwayWatch(_presence, _model, () => _settings, _clock);
        _feed.Apply(Snapshot());
    }

    private static CardRow Card(string id, string kind, CardState state = CardState.Open) => new()
    {
        Id = id, Bin = CardBin.Ring, Kind = kind, Subject = "session/" + id, Title = $"Title of {id}", Summary = "Summary of " + id,
        At = new DateTimeOffset(2026, 12, 14, 8, 0, 0, TimeSpan.Zero), State = state,
    };

    private static FlightRow Flight(string code, FlightState state) => new()
    {
        Code = code, Repo = "SharpAstro/pilot", RepoPath = "C:\\r", Issue = 1, Branch = "flight/" + code, Worktree = "C:\\w", Base = "main", State = state,
        CreatedAt = new DateTimeOffset(2026, 12, 14, 6, 0, 0, TimeSpan.Zero), Title = "Title of " + code,
    };

    private SnapshotEvent Snapshot(CardRow[]? cards = null, FlightRow[]? flights = null) => new()
    {
        Seq = _seq++, At = _clock.GetUtcNow(), Stream = "s", Sessions = [], Notes = [], Cards = cards ?? [], Flights = flights ?? [],
    };

    private void AddCard(CardRow card) => _feed.Apply(new CardAddedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = card });


    private void Leave()
    {
        _presence.Locked = true;
        _watch.Update();
        _model.PersonAway.ShouldBeTrue();
    }

    private void Back()
    {
        _presence.Locked = false;
        _presence.IdleFor = TimeSpan.Zero;
        _watch.Update();
    }

    [Fact]
    public void WhileLockedCardsGoodNewsAndASayRaiseNoBubbleAndNoWake()
    {
        Leave();
        AddCard(Card("ask", "session-waiting"));
        AddCard(Card("bad", "busy-process"));
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL1", FlightState.Landed) });
        _relay.Handle(new BuddyCall(BuddyCall.Say, "Look at this"));

        _model.Current.ShouldBeNull();
        _model.Mood.ShouldBe(BuddyMood.Asleep);
        _model.Held.Count.ShouldBe(4);
        _model.GrumpyFace.ShouldBeTrue();
    }

    [Fact]
    public void AGoneCatStaysGoneWhileAwayAndReturnsOnceOnTheDigest()
    {
        _clock.Advance(TimeSpan.FromMinutes(31));
        _model.Phase.ShouldBe(AwayPhase.Gone);
        Leave();
        AddCard(Card("ask", "session-waiting"));
        _model.Phase.ShouldBe(AwayPhase.Gone);
        _model.Current.ShouldBeNull();

        Back();

        _model.Phase.ShouldBe(AwayPhase.Returning);
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
    }

    [Fact]
    public void OnReturnOneDigestShowsWithCountsAndItemsFailuresThenAsksThenLanded()
    {
        Leave();
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL1", FlightState.Landed) });
        AddCard(Card("ask", "session-waiting"));
        AddCard(Card("bad", "busy-process"));
        _relay.Handle(new BuddyCall(BuddyCall.Say, "Hello"));

        Back();

        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
        var digest = _model.Digest.ShouldNotBeNull();
        digest.Failures.ShouldBe(1);
        digest.Asks.ShouldBe(2);
        digest.Landed.ShouldBe(1);
        digest.Items.Select(i => i.Id).ShouldBe(["card:bad", "card:ask", "say:1", "flight:PIL1"]);
        _model.Mood.ShouldBe(BuddyMood.Trouble);
        _model.Held.ShouldBeEmpty();
        _model.Waiting.ShouldBeEmpty();
    }

    [Fact]
    public void ACardClosedWhileAwayIsNotInTheDigest()
    {
        Leave();
        AddCard(Card("one", "session-waiting"));
        AddCard(Card("two", "session-waiting"));
        _feed.Apply(new CardChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = Card("one", "session-waiting", CardState.Closed) });

        Back();

        _model.Digest.ShouldNotBeNull().Items.Select(i => i.Id).ShouldBe(["card:two"]);
    }

    [Fact]
    public void NothingHeldMeansNoDigestAndNoWake()
    {
        _clock.Advance(TimeSpan.FromMinutes(31));
        Leave();
        Back();

        _model.Current.ShouldBeNull();
        _model.Digest.ShouldBeNull();
        _model.Phase.ShouldBe(AwayPhase.Gone);
    }

    [Fact]
    public void EverythingClosedWhileAwayLeavesNothingToShow()
    {
        Leave();
        AddCard(Card("one", "session-waiting"));
        _feed.Apply(new CardChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = Card("one", "session-waiting", CardState.Closed) });

        Back();

        _model.Current.ShouldBeNull();
    }

    [Fact]
    public void ABubbleShowingWhenThePersonLeftStaysAndWhatComesBehindItIsHeldWhenItEnds()
    {
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL1", FlightState.Landed) });
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.GoodNews);
        Leave();
        _model.Current.ShouldNotBeNull().Id.ShouldBe("flight:PIL1", "leaving changes nothing showing");

        AddCard(Card("second", "session-waiting"));
        _model.Current.ShouldNotBeNull().Id.ShouldBe("flight:PIL1");
        _model.Waiting.ShouldBeEmpty("nothing queues to pop behind it while away");

        // The good news ends by itself, as it does while nobody is at the desk: no press the person could not make.
        _clock.Advance(BuddyModel.GoodNewsFor);
        _model.Current.ShouldBeNull();
        _model.Held.Select(h => h.Id).ShouldBe(["card:second"]);

        Back();
        _model.Digest.ShouldNotBeNull().Items.Select(i => i.Id).ShouldBe(["card:second"]);
    }

    [Fact]
    public void ANoticeThatCameBehindABubbleStillUpOnReturnIsInTheOneDigest()
    {
        AddCard(Card("first", "session-waiting"));
        Leave();
        AddCard(Card("second", "busy-process"));
        _model.Current.ShouldNotBeNull().Id.ShouldBe("card:first");

        Back();

        _model.Digest.ShouldNotBeNull().Items.Select(i => i.Id).ShouldBe(["card:second"]);
        _model.Current.ShouldNotBeNull().Id.ShouldBe("card:first", "the bubble that stayed is not taken from under the person");
        _model.Waiting.Select(w => w.Id).ShouldBe([BuddyModel.DigestId], "the digest is next, and the notice does not pop on its own");
    }

    [Fact]
    public void LeavingAgainWhileTheDigestShowsFoldsWhatCameInIntoTheOneDigest()
    {
        Leave();
        AddCard(Card("one", "session-waiting"));
        Back();
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);

        Leave();
        AddCard(Card("bad", "busy-process"));
        _model.Digest.ShouldNotBeNull().Items.Select(i => i.Id).ShouldBe(["card:one"], "nothing changes under the digest while the person is away");
        Back();

        var digest = _model.Digest.ShouldNotBeNull();
        digest.Items.Select(i => i.Id).ShouldBe(["card:bad", "card:one"], "failures first, the earlier item kept");
        var current = _model.Current.ShouldNotBeNull();
        current.Kind.ShouldBe(NoticeKind.Digest);
        current.Body.ShouldBe(digest.Summary, "the showing digest's counts follow its items");
        _model.Waiting.ShouldBeEmpty("no second digest waits behind the first");
        _model.Held.ShouldBeEmpty();

        _model.Dismiss();
        _model.Current.ShouldBeNull();
        _model.Digest.ShouldBeNull();
        _model.Waiting.ShouldBeEmpty();
        _model.Held.ShouldBeEmpty();
    }

    [Fact]
    public void LeavingAgainWhileTheDigestWaitsBehindABubbleFoldsWhatCameInIntoThatDigest()
    {
        AddCard(Card("first", "session-waiting"));
        Leave();
        AddCard(Card("second", "session-waiting"));
        Back();
        _model.Waiting.Select(w => w.Id).ShouldBe([BuddyModel.DigestId]);

        Leave();
        AddCard(Card("bad", "busy-process"));
        Back();

        _model.Current.ShouldNotBeNull().Id.ShouldBe("card:first");
        var digest = _model.Digest.ShouldNotBeNull();
        digest.Items.Select(i => i.Id).ShouldBe(["card:bad", "card:second"]);
        var waiting = _model.Waiting.ShouldHaveSingleItem("one digest waits, never two");
        waiting.Kind.ShouldBe(NoticeKind.Digest);
        waiting.Body.ShouldBe(digest.Summary);

        _model.Dismiss();
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
        _model.Dismiss();
        _model.Current.ShouldBeNull();
        _model.Digest.ShouldBeNull();
        _model.Waiting.ShouldBeEmpty();
        _model.Held.ShouldBeEmpty();
    }

    [Fact]
    public void ADigestWhoseBubbleEndsWhileThePersonIsAwayAgainShowsOnTheirReturnWithWhatCameIn()
    {
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL1", FlightState.Landed) });
        Leave();
        AddCard(Card("second", "session-waiting"));
        Back();
        _model.Current.ShouldNotBeNull().Id.ShouldBe("flight:PIL1");
        _model.Waiting.Select(w => w.Id).ShouldBe([BuddyModel.DigestId]);

        Leave();
        AddCard(Card("bad", "busy-process"));
        _clock.Advance(BuddyModel.GoodNewsFor);
        _model.Current.ShouldBeNull("the good news ends by itself, and nothing pops while the person is away");
        _model.Waiting.ShouldBeEmpty();
        Back();

        var digest = _model.Digest.ShouldNotBeNull();
        digest.Items.Select(i => i.Id).ShouldBe(["card:bad", "card:second"]);
        _model.Current.ShouldNotBeNull().Body.ShouldBe(digest.Summary);
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
        _model.Waiting.ShouldBeEmpty();

        _model.Dismiss();
        _model.Current.ShouldBeNull();
        _model.Digest.ShouldBeNull();
        _model.Waiting.ShouldBeEmpty();
        _model.Held.ShouldBeEmpty();
    }

    [Fact]
    public void ADigestSetAsideWhileThePersonIsAwayAgainShowsOnTheirReturnWithNothingNew()
    {
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL1", FlightState.Landed) });
        Leave();
        AddCard(Card("second", "session-waiting"));
        Back();

        Leave();
        _clock.Advance(BuddyModel.GoodNewsFor);
        _model.Current.ShouldBeNull();
        Back();

        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
        _model.Digest.ShouldNotBeNull().Items.Select(i => i.Id).ShouldBe(["card:second"]);
        _model.Waiting.ShouldBeEmpty();
    }

    [Fact]
    public void ADigestWaitingBehindABubbleKeepsItsCountsTrueAndLeavesTheQueueWithItsLastItem()
    {
        AddCard(Card("first", "session-waiting"));
        Leave();
        AddCard(Card("one", "session-waiting"));
        AddCard(Card("bad", "busy-process"));
        Back();
        _model.Waiting.ShouldHaveSingleItem().Body.ShouldBe(_model.Digest.ShouldNotBeNull().Summary);

        _feed.Apply(new CardChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = Card("bad", "busy-process", CardState.Closed) });
        var digest = _model.Digest.ShouldNotBeNull();
        digest.Failures.ShouldBe(0);
        _model.Waiting.ShouldHaveSingleItem().Body.ShouldBe(digest.Summary, "the waiting digest's counts follow its items");

        _feed.Apply(new CardChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = Card("one", "session-waiting", CardState.Closed) });
        _model.Digest.ShouldBeNull();
        _model.Waiting.ShouldBeEmpty("no bare digest is left to pop after the bubble");

        _model.Dismiss();
        _model.Current.ShouldBeNull();
    }

    [Fact]
    public void AFlightThatLandedAndMergedWhileAwayIsOneItemInTheDigest()
    {
        Leave();
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL7", FlightState.Landed) });
        _feed.Apply(new MergeChangedEvent
        {
            Seq = _seq++, At = _clock.GetUtcNow(),
            Merge = new MergeRow { Flight = "PIL7", Repo = "pilot", Pr = 12, Head = "abc", Method = "squash", State = MergeEntryState.Merged, AddedAt = _clock.GetUtcNow() },
        });

        Back();

        var digest = _model.Digest.ShouldNotBeNull();
        digest.Landed.ShouldBe(1);
        var item = digest.Items.ShouldHaveSingleItem();
        item.Id.ShouldBe("flight:PIL7");
        item.Title.ShouldBe("PR #12 merged in pilot", "the merge's richer words replace the landing's");
        _feed.DigestLink(item).ShouldBe(PilotLink.ForFlight("PIL7"));
    }

    [Fact]
    public void TheDigestStaysUntilDismissedAndDismissingItDoesNotReplayTheNotices()
    {
        Leave();
        AddCard(Card("bad", "busy-process"));
        AddCard(Card("ask", "session-waiting"));
        Back();

        _clock.Advance(TimeSpan.FromMinutes(5));
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);

        _model.Dismiss();
        _model.Current.ShouldBeNull();
        _model.Digest.ShouldBeNull();
        _model.Waiting.ShouldBeEmpty();
        _model.GrumpyFace.ShouldBeTrue("the failure is still open");
        _feed.Hover().Rows.Count.ShouldBe(2);
    }

    [Fact]
    public void AnItemClearedWhileTheDigestShowsLeavesItAndTheDigestGoesWithTheLastOne()
    {
        Leave();
        AddCard(Card("one", "session-waiting"));
        AddCard(Card("two", "session-waiting"));
        Back();

        _feed.Apply(new CardChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = Card("one", "session-waiting", CardState.Closed) });
        _model.Digest.ShouldNotBeNull().Items.Count.ShouldBe(1);
        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);

        _feed.Apply(new CardChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Card = Card("two", "session-waiting", CardState.Closed) });
        _model.Digest.ShouldBeNull();
        _model.Current.ShouldBeNull();
    }

    [Fact]
    public void NewNoticesAfterTheReturnFollowTheNormalRules()
    {
        Leave();
        AddCard(Card("one", "session-waiting"));
        Back();
        AddCard(Card("later", "session-waiting"));

        _model.Current.ShouldNotBeNull().Kind.ShouldBe(NoticeKind.Digest);
        _model.Waiting.Select(w => w.Id).ShouldBe(["card:later"]);
    }

    [Fact]
    public void ShowsCardsStaysTrueWhileAway()
    {
        _feed.ShowsCards.ShouldBeTrue();
        Leave();
        _feed.ShowsCards.ShouldBeTrue();
    }

    [Fact]
    public void IdleForTheAwayTimeCountsAsAwayAndAZeroAwayTimeMeansOnlyALock()
    {
        _presence.IdleFor = TimeSpan.FromMinutes(4);
        _watch.Update();
        _model.PersonAway.ShouldBeFalse();
        _watch.NextCheck.ShouldBe(_clock.GetUtcNow() + TimeSpan.FromMinutes(1));

        _presence.IdleFor = TimeSpan.FromMinutes(5);
        _watch.Update();
        _model.PersonAway.ShouldBeTrue();
        _watch.NextCheck.ShouldBeNull();

        _settings = new BuddySettings { AwayAfterMinutes = 0 };
        _presence.IdleFor = TimeSpan.FromHours(3);
        _watch.Update();
        _model.PersonAway.ShouldBeFalse();
        _watch.NextCheck.ShouldBeNull();
        _presence.Locked = true;
        _watch.Update();
        _model.PersonAway.ShouldBeTrue();
    }

    [Fact]
    public void ADigestItemsLinkIsItsCardItsFlightOrNullForASay()
    {
        Leave();
        AddCard(Card("bad", "busy-process"));
        _feed.Apply(new FlightChangedEvent { Seq = _seq++, At = _clock.GetUtcNow(), Flight = Flight("PIL1", FlightState.Landed) });
        _relay.Handle(new BuddyCall(BuddyCall.Say, "Hello"));
        Back();

        var items = _model.Digest.ShouldNotBeNull().Items;
        _feed.DigestLink(items[0]).ShouldBe(BuddyFeed.CardLink("bad"));
        _feed.DigestLink(items.Single(i => i.Id == "flight:PIL1")).ShouldBe(PilotLink.ForFlight("PIL1"));
        _feed.DigestLink(items.Single(i => i.Id.StartsWith("say:", StringComparison.Ordinal))).ShouldBeNull();
    }

    [Fact]
    public void TheWindowsPresenceFollowsTheLockAndUnlockCodesAndLeavesOtherCodesAlone()
    {
        const int wmWtsSessionChange = 0x02B1;
        using var presence = new WindowsDeskPresence();
        var raised = 0;
        presence.Changed += () => raised++;

        presence.OnMessage(wmWtsSessionChange, 7);
        presence.Locked.ShouldBeTrue();
        raised.ShouldBe(1);
        presence.OnMessage(wmWtsSessionChange, 1);
        presence.OnMessage(wmWtsSessionChange, 4);
        presence.OnMessage(0x0312, 8);
        presence.Locked.ShouldBeTrue("other codes and other messages leave it alone");
        raised.ShouldBe(1);
        presence.OnMessage(wmWtsSessionChange, 8);
        presence.Locked.ShouldBeFalse();
        raised.ShouldBe(2);
    }

    [Fact]
    public void TheMomentIdleReachesTheAwayTimeIsADeadlineTheFramePolicyWakesFor()
    {
        _settings = new BuddySettings { AwayAfterMinutes = 5 };
        _presence.IdleFor = TimeSpan.FromMinutes(5) - TimeSpan.FromMilliseconds(500);
        var policy = new BuddyFramePolicy(_model, () => 0, () => string.Empty, () => _watch.NextCheck, _clock);
        var due = _clock.GetUtcNow() + TimeSpan.FromMilliseconds(500);

        _watch.NextCheck.ShouldBe(due);
        policy.NextWake.ShouldBe(due, "the loop sleeps until away starts, with no poll");

        _clock.Advance(TimeSpan.FromMilliseconds(500));
        _presence.IdleFor = TimeSpan.FromMinutes(5);
        _watch.Update();
        _model.PersonAway.ShouldBeTrue();
        _watch.NextCheck.ShouldBeNull();
    }

    [Fact]
    public void AMergeWhileAwayReadsTrueInTheDigestWithNoSentenceAboutSleeping()
    {
        Leave();
        _feed.Apply(new MergeChangedEvent
        {
            Seq = _seq++, At = _clock.GetUtcNow(),
            Merge = new MergeRow { Flight = "PIL7", Repo = "pilot", Pr = 12, Head = "abc", Method = "squash", State = MergeEntryState.Merged, AddedAt = _clock.GetUtcNow() },
        });

        Back();

        var item = _model.Digest.ShouldNotBeNull().Items.ShouldHaveSingleItem();
        item.Title.ShouldBe("PR #12 merged in pilot");
        item.Body.ShouldBe("Flight PIL7 landed.");
        item.Body.ShouldNotContain("sleep");
    }
}
