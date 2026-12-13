namespace Pilot.TestShared;

/// <summary>
/// A clock for code that waits synchronously on a <see cref="TimeProvider"/> timer (<c>AtomicFile.Replace</c>, pilot#1790): a timer set on it moves the
/// clock on by its due time and fires at once, so the wait ends with no real time spent and <see cref="Elapsed"/> says how long the code would have
/// waited. Nothing here sleeps, spins or starts a thread; <see cref="Waits"/> is the due time of each timer, in the order they were set.
/// </summary>
internal sealed class SelfAdvancingClock : TimeProvider
{
    private long _ticks;

    /// <summary>How far the clock has moved: the sum of the waits made on it.</summary>
    public TimeSpan Elapsed => TimeSpan.FromTicks(_ticks);

    /// <summary>The due time of every timer set on it, in order.</summary>
    public List<TimeSpan> Waits { get; } = [];

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _ticks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Waits.Add(dueTime);
        _ticks += dueTime.Ticks;
        callback(state);
        return new Fired();
    }

    // The timer is spent as it is made; there is nothing to change or stop.
    private sealed class Fired : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => false;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
