using System.Runtime.InteropServices;
using Pilot.Ui;
using static SDL3.SDL;

namespace Pilot.Buddy;

/// <summary>Registers and releases one global hotkey for the cat's window: a fake in the tests, <see cref="WindowsHotkeyShell"/> in the host.</summary>
public interface IHotkeyShell
{
    /// <summary>True when this platform can have a global hotkey at all.</summary>
    bool Supported { get; }

    /// <summary>Registers the key; false when another program holds it.</summary>
    bool Register(int id, uint modifiers, uint virtualKey);

    /// <summary>Releases the key registered under <paramref name="id"/>.</summary>
    void Unregister(int id);
}

/// <summary>The real hotkey shell: <c>RegisterHotKey</c> on the cat's own window. Elsewhere nothing is supported and nothing registered.</summary>
internal sealed class WindowsHotkeyShell : IHotkeyShell
{
    private nint _hwnd;

    /// <summary>Sets the window the key is registered on; call once it exists.</summary>
    public void Attach(nint hwnd) => _hwnd = hwnd;

    /// <inheritdoc />
    public bool Supported => OperatingSystem.IsWindows();

    /// <inheritdoc />
    public bool Register(int id, uint modifiers, uint virtualKey) => WindowsShell.TryRegisterHotKey(_hwnd, id, modifiers, virtualKey);

    /// <inheritdoc />
    public void Unregister(int id) => WindowsShell.UnregisterHotKeyOf(_hwnd, id);
}

/// <summary>
/// The cat's wake hotkey (#1574): registers the chosen key, records how it stands (registered, taken by another program, off, unsupported) for the
/// GUI's Settings row, and on a press runs <c>summon</c>. Told, never polled: a press arrives as WM_HOTKEY on SDL's message pump. Pure over
/// <see cref="IHotkeyShell"/>, so a test drives it with a fake and no window.
/// </summary>
public sealed class BuddyHotkey(IHotkeyShell shell, Action<BuddyHotkeyStatus> record, Action summon, Action<string>? log = null, Func<bool>? hidden = null)
{
    /// <summary>The id the key is registered under (one hotkey per window).</summary>
    public const int Id = 0x7A71;

    /// <summary>True when this platform can have the global hotkey at all (the real shell's answer).</summary>
    public static bool PlatformSupported => OperatingSystem.IsWindows();

    private int? _registeredChoice;
    private int? _askedChoice;

    /// <summary>How the key stands now.</summary>
    public BuddyHotkeyStatus Status { get; private set; } = new() { State = BuddyHotkeyStatus.Unsupported };

    /// <summary>Brings the registration to <paramref name="settings"/>: a no-op when that choice was already asked for, a release and a fresh try when it changed.</summary>
    public void Apply(BuddySettings settings)
    {
        var choice = settings.HotkeyIndex;
        if (_askedChoice == choice)
        {
            return;
        }
        _askedChoice = choice;
        if (_registeredChoice is not null)
        {
            shell.Unregister(Id);
            _registeredChoice = null;
        }
        if (!shell.Supported)
        {
            Status = new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Unsupported, Key = null };
        }
        else if (BuddySettings.HotkeyBindingOf(choice) is not { } binding)
        {
            Status = new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Off, Key = settings.HotkeyLabel };
        }
        else if (shell.Register(Id, binding.Modifiers, binding.VirtualKey))
        {
            _registeredChoice = choice;
            Status = new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Registered, Key = settings.HotkeyLabel };
        }
        else
        {
            Status = new BuddyHotkeyStatus { State = BuddyHotkeyStatus.Taken, Key = settings.HotkeyLabel };
            // Said once per choice: a re-apply of the same choice returns above.
            log?.Invoke($"pilot-buddy: the hotkey {settings.HotkeyLabel} is taken by another program; the cat wakes by a click instead");
        }
        record(Status);
    }

    /// <summary>A WM_HOTKEY arrived with <paramref name="id"/>; true when it was this key and the cat was summoned. While the cat is hidden (a remote session with the cat off there) nobody could see the chat it would open: the press is ignored.</summary>
    public bool Pressed(int id)
    {
        if (id != Id || _registeredChoice is null)
        {
            return false;
        }
        if (hidden?.Invoke() == true)
        {
            return false;
        }
        summon();
        return true;
    }

    /// <summary>Releases the key; the status file keeps what it said.</summary>
    public void Release()
    {
        if (_registeredChoice is not null)
        {
            shell.Unregister(Id);
            _registeredChoice = null;
        }
        _askedChoice = null;
    }
}

/// <summary>
/// The one hook on SDL's Windows message pump (SDL keeps a single one): it hands each message to every listener, so the session watch and the hotkey
/// share it. Runs on the loop's thread (SDL's pump); never polls.
/// </summary>
internal sealed class WindowsMessageHub : IDisposable
{
    private const int WmHotkey = 0x0312;

    // Kept in a field: SDL holds the native pointer of the delegate, so it must not be collected.
    private WindowsMessageHook? _hook;

    // What replaces the hook on Dispose: the binding's parameter is not nullable, so unhooking installs a hook that lets every message through
    // (true, as OnMessage answers) and does nothing else. Static and in a field because SDL keeps the native pointer of the delegate, so it must
    // not be collected.
    private static readonly WindowsMessageHook PassEverything = (_, _) => true;

    /// <summary>Every message: its number and wParam.</summary>
    public event Action<int, nint>? Message;

    /// <summary>The id of a WM_HOTKEY.</summary>
    public event Action<int>? Hotkey;

    /// <summary>Hooks SDL's pump, once.</summary>
    public void Install()
    {
        if (!OperatingSystem.IsWindows() || _hook is not null)
        {
            return;
        }
        _hook = OnMessage;
        SetWindowsMessageHook(_hook, 0);
    }

    // The MSG is { HWND hwnd; UINT message; WPARAM wParam; LPARAM lParam; ... }: on a 64-bit Windows the message is at 8, wParam at 16.
    private bool OnMessage(nint userdata, nint msg)
    {
        if (msg != 0)
        {
            var message = Marshal.ReadInt32(msg, 8);
            var wParam = Marshal.ReadIntPtr(msg, 16);
            Message?.Invoke(message, wParam);
            if (message == WmHotkey)
            {
                Hotkey?.Invoke((int)wParam);
            }
        }
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_hook is not null)
        {
            SetWindowsMessageHook(PassEverything, 0);
            _hook = null;
        }
    }
}
