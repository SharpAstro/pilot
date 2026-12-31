namespace Pilot.Node.Tests.Remote;

/// <summary>Both of a computer's clocks, moved by the test: that of the day, and the one that only runs while the computer is awake. Its timers are the real ones.</summary>
internal sealed class RemoteTime(DateTimeOffset start) : TimeProvider
{
    private long _passed;
    private long _awake;

    public override DateTimeOffset GetUtcNow() => start + TimeSpan.FromTicks(Interlocked.Read(ref _passed));

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => Interlocked.Read(ref _awake);

    /// <summary>Time that passes.</summary>
    public void Pass(TimeSpan time)
    {
        Interlocked.Add(ref _passed, time.Ticks);
        Interlocked.Add(ref _awake, time.Ticks);
    }

    /// <summary>Time that passes while the computer sleeps, on some systems: the second clock stands still.</summary>
    public void Sleep(TimeSpan time) => Interlocked.Add(ref _passed, time.Ticks);

    /// <summary>Somebody sets the clock of the day.</summary>
    public void SetBack(TimeSpan time) => Interlocked.Add(ref _passed, -time.Ticks);
}
