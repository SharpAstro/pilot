namespace Pilot.Buddy;

/// <summary>The window-style calls the buddy makes, so a test fakes them and no Win32 call is needed. <see cref="WindowStyle"/> holds the logic over it.</summary>
public interface IWindowStyleApi
{
    /// <summary>The window's current extended style (GWL_EXSTYLE).</summary>
    nint GetExStyle(nint hwnd);

    /// <summary>Writes the window's extended style (GWL_EXSTYLE).</summary>
    void SetExStyle(nint hwnd, nint style);

    /// <summary>Makes the layered window fully opaque (SetLayeredWindowAttributes, alpha 255, LWA_ALPHA).</summary>
    void SetOpaqueLayer(nint hwnd);

    /// <summary>SetWindowPos(hwnd, 0, 0, 0, 0, 0, <paramref name="flags"/>): with SWP_FRAMECHANGED Windows re-reads its cached frame at once.</summary>
    void FrameChanged(nint hwnd, uint flags);
}

/// <summary>
/// Every change to the cat window's extended style (click-through on and off, the tool-window style). The style is written only when it differs
/// from the current one, and each write is followed by SWP_FRAMECHANGED so Windows re-reads its cached frame now, not at some later repaint.
/// </summary>
public sealed class WindowStyle(IWindowStyleApi api)
{
    private const long WsExToolWindow = 0x80, WsExAppWindow = 0x40000, WsExLayered = 0x80000, WsExTransparent = 0x20;

    /// <summary>SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE.</summary>
    public const uint FrameChangedFlags = 0x20 | 0x2 | 0x1 | 0x4 | 0x10;

    /// <summary>Lets every click pass to the window below (a layered, transparent style), or takes that off. hwnd 0 does nothing.</summary>
    public void SetClickThrough(nint hwnd, bool through)
    {
        if (hwnd == 0)
        {
            return;
        }
        var style = api.GetExStyle(hwnd);
        var wanted = through ? (nint)(style | WsExLayered | WsExTransparent) : (nint)(style & ~WsExTransparent);
        // Fully opaque: the layer only exists so the style takes; the pixels' own alpha still decides what blends. Set before the frame
        // change, so the re-read frame already has its layer attributes and the layered window never shows unset.
        Write(hwnd, style, wanted, through ? api.SetOpaqueLayer : null);
    }

    /// <summary>Makes the window a tool window: no taskbar button and no Alt+Tab entry. hwnd 0 does nothing.</summary>
    public void HideFromTaskbar(nint hwnd)
    {
        if (hwnd == 0)
        {
            return;
        }
        var style = api.GetExStyle(hwnd);
        Write(hwnd, style, (nint)((style | WsExToolWindow) & ~WsExAppWindow));
    }

    private void Write(nint hwnd, nint current, nint wanted, Action<nint>? beforeFrame = null)
    {
        if (wanted == current)
        {
            return;
        }
        api.SetExStyle(hwnd, wanted);
        beforeFrame?.Invoke(hwnd);
        api.FrameChanged(hwnd, FrameChangedFlags);
    }
}
