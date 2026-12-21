namespace Pilot.Gui.Tests;

/// <summary>A clock a test moves by hand, with timers that fire when it is moved past them: nothing here waits on the wall clock.</summary>
internal sealed class FakeClock : TimeProvider
{
    // Held as ticks, so a thread reading the time while the test moves it never sees a torn value.
    private long _ticks = new DateTimeOffset(2026, 11, 13, 9, 0, 0, TimeSpan.Zero).UtcTicks;
    private DateTimeOffset _now
    {
        get => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
        set => Volatile.Write(ref _ticks, value.UtcTicks);
    }
    // Swapped whole, so a builder thread arming a timer while the test thread moves the clock never meets a list changing under it.
    // Read with Volatile.Read in Advance, so the rescan after the hand moved is not served from a stale copy.
    private global::System.Collections.Immutable.ImmutableList<FakeTimer> _timers = global::System.Collections.Immutable.ImmutableList<FakeTimer>.Empty;

    public override DateTimeOffset GetUtcNow() => _now;

    // The monotonic timestamp moves with the hand-set time too, so a reader of GetTimestamp (the caret blink's phase) is not on the wall clock.
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _now.UtcTicks;

    /// <summary>How many timers are armed and not yet fired.</summary>
    public int Armed => Volatile.Read(ref _timers).Count(t => t.DueTicks != NotArmed);

    private readonly object _armedLock = new();
    private List<TaskCompletionSource<DateTimeOffset>> _armedWaiters = [];

    /// <summary>
    /// The due time of a timer armed for a finite time: at once the earliest one when some are armed already, otherwise the due time of the next arming.
    /// Event-driven (a task completed from <c>Arm</c>, no polling); an infinite due time or a disarm never completes it. After a look the builder's old
    /// timer is claimed and disposed, so the earliest armed due is the builder's new one: a test reads the pace the builder keeps from here instead of
    /// computing it on its own thread.
    /// </summary>
    public Task<DateTimeOffset> NextArmedAsync()
    {
        var waiter = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Listed before the scan: an arming between the two is then seen by one of them.
        lock (_armedLock)
        {
            _armedWaiters.Add(waiter);
        }
        var earliest = NotArmed;
        foreach (var t in Volatile.Read(ref _timers))
        {
            earliest = Math.Min(earliest, t.DueTicks);
        }
        if (earliest != NotArmed)
        {
            waiter.TrySetResult(new DateTimeOffset(earliest, TimeSpan.Zero));
        }
        return waiter.Task;
    }

    // Called from Arm after the due time is published: wakes each waiter with this due.
    private void NotifyArmed(long ticks)
    {
        if (ticks == NotArmed)
        {
            return;
        }
        List<TaskCompletionSource<DateTimeOffset>> waiters;
        lock (_armedLock)
        {
            if (_armedWaiters.Count == 0)
            {
                return;
            }
            waiters = _armedWaiters;
            _armedWaiters = [];
        }
        foreach (var w in waiters)
        {
            w.TrySetResult(new DateTimeOffset(ticks, TimeSpan.Zero));
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        // Listed before it is armed: a due time set on a timer Advance cannot see yet would be one its rescan could never fire.
        global::System.Collections.Immutable.ImmutableInterlocked.Update(ref _timers, list => list.Add(timer));
        timer.Arm(DueAt(dueTime));
        return timer;
    }

    // The due time of a timer not armed: it is later than every real one, so it never sorts first nor falls due.
    private const long NotArmed = long.MaxValue;

    // An infinite due time is a timer not armed, as with a real one. A pending MoveWhileArming hook for this due time moves the hand first,
    // so the due time is counted from the moved hand.
    private long DueAt(TimeSpan dueTime)
    {
        if (dueTime == Timeout.InfiniteTimeSpan)
        {
            return NotArmed;
        }
        var hook = Volatile.Read(ref _arming);
        if (hook is not null && hook.Matches(dueTime) && Interlocked.CompareExchange(ref _arming, null, hook) == hook)
        {
            try
            {
                Advance(hook.By);
            }
            finally
            {
                hook.Done.SetResult();
            }
        }
        return _now.UtcTicks + dueTime.Ticks;
    }

    private sealed record ArmingHook(Func<TimeSpan, bool> Matches, TimeSpan By, TaskCompletionSource Done);

    private ArmingHook? _arming;

    /// <summary>
    /// As <see cref="MoveWhileArming(TimeSpan, TimeSpan)"/>, for the first timer armed for a due time <paramref name="matches"/> accepts: a test parks a
    /// builder in its idle wait (a hook that moves nothing, by <see cref="TimeSpan.Zero"/>) before it sends the signal the real hook is for.
    /// </summary>
    public Task MoveWhileArming(Func<TimeSpan, bool> matches, TimeSpan by)
    {
        var hook = new ArmingHook(matches, by, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _arming, hook);
        return hook.Done.Task;
    }

    /// <summary>
    /// Imitates a test thread's move landing between a reader's look at the clock and its arming of a timer: the first timer armed (created or
    /// changed) for exactly <paramref name="dueTime"/> first moves the clock by <paramref name="by"/> through <see cref="Advance"/>, then counts its
    /// due time from the moved hand. One shot; an infinite due time never matches. The returned task completes once the move is made.
    /// </summary>
    public Task MoveWhileArming(TimeSpan dueTime, TimeSpan by) => MoveWhileArming(due => due == dueTime, by);

    private Action? _afterScan;

    /// <summary>A test seam: runs once, in the next <see cref="Advance"/>, after its scan found nothing due and before it moves the hand to its target.</summary>
    public void AfterNextScan(Action action) => Volatile.Write(ref _afterScan, action);

    /// <summary>Moves the clock on, firing each armed timer that comes due on the way, earliest first.</summary>
    public void Advance(TimeSpan by)
    {
        var to = _now.UtcTicks + by.Ticks;
        while (true)
        {
            // Each timer's due time is read once, as one atomic long: another thread may disarm it (dispose) or re-arm it at any moment.
            FakeTimer? next = null;
            var nextDue = NotArmed;
            foreach (var t in Volatile.Read(ref _timers))
            {
                var due = t.DueTicks;
                if (due <= to && due < nextDue)
                {
                    next = t;
                    nextDue = due;
                }
            }
            if (next is null)
            {
                Interlocked.Exchange(ref _afterScan, null)?.Invoke();
                // A timer another thread armed while the hand was still short of the target is due by it and was missed by the scan above:
                // the hand is put on the target first, and the timers are scanned once more with it there.
                //
                // Why both sides need a full fence (the store-buffer, or Dekker, pair; the .NET memory model, see
                // https://learn.microsoft.com/dotnet/standard/threading/volatile-and-memory-barriers, which orders acquire and release but not a store against a later load of another location): the arming thread stores the due time and then reads the hand
                // (PageBuilder.WaitAsync's moved-hand check); this thread moves the hand and then reads the due times. With plain release stores
                // both could read the old value, so the builder parks and the rescan sees NotArmed: a fire nobody makes. FakeTimer.Arm
                // publishes with Interlocked.Exchange and the hand moves by CompareExchange, both full fences, so either the arming thread
                // sees the moved hand or this rescan sees the armed due.
                if (Volatile.Read(ref _ticks) >= to)
                {
                    return;
                }
                MoveForwardTo(to);
                continue;
            }
            // Claimed before it fires: a timer disposed or re-armed since the read is not fired at its old time.
            if (next.Claim(nextDue))
            {
                MoveForwardTo(nextDue);
                next.Fire();
            }
        }
    }

    // The hand only ever moves on: a timer armed in the past (due before now) fires at once and leaves the clock where it is.
    private void MoveForwardTo(long ticks)
    {
        var seen = Volatile.Read(ref _ticks);
        while (seen < ticks)
        {
            var was = Interlocked.CompareExchange(ref _ticks, ticks, seen);
            if (was == seen)
            {
                return;
            }
            seen = was;
        }
    }

    /// <summary>Fires the earliest armed timer now, without moving the clock: a real timer that fires a little before its due time.</summary>
    public void FireNextEarly()
    {
        while (true)
        {
            FakeTimer? next = null;
            var nextDue = NotArmed;
            foreach (var t in Volatile.Read(ref _timers))
            {
                var due = t.DueTicks;
                if (due < nextDue)
                {
                    next = t;
                    nextDue = due;
                }
            }
            if (next is null)
            {
                return;
            }
            if (next.Claim(nextDue))
            {
                next.Fire();
                return;
            }
        }
    }

    private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        // UTC ticks of the due time, or NotArmed: one long, read and written whole, so a reader never sees a torn value.
        private long _dueTicks = NotArmed;

        public long DueTicks => Volatile.Read(ref _dueTicks);

        // A full fence, not a release store: the arming thread reads the clock's hand next, and that store-then-load must not be reordered
        // against the hand's move and rescan in Advance (see the comment there).
        public void Arm(long ticks)
        {
            Interlocked.Exchange(ref _dueTicks, ticks);
            clock.NotifyArmed(ticks);
        }

        /// <summary>Takes the timer from <paramref name="dueTicks"/> to not armed; false when it changed since that was read.</summary>
        public bool Claim(long dueTicks) => Interlocked.CompareExchange(ref _dueTicks, NotArmed, dueTicks) == dueTicks;

        public void Fire() => callback(state);

        // Re-arms from the clock's now (a debounce restarting its quiet period); the period is not modelled, as no user here repeats.
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Arm(clock.DueAt(dueTime));
            return true;
        }

        public void Dispose()
        {
            Arm(NotArmed);
            global::System.Collections.Immutable.ImmutableInterlocked.Update(ref clock._timers, list => list.Remove(this));
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
