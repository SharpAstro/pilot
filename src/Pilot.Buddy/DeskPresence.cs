using System.Runtime.InteropServices;
using Pilot.Ui;

namespace Pilot.Buddy;

/// <summary>
/// Whether the person is at the desk (#1846): the screen lock and the time since the last mouse or keyboard input. A fake in the tests, <see cref="WindowsDeskPresence"/> in the host. It is told, never polled: <see cref="Changed"/> fires on a lock or unlock.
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

/// <summary>
/// The real desk presence on Windows (#1846). The lock comes from <c>WTS_SESSION_LOCK</c> (7) and <c>WTS_SESSION_UNLOCK</c> (8) of <c>WM_WTSSESSION_CHANGE</c>,
/// read on the shared <see cref="WindowsMessageHub"/>; the window is registered for session notifications once, by <see cref="WindowsSessionKind"/>, so this
/// only listens. The idle time is <c>GetLastInputInfo</c> read when asked, so the host reads it only at its own wake deadlines: no timer and no loop here.
/// It starts unlocked: the lock state of a session is not cheaply readable at start, and a cat that starts while the screen is locked is absent anyway
/// until the first message. Elsewhere than Windows it is never locked and never idle.
/// </summary>
internal sealed class WindowsDeskPresence : IDeskPresence, IDisposable
{
    private const int WmWtsSessionChange = 0x02B1;
    private const int WtsSessionLock = 7, WtsSessionUnlock = 8;

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    private WindowsMessageHub? _hub;
    private volatile bool _locked;

    /// <inheritdoc />
    public bool Locked => _locked;

    /// <inheritdoc />
    public TimeSpan IdleFor
    {
        get
        {
            if (!OperatingSystem.IsWindows())
            {
                return TimeSpan.Zero;
            }
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            // Both are 32-bit millisecond tick counts: the unsigned difference is right across the wrap (about every 49 days).
            return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
        }
    }

    /// <inheritdoc />
    public event Action? Changed;

    /// <summary>Listens on the hub for the lock and unlock messages.</summary>
    public void Watch(WindowsMessageHub hub)
    {
        if (_hub is not null)
        {
            return;
        }
        _hub = hub;
        hub.Message += OnMessage;
    }

    // Internal so a test hands it the message and its code.
    internal void OnMessage(int message, nint wParam)
    {
        if (message == WmWtsSessionChange && (int)wParam is WtsSessionLock or WtsSessionUnlock)
        {
            _locked = (int)wParam == WtsSessionLock;
            Changed?.Invoke();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_hub is not null)
        {
            _hub.Message -= OnMessage;
            _hub = null;
        }
    }
}
