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
    private global::System.Collections.Immutable.ImmutableList<FakeTimer> _timers = global::System.Collections.Immutable.ImmutableList<FakeTimer>.Empty;

    public override DateTimeOffset GetUtcNow() => _now;

    // The monotonic timestamp moves with the hand-set time too, so a reader of GetTimestamp (the caret blink's phase) is not on the wall clock.
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _now.UtcTicks;

    /// <summary>How many timers are armed and not yet fired.</summary>
    public int Armed => _timers.Count(t => t.Due is not null);

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state) { Due = DueAt(dueTime) };
        global::System.Collections.Immutable.ImmutableInterlocked.Update(ref _timers, list => list.Add(timer));
        return timer;
    }

    // An infinite due time is a timer not armed, as with a real one.
    private DateTimeOffset? DueAt(TimeSpan dueTime) => dueTime == Timeout.InfiniteTimeSpan ? null : _now + dueTime;

    /// <summary>Moves the clock on, firing each armed timer that comes due on the way, earliest first.</summary>
    public void Advance(TimeSpan by)
    {
        var to = _now + by;
        while (true)
        {
            // Each timer's due time is read once: another thread may disarm it (dispose) between the scan and its use.
            var next = _timers.Select(t => (Timer: t, Due: t.Due)).Where(t => t.Due <= to).OrderBy(t => t.Due).Cast<(FakeTimer Timer, DateTimeOffset? Due)?>().FirstOrDefault();
            if (next is null)
            {
                // A timer another thread armed while the hand was still short of the target is due by it and was missed by the scan above:
                // the hand is put on the target first, and the timers are scanned once more with it there.
                if (_now == to)
                {
                    return;
                }
                _now = to;
                continue;
            }
            _now = next.Value.Due!.Value;
            next.Value.Timer.Due = null;
            next.Value.Timer.Fire();
        }
    }

    /// <summary>Fires the earliest armed timer now, without moving the clock: a real timer that fires a little before its due time.</summary>
    public void FireNextEarly()
    {
        if (_timers.Where(t => t.Due is not null).OrderBy(t => t.Due).FirstOrDefault() is { } next)
        {
            next.Due = null;
            next.Fire();
        }
    }

    private sealed class FakeTimer(FakeClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? Due { get; set; }

        public void Fire() => callback(state);

        // Re-arms from the clock's now (a debounce restarting its quiet period); the period is not modelled, as no user here repeats.
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = clock.DueAt(dueTime);
            return true;
        }

        public void Dispose()
        {
            Due = null;
            global::System.Collections.Immutable.ImmutableInterlocked.Update(ref clock._timers, list => list.Remove(this));
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
