using Pilot.Ui;

namespace Pilot.Buddy;

/// <summary>
/// Whether the person is at the desk (#1846): the screen lock and the time since the last mouse or keyboard input. A fake in the tests; the Windows one
/// comes in a later leg. It is told, never polled: <see cref="Changed"/> fires on a lock or unlock.
/// </summary>
public interface IDeskPresence
{
    /// <summary>True while the screen is locked.</summary>
    bool Locked { get; }

    /// <summary>How long since the last mouse or keyboard input.</summary>
    TimeSpan IdleFor { get; }

    /// <summary>Raised on a lock or unlock; may come from any thread.</summary>
    event Action? Changed;
}

/// <summary>
/// Turns the desk presence into the model's away state: away is a locked screen, or idle for the away time or more (<see cref="BuddySettings.AwayAfter"/>).
/// Pure: no timer, no thread, no loop. The host calls <see cref="Update"/> at the start, on <see cref="IDeskPresence.Changed"/>, on a settings change and
/// at <see cref="NextCheck"/>, so nothing polls. The caller holds the gate.
/// </summary>
public sealed class AwayWatch(IDeskPresence presence, BuddyModel model, Func<BuddySettings> settings, TimeProvider time)
{
    /// <summary>True when the person counts as away now.</summary>
    public bool Away => presence.Locked || settings().AwayAfter is { } after && presence.IdleFor >= after;

    /// <summary>Tells the model whether the person is away.</summary>
    public void Update() => model.SetAway(Away);

    /// <summary>
    /// When idle time will reach the away time, for the host to wait until (a deadline, not a poll); null when nothing is due: already away, or only a lock counts.
    /// New input before then moves it later, so the host asks again when it wakes.
    /// </summary>
    public DateTimeOffset? NextCheck => Away || settings().AwayAfter is not { } after ? null : time.GetUtcNow() + (after - presence.IdleFor);
}
