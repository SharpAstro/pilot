using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>The test clock's timers: a due time is one atomic value, and a timer is claimed before it fires.</summary>
public sealed class FakeClockTests
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    [Fact]
    public void ATimerFiresWhenTheClockPassesItsDueTime()
    {
        var clock = new FakeClock();
        var fired = 0;
        using var timer = clock.CreateTimer(_ => fired++, null, Second * 5, Timeout.InfiniteTimeSpan);

        clock.Advance(Second * 4);
        fired.ShouldBe(0);
        clock.Advance(Second);
        fired.ShouldBe(1);
        clock.Armed.ShouldBe(0);
    }

    [Fact]
    public async Task NextArmedAsyncGivesTheDueOfATimerArmedBeforeTheAsk()
    {
        var clock = new FakeClock();
        var start = clock.GetUtcNow();
        using var later = clock.CreateTimer(_ => { }, null, Second * 9, Timeout.InfiniteTimeSpan);
        using var sooner = clock.CreateTimer(_ => { }, null, Second * 3, Timeout.InfiniteTimeSpan);

        var due = await clock.NextArmedAsync().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        due.ShouldBe(start + Second * 3, "the earliest armed due");
    }

    [Fact]
    public async Task NextArmedAsyncGivesTheDueOfTheNextArmingWhenNoneIsArmed()
    {
        var clock = new FakeClock();
        var start = clock.GetUtcNow();
        using var timer = clock.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        var asked = clock.NextArmedAsync();
        asked.IsCompleted.ShouldBeFalse("nothing is armed yet");
        timer.Change(Second * 4, Timeout.InfiniteTimeSpan);

        (await asked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBe(start + Second * 4);
    }

    [Fact]
    public async Task NextArmedAsyncIgnoresAnInfiniteArmAndADisarm()
    {
        var clock = new FakeClock();
        var start = clock.GetUtcNow();
        using var timer = clock.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        var asked = clock.NextArmedAsync();
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Dispose();
        asked.IsCompleted.ShouldBeFalse("an infinite due and a disarm are not an arming");

        using var real = clock.CreateTimer(_ => { }, null, Second * 2, Timeout.InfiniteTimeSpan);
        (await asked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken)).ShouldBe(start + Second * 2);
    }

    [Fact]
    public void ATimerDisposedFromAnotherTimersCallbackDuringAdvanceDoesNotFire()
    {
        var clock = new FakeClock();
        var laterFired = false;
        ITimer? later = null;
        using var first = clock.CreateTimer(_ => later?.Dispose(), null, Second, Timeout.InfiniteTimeSpan);
        later = clock.CreateTimer(_ => laterFired = true, null, Second * 2, Timeout.InfiniteTimeSpan);

        clock.Advance(Second * 10);

        laterFired.ShouldBeFalse();
    }

    [Fact]
    public void ATimerReArmedFromAnotherTimersCallbackFiresAtItsNewTimeOnly()
    {
        var clock = new FakeClock();
        var start = clock.GetUtcNow();
        var firedAt = new List<TimeSpan>();
        ITimer? later = null;
        using var first = clock.CreateTimer(_ => later?.Change(Second * 5, Timeout.InfiniteTimeSpan), null, Second, Timeout.InfiniteTimeSpan);
        later = clock.CreateTimer(_ => firedAt.Add(clock.GetUtcNow() - start), null, Second * 2, Timeout.InfiniteTimeSpan);

        clock.Advance(Second * 10);

        // Re-armed at 1 s plus 5 s: not at the old 2 s.
        firedAt.ShouldBe([Second * 6]);
    }

    [Fact]
    public void TheClockNeverGoesBack()
    {
        var clock = new FakeClock();
        clock.Advance(Second * 10);
        var before = clock.GetUtcNow();
        var seenAtFire = DateTimeOffset.MinValue;
        // Armed with a negative due time, so it is due before now.
        using var timer = clock.CreateTimer(_ => seenAtFire = clock.GetUtcNow(), null, -Second * 3, Timeout.InfiniteTimeSpan);

        clock.Advance(Second);

        seenAtFire.ShouldBeGreaterThanOrEqualTo(before);
        clock.GetUtcNow().ShouldBe(before + Second);
    }

    // Guards the rescan after the hand moves, which predates the fence (#2014): this test also passes on the FakeClock before the fence,
    // because the fence closes a store-buffer reordering between two threads that no single-threaded test can force. It stays as the
    // behavioural half (a timer armed between the scan and the move is fired); the fence itself is argued in the comment in FakeClock.Advance.
    [Fact]
    public void ATimerArmedBetweenAdvancesFirstScanAndItsMoveIsFiredByTheRescan()
    {
        var clock = new FakeClock();
        var fired = 0;
        ITimer? late = null;
        // Armed by "another thread" after the scan found nothing and before the hand moves: due by the target, so the rescan must fire it.
        clock.AfterNextScan(() => late = clock.CreateTimer(_ => fired++, null, Second, Timeout.InfiniteTimeSpan));

        clock.Advance(Second * 5);

        fired.ShouldBe(1);
        late.ShouldNotBeNull().Dispose();
    }

    [Fact]
    public async Task ATimerArmedWithAMoveMadeWhileArmingCountsItsDueTimeFromTheMovedHandAndTheHookIsOneShot()
    {
        var clock = new FakeClock();
        var start = clock.GetUtcNow();
        var firedAt = new List<TimeSpan>();
        var moved = clock.MoveWhileArming(Second * 5, Second * 4);
        using var timer = clock.CreateTimer(_ => firedAt.Add(clock.GetUtcNow() - start), null, Second * 5, Timeout.InfiniteTimeSpan);

        await moved.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        clock.GetUtcNow().ShouldBe(start + Second * 4);
        clock.Advance(Second * 4);
        firedAt.ShouldBeEmpty("due 5 s after the moved hand, so not at 5 s");
        clock.Advance(Second);
        firedAt.ShouldBe([Second * 9]);

        // A second arming for the same due time is not moved again.
        var before = clock.GetUtcNow();
        timer.Change(Second * 5, Timeout.InfiniteTimeSpan);
        clock.GetUtcNow().ShouldBe(before);
        clock.Advance(Second * 5);
        firedAt.Count.ShouldBe(2);
    }

    [Fact]
    public void AnInfiniteDueTimeNeverMatchesTheMoveWhileArmingHook()
    {
        var clock = new FakeClock();
        var start = clock.GetUtcNow();
        _ = clock.MoveWhileArming(Timeout.InfiniteTimeSpan, Second);
        using var timer = clock.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        clock.GetUtcNow().ShouldBe(start);
    }

    [Fact]
    public void AnInfiniteDueTimeIsNotArmed()
    {
        var clock = new FakeClock();
        var fired = false;
        using var timer = clock.CreateTimer(_ => fired = true, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        clock.Armed.ShouldBe(0);
        clock.Advance(TimeSpan.FromDays(3650));
        fired.ShouldBeFalse();

        timer.Change(Second, Timeout.InfiniteTimeSpan);
        clock.Armed.ShouldBe(1);
        timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        clock.Armed.ShouldBe(0);
    }
}
