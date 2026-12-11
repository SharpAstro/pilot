using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Pilot.Node;

/// <summary>
/// Hears a Windows shutdown, restart or logoff (#1765). A console process that loads user32 gets no CTRL_SHUTDOWN or CTRL_LOGOFF, which is why the
/// 2026-12-11 power-off left no line; Windows sends WM_QUERYENDSESSION and WM_ENDSESSION to top-level windows instead. So a background thread owns a
/// hidden top-level window (a message-only window gets no broadcast) and pumps it with GetMessage, which blocks: no spin. WM_ENDSESSION with
/// wParam TRUE writes the record's exit reason and one node.log line before the window procedure returns; the next start reads the reason and its time.
/// </summary>
internal sealed partial class SessionEndWatcher : IDisposable
{
    internal const string ReasonPrefix = "windows session end:";

    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmQueryEndSession = 0x0011;
    private const uint WmEndSession = 0x0016;
    private const uint EndSessionCloseApp = 0x00000001;
    private const uint EndSessionCritical = 0x40000000;
    private const uint EndSessionLogoff = 0x80000000;
    private const int ErrorClassAlreadyExists = 1410;
    private const string ClassName = "PilotNodeSessionEnd";

    private static readonly ConcurrentDictionary<nint, SessionEndWatcher> ByWindow = new();

    private readonly Action<string> _say;
    private readonly NodeExitRecord? _record;
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile bool _disposed;
    private Thread? _thread;
    private string? _failed;

    private SessionEndWatcher(Action<string> say, NodeExitRecord? record)
    {
        _say = say;
        _record = record;
    }

    /// <summary>The hidden window's handle, for a test to send it the end-session messages; 0 once it is gone.</summary>
    internal nint Window { get; private set; }

    /// <summary>The thread that pumps the window; a test joins it, with a deadline, after <see cref="Dispose"/>.</summary>
    internal Thread? Thread => _thread;

    /// <summary>
    /// Starts the watcher; null (with one log line) when this is not Windows or the window cannot be created (no interactive desktop).
    /// Waits for the thread to say it is up on an event, bounded by <paramref name="readyWithin"/>.
    /// </summary>
    public static SessionEndWatcher? Start(Action<string> say, NodeExitRecord? record, TimeSpan? readyWithin = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        var watcher = new SessionEndWatcher(say, record);
        watcher._thread = new Thread(watcher.Pump) { IsBackground = true, Name = "session-end-watcher" };
        watcher._thread.Start();
        if (!watcher._ready.Wait(readyWithin ?? TimeSpan.FromSeconds(5)) || watcher._failed is not null)
        {
            say($"pilot-node: no session-end watcher ({watcher._failed ?? "its window did not come up in time"}); a Windows shutdown or logoff will not be written as the exit reason");
            watcher.Dispose();
            return null;
        }
        return watcher;
    }

    /// <summary>The reason text for the lParam of WM_ENDSESSION: a logoff, or a shutdown or restart (Windows does not say which), plus the flags.</summary>
    internal static string ReasonFor(nint lParam)
    {
        var flags = unchecked((uint)(long)lParam);
        var kind = (flags & EndSessionCloseApp) != 0 ? "app close by the Restart Manager" : (flags & EndSessionLogoff) != 0 ? "logoff" : "shutdown or restart";
        var names = new List<string>();
        if ((flags & EndSessionCloseApp) != 0) { names.Add("ENDSESSION_CLOSEAPP"); }
        if ((flags & EndSessionCritical) != 0) { names.Add("ENDSESSION_CRITICAL"); }
        if ((flags & EndSessionLogoff) != 0) { names.Add("ENDSESSION_LOGOFF"); }
        return $"{ReasonPrefix} {kind} (flags 0x{flags.ToString("X8", CultureInfo.InvariantCulture)}{(names.Count > 0 ? ": " + string.Join(", ", names) : "")})";
    }

    private unsafe void Pump()
    {
        nint window = 0;
        try
        {
            var instance = GetModuleHandleW(null);
            fixed (char* name = ClassName)
            {
                var wc = new WndClassExW
                {
                    Size = (uint)sizeof(WndClassExW),
                    WndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&WindowProc,
                    Instance = instance,
                    ClassName = name,
                };
                if (RegisterClassExW(&wc) == 0 && Marshal.GetLastWin32Error() != ErrorClassAlreadyExists)
                {
                    _failed = $"the window class could not be registered, error {Marshal.GetLastWin32Error()}";
                    return;
                }
                // A plain top-level window that is never shown: WS_OVERLAPPED, no parent (a message-only parent would get no WM_ENDSESSION).
                window = CreateWindowExW(0, name, name, 0, 0, 0, 0, 0, 0, 0, instance, 0);
            }
            if (window != 0 && _disposed)
            {
                // Start gave up waiting for this thread: end the pump now rather than pumping for the rest of the process.
                DestroyWindow(window);
                window = 0;
                return;
            }
            if (window == 0)
            {
                _failed = $"the window could not be created, error {Marshal.GetLastWin32Error()}";
                return;
            }
            ByWindow[window] = this;
            Window = window;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            _failed = e.Message;
            return;
        }
        finally
        {
            _ready.Set();
        }
        // GetMessage blocks until a message comes: no spin. It returns 0 on WM_QUIT (posted by WM_DESTROY) and -1 on error.
        while (GetMessageW(out var msg, 0, 0, 0) > 0)
        {
            DispatchMessageW(in msg);
        }
        ByWindow.TryRemove(window, out _);
        Window = 0;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WindowProc(nint window, uint message, nint wParam, nint lParam)
    {
        try
        {
            switch (message)
            {
                case WmQueryEndSession:
                    // Say yes and nothing else: the node never vetoes the end of the session.
                    return 1;
                case WmEndSession:
                    if (wParam != 0 && ByWindow.TryGetValue(window, out var watcher))
                    {
                        watcher.Ended(ReasonFor(lParam), closeApp: (unchecked((uint)(long)lParam) & EndSessionCloseApp) != 0);
                    }
                    return 0;
                case WmClose:
                    DestroyWindow(window);
                    return 0;
                case WmDestroy:
                    PostQuitMessage(0);
                    return 0;
            }
        }
        catch (Exception)
        {
            // An exception must not cross into the OS's message dispatch.
        }
        return DefWindowProcW(window, message, wParam, lParam);
    }

    private void Ended(string reason, bool closeApp)
    {
        _say($"pilot-node: {reason}");
        // The Restart Manager closing one app (an installer, servicing) does not end the session, so no lasting exit reason is written for it.
        if (!closeApp) { _record?.Planned(reason); }
    }

    /// <summary>Closes the window so the pump and the thread end.</summary>
    public void Dispose()
    {
        _disposed = true;
        var window = Window;
        if (window != 0)
        {
            PostMessageW(window, WmClose, 0, 0);
        }
        if (_thread is { } t && t != Thread.CurrentThread)
        {
            t.Join(TimeSpan.FromSeconds(5));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WndClassExW
    {
        public uint Size;
        public uint Style;
        public nint WndProc;
        public int ClsExtra;
        public int WndExtra;
        public nint Instance;
        public nint Icon;
        public nint Cursor;
        public nint Background;
        public char* MenuName;
        public char* ClassName;
        public nint IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Msg
    {
        public nint Window;
        public uint Message;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    [LibraryImport("kernel32.dll")]
    private static unsafe partial nint GetModuleHandleW(char* name);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial ushort RegisterClassExW(WndClassExW* wc);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static unsafe partial nint CreateWindowExW(uint exStyle, char* className, char* title, uint style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial int GetMessageW(out Msg msg, nint window, uint min, uint max);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(in Msg msg);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int code);
}
