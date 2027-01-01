using Pilot.Ui;
using DIR.Lib;
using Pilot.Contracts;
using SdlVulkan.Renderer;
using SharpAstro.AppShell;
using SharpAstro.Png;
using static SDL3.SDL;

namespace Pilot.Buddy;

/// <summary>
/// The desktop cat's window (DSN-2 v5): a transparent, borderless, always-on-top SDL window with no taskbar entry, built as SdlVulkan.Renderer's
/// TransparencyProbe "buddy" does it (a hidden ordinary window makes the shared device, then <c>CreateTransparentWindow</c> and a context on
/// <c>DeviceFor</c>). It draws only on a change and sleeps on the SDL event queue in between, waking for the next timer (the breath, the end of good
/// news, the end of a snooze); the shape of what was drawn is the window's click-through region.
/// </summary>
internal sealed class BuddyHost : IBuddyWindow, IBuddySurface, IDisposable
{
    /// <summary>The longest the loop sleeps without a reason: a deadline for the wait, not a poll (every change wakes it sooner).</summary>
    private static readonly TimeSpan LongestSleep = TimeSpan.FromSeconds(30);

    private readonly BuddyOptions _options;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly SdlVulkan.Renderer.FrameSchedule _schedule;
    private readonly BuddyModel _model;
    private readonly BuddyFeed _feed;
    private readonly BuddyChat _chat;
    private readonly BuddyRelay _relay;
    private readonly BuddyDesk _desk;
    private readonly BuddyFramePolicy _policy;
    private readonly string _settingsPath = BuddySettings.DefaultPath;
    private readonly string _font = Path.Combine(AppContext.BaseDirectory, "Fonts", "DejaVuSans.ttf");
    private BuddySettings _settings;
    private BuddyTheme.Reading _theme;
    private int _desktopChanged;
    private readonly DesktopSettingsWatcher _desktopWatcher;
    private readonly EventHandler<DesktopSettingsChangedEventArgs> _onDesktopChanged;
    private bool _snoozeSeen;
    private readonly WindowsSessionKind _session = new();
    private readonly BuddyPresence _presence;
    private int _sessionChanged;
    private readonly WindowsDeskPresence _deskPresence = new();
    private readonly AwayWatch _away;
    private readonly WindowsMessageHub _hub = new();
    private readonly WindowsHotkeyShell _hotkeyShell = new();
    private readonly BuddyHotkey _hotkey;
    private BuddySettingsWatcher? _watcher;
    private BuddySettings? _fromDisk;

    private SdlVulkanApp? _app;
    // What the open step makes and the close step (Dispose) lets go, held together: all four exist or none does, so an entry point takes the whole
    // with one pattern and never one member without the others.
    private OpenWindow? _open;
    private float _scale = 1f;

    // The text scale cards and bubbles draw at (Windows text size, cut to fit), fixed at start with the window's measure.
    private float _textScale = 1f;

    // The compare-and-refit of Windows' text size (#1746): made once the window exists, asked on a desktop change, a display event and a change of Monitor.
    private BuddyTextFollow? _follow;
    private float _density = 1f;
    private float _pointerX, _pointerY;
    private int _pixelWidth, _pixelHeight, _unitWidth, _unitHeight;
    private uint _wakeEvent;
    private int _wakePending;
    private bool _running = true;

    private nint _handCursor, _arrowCursor, _textCursor;
    private BuddyCursor _cursorShown;

    // The hand over a pressable hit, the I-beam over the chat input, the arrow elsewhere; created once, set only when it changes.
    private void ShowCursor(BuddyCursor kind)
    {
        if (kind == _cursorShown)
        {
            return;
        }
        _cursorShown = kind;
        switch (kind)
        {
            case BuddyCursor.Hand:
                _handCursor = _handCursor != 0 ? _handCursor : CreateSystemCursor(SystemCursor.Pointer);
                SetCursor(_handCursor);
                break;
            case BuddyCursor.IBeam:
                _textCursor = _textCursor != 0 ? _textCursor : CreateSystemCursor(SystemCursor.Text);
                SetCursor(_textCursor);
                break;
            default:
                _arrowCursor = _arrowCursor != 0 ? _arrowCursor : CreateSystemCursor(SystemCursor.Default);
                SetCursor(_arrowCursor);
                break;
        }
    }

    public BuddyHost(BuddyOptions options, Action<string> log, NodeClient client, IGuiHandOff handOff, bool otherNode = false)
    {
        _options = options;
        _log = log;
        _settings = BuddySettings.Load(_settingsPath);
        _theme = BuddyTheme.Read();
        // AppShell's hidden settings window follows Windows accent and light/dark changes live. Changed is raised on its thread: it only
        // marks the change and wakes the loop; the frame re-reads AppShell's in-memory snapshot. Disposed in Dispose, never from Changed.
        _desktopWatcher = DesktopSettings.StartWatching();
        DesktopSettings.Changed += _onDesktopChanged = (_, _) =>
        {
            Interlocked.Exchange(ref _desktopChanged, 1);
            Wake();
        };
        _schedule = new SdlVulkan.Renderer.FrameSchedule(_time, () => Environment.CpuUsage.TotalTime);
        _model = new BuddyModel(_time);
        _feed = new BuddyFeed(_model, _time, () => _settings) { OtherNode = otherNode };
        _chat = new BuddyChat(new NodeBuddyClient(client), handOff, () => _feed.ChatDisabledReason, _gate) { NoticeFrom = () => _feed.ChatNotice };
        _relay = new BuddyRelay(_model, _feed, _time, _gate);
        _desk = new BuddyDesk(_model, _feed, _chat, handOff, this, () => _settings, Apply, _time, TimeZoneInfo.Local, _gate, Wake, log);
        _presence = new BuddyPresence(_session, _feed, () => _settings, ShowWindow);
        _away = new AwayWatch(_deskPresence, _model, () => _settings, _time);
        // The one other wake: the end of a snooze or the moment idle reaches the away time, whichever is first (a deadline, not a poll).
        _policy = new BuddyFramePolicy(_model, () => _desk.Version, _desk.ContentKey, () => EarlierOf(_settings.SnoozedUntil, _away.NextCheck), _time, () => _presence.Hidden);
        _model.LongSleep = _settings.LongSleep;
        _hotkey = new BuddyHotkey(_hotkeyShell, status => status.Save(BuddyHotkeyStatus.DefaultPath), () =>
        {
            // WM_HOTKEY arrives on SDL's pump, the loop's thread: under the gate as the other event handlers, then a wake so the frame is drawn.
            lock (_gate)
            {
                _desk.Summon();
            }
            Wake();
        }, log, () =>
        {
            // The hidden-cat guard lives in BuddyHotkey.Pressed, where a test reaches it; the host only answers whether the cat is hidden now.
            lock (_gate)
            {
                return _presence.Hidden;
            }
        });
        _hub.Hotkey += id => _hotkey.Pressed(id);
        Link = new BuddyNodeLink(client, _feed, _chat, _gate, Wake, log, TimeSpan.FromSeconds(5));
        Relay = _relay;
        _relay.Changed = Wake;
        _relay.MemoryReport = MemoryReport;
        _relay.OpenSettings = _desk.ShowSettings;
        // A console or remote connect arrives on SDL's message pump: it is noted and the loop woken, never polled.
        _session.Changed += () =>
        {
            Interlocked.Exchange(ref _sessionChanged, 1);
            Wake();
        };
        // A lock or unlock arrives on the same pump: the loop is woken at once and updates the watch on its next turn. A return from idle has no event: it is seen at the loop's next
        // wake (at most LongestSleep), and the idle is read only there, under the gate, never by a timer of its own.
        _deskPresence.Changed += () =>
        {
            Wake();
        };
    }

    /// <summary>The window, its Vulkan context and renderer, and the stage that draws into them: made once when the window opens, disposed with the host.</summary>
    private sealed class OpenWindow(SdlVulkanWindow window, VulkanContext context, VkRenderer renderer, BuddyStage stage) : IDisposable
    {
        public SdlVulkanWindow Window { get; } = window;

        public VulkanContext Context { get; } = context;

        public VkRenderer Renderer { get; } = renderer;

        public BuddyStage Stage { get; } = stage;

        public void Dispose()
        {
            Renderer.Dispose();
            Context.Dispose();
            Window.Dispose();
        }
    }

    private static DateTimeOffset? EarlierOf(DateTimeOffset? a, DateTimeOffset? b) => a is null ? b : b is null ? a : a < b ? a : b;

    // Shows or hides the window for the presence rule; a window shown again draws its scene at once.
    private void ShowWindow(bool shown)
    {
        if (_open is not { } open)
        {
            return;
        }
        if (shown)
        {
            ShowWindow();
            _policy.Redraw();
        }
        else
        {
            HideWindow(open.Window.Handle);
        }
    }

    /// <summary>The reader of the node's stream, started by <see cref="Run"/>.</summary>
    public BuddyNodeLink Link { get; }

    /// <summary>The end of the pipe the MCP server talks to.</summary>
    public BuddyRelay Relay { get; }

    /// <summary>Wakes the loop from any thread; any number of calls before it looks are one wake.</summary>
    public void Wake()
    {
        if (_wakeEvent == 0 || Interlocked.Exchange(ref _wakePending, 1) != 0)
        {
            return;
        }
        var evt = default(Event);
        evt.User.Type = _wakeEvent;
        PushEvent(ref evt);
    }

    /// <summary>Opens the window and runs until it is closed, a capture is done or <c>--exit-after</c> ends it.</summary>
    public int Run(CancellationToken cancellationToken)
    {
        if (!Init(InitFlags.Video | InitFlags.Events))
        {
            _log($"pilot-buddy: SDL did not start: {GetError()}");
            return 1;
        }
        _wakeEvent = RegisterEvents(1);
        // The GUI's Settings pane writes the same file: a different one on disk is taken up by the loop (no polling, the watcher's timer wakes it).
        _watcher = new BuddySettingsWatcher(_settingsPath, changed =>
        {
            Volatile.Write(ref _fromDisk, changed);
            Wake();
        });
        // Switched off since the program looked at its start: the watcher knows the file as it is by now, and so says nothing of it.
        if (_options.Capture is null && !BuddySettings.Load(_settingsPath).IsOn)
        {
            _log("pilot-buddy: switched off on pilot's Settings page while it started, leaving");
            return 0;
        }
        // The faces for Chinese, other scripts and symbols are looked for while SDL and the device come up, so the first measure below has them without waiting.
        _ = Task.Run(WindowFonts.Find);
        _app = SdlVulkanApp.Create(appMetadata: new SdlAppMetadata(Name: "pilot-buddy", Version: null, Identifier: "com.sharpastro.pilot.buddy"));
        // No ordinary hidden window first (the probe makes one): CreateTransparentWindow makes the shared device from its own surface, so the extra window,
        // its swapchain and its context are memory the cat never needed (#1381 section 11).

        // The window is measured from the cat at the largest size, whatever is chosen now (the swapchain is not recreated): Large is only about 30 design px taller
        // than Medium, so a later choice of any size draws at once and the window never has to follow it.
        // The scale drawn is Windows' text size, cut only as far as the tallest card needs to fit above the cat on its display (decided below, once the
        // window says how many window units a design pixel is). The window first opens at the plain 1.0 measure.
        DesktopTextScale.LogOnce(_log);
        _log($"pilot-buddy: {WindowFonts.Find()}");
        var largestCat = BuddySettings.SizeScales.Max();
        var (designWidth, designHeight) = BuddyWindowSize.Measure(_font, largestCat);
        var window = _app.CreateTransparentWindow("pilot-buddy", (int)designWidth, (int)designHeight, borderless: true, alwaysOnTop: true, focusable: true, hidden: true);
        // A step failing before the OpenWindow exists would leave the window, context and renderer made so far with no owner (Dispose only knows _open):
        // they are let go here, newest first, and the failure goes on.
        VulkanContext? context = null;
        VkRenderer? renderer = null;
        try
        {
            // The design is drawn at the display's scale: the window is asked for that many pixels, and the scale is what it got.
            var wanted = Math.Max(window.DisplayScale, 1f);
            window.SetSizeInPixels((int)MathF.Ceiling(designWidth * wanted), (int)MathF.Ceiling(designHeight * wanted));
            window.GetSizeInPixels(out var probeWidth, out _);
            GetWindowSize(window.Handle, out var probeUnits, out _);
            // Window units per design pixel, as CatBox converts them: the display's own density is the pixels per window unit.
            var unitsPerDesign = probeWidth > 0 && probeUnits > 0 ? wanted * probeUnits / probeWidth : 1f;
            var fit = BuddyTextScale.Fit(_font, (float)DesktopTextScale.Factor, BuddyPlacement.Chosen(Displays(), _settings.Monitor), unitsPerDesign, largestCat);
            _textScale = fit.Scale;
            if (fit.CutReason is { } cut)
            {
                _log($"pilot-buddy: text scale {fit.Factor:0.##} cut to {fit.Scale:0.##}: {cut}");
            }
            (designWidth, designHeight) = BuddyWindowSize.Measure(_font, largestCat, _textScale);
            window.SetSizeInPixels((int)MathF.Ceiling(designWidth * wanted), (int)MathF.Ceiling(designHeight * wanted));
            window.GetSizeInPixels(out _pixelWidth, out _pixelHeight);
            GetWindowSize(window.Handle, out _unitWidth, out _unitHeight);
            _density = _unitWidth > 0 ? (float)_pixelWidth / _unitWidth : 1f;
            _scale = _pixelWidth / designWidth;

            context = VulkanContext.CreateTransparentForSharedDevice(_app.DeviceFor(window), window, (uint)_pixelWidth, (uint)_pixelHeight);
            // One SDF atlas page of AtlasPageDim squared (the renderer's default is 2048, 4 MB of R8 and its upload ring): the cat draws a few dozen glyphs, and a
            // page appends when one fills, so a small first page costs nothing later.
            // A glyph the warm-up missed is made in the frame that meets it, not on another thread as a window has it by default: the policy asks for
            // two more frames at most (MostAtlasRedraws) and the buddy then rests, so one that came later would stay a gap in the text.
            renderer = new VkRenderer(context, (uint)_pixelWidth, (uint)_pixelHeight, sdfInitialAtlasDim: AtlasPageDim) { RasterizeGlyphsInBackground = false };
            _warmer = new BuddyGlyphWarmer(new RendererAtlas(renderer, _font));
            var stage = new BuddyStage(this, _model, _policy, () => _settings, () => BuddyTheme.PaletteFor(_theme), Displays, CatBox, () => _desk.CardFactory<RgbaImage>(),
                geometry => _desk.Geometry = geometry, _font, _pixelWidth, _pixelHeight, _unitWidth, _unitHeight, _scale, _warmer, _textScale);
            _open = new OpenWindow(window, context, renderer, stage);
            _follow = new BuddyTextFollow(_font, largestCat, _textScale);
        }
        catch
        {
            renderer?.Dispose();
            context?.Dispose();
            window.Dispose();
            throw;
        }
        _log($"pilot-buddy: window {_pixelWidth}x{_pixelHeight} px at scale {_scale:0.##}, IsTransparent {window.IsTransparent}, AlphaPresentation {context.AlphaPresentation}, "
            + $"text scale {DesktopTextScale.Factor:0.##} drawn at {_textScale:0.##}{(_textScale < Math.Clamp(DesktopTextScale.Factor, 1, 2.25) ? " (cut to fit, reason logged above)" : string.Empty)}, theme {(_theme.Dark ? "dark" : "bright")}{(_theme.Reason is { } reason ? $" ({reason})" : string.Empty)}");

        WindowsShell.HideFromTaskbar(window.GetNativeWindowHandle());
        Place();
        // The first frame is drawn (and its shape set) before the window is shown, so it never shows empty.
        lock (_gate)
        {
            DrawFrame();
        }
        // A capture looks at the screen under the window first without it: whatever the desktop shows there is the known backdrop.
        _backdrop = _options.Capture is null ? null : Grab();
        _session.Watch(window.GetNativeWindowHandle(), _hub);
        _deskPresence.Watch(_hub);
        _hub.Install();
        _hotkeyShell.Attach(window.GetNativeWindowHandle());
        lock (_gate)
        {
            _hotkey.Apply(_settings);
            _presence.Update();
        }
        if (!_presence.Hidden)
        {
            window.Show();
            window.SetAlwaysOnTop(true);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Link.RunAsync(linked.Token);
        // A capture is the window up for --hold (the frame drawn, the compositor given its time), then one look at the screen.
        var deadline = _options.Capture is not null ? _time.GetUtcNow() + _options.Hold
            : _options.ExitAfter is { } after ? _time.GetUtcNow() + after : (DateTimeOffset?)null;
        var exit = 0;
        try
        {
            Loop(deadline);
            if (_options.Capture is { } path)
            {
                exit = TakeCapture(path);
            }
        }
        finally
        {
            linked.Cancel();
            _log(_policy.Summary());
        }
        return exit;
    }

    /// <summary>The cat's own box in window units, at the size chosen now: what Free placement keeps on the work area.</summary>
    private BuddyPlacement.CatBox CatBox()
    {
        var unit = _scale / _density;
        var cs = _settings.SizeScale;
        return new BuddyPlacement.CatBox((int)MathF.Round((GrumpCat.Width + 4) * cs * unit), (int)MathF.Round((GrumpCat.CushionY + GrumpCat.CushionHeight) * cs * unit), (int)MathF.Round(BuddyScene.Margin * unit));
    }

    /// <summary>The side of the first SDF atlas page: 1024 squared holds the cat's glyphs (the printable ASCII of the card and bubble text) with room to spare.</summary>
    private const int AtlasPageDim = 1024;

    private BuddyGlyphWarmer? _warmer;

    // The renderer's atlas as the warmer sees it; an SDF glyph is rasterised at one size and scaled, so the size passed is only the key's.
    // Each glyph in the face Pen draws it from: one the UI face lacks would be warmed as nothing and come a frame late.
    private sealed class RendererAtlas(VkRenderer renderer, string font) : IBuddyAtlas
    {
        public void PreWarm(System.Text.Rune glyph) => renderer.PreWarmSdfGlyph(WindowFonts.For(font)?.TryResolveFont(glyph) ?? font, 14, glyph);
    }

    /// <summary>The memory report the cat's MCP tool serves (read under the gate, so the window and the mirror are not changing).</summary>
    private string MemoryReport()
    {
        lock (_gate)
        {
            return new BuddyMemory(
                () => _open?.Context is { } context ? new BuddyGpuFacts(
                    (int)context.SwapchainWidth, (int)context.SwapchainHeight, null, context.MainTargetHasDepth, AtlasPageDim, _warmer?.Warmed ?? 0, context.AlphaPresentation.ToString()) : null,
                () =>
                {
                    var m = _feed.Mirror;
                    return new BuddyMirrorCounts(m.Cards.Count, m.Sessions.Count, m.Flights.Count, m.Legs.Count, m.Merges.Count, m.Jobs.Count, m.Issues.Count);
                }).Report();
        }
    }

    private byte[]? _backdrop;

    /// <summary>The screen under the window now, RGBA, or null.</summary>
    private byte[]? Grab()
    {
        if (_open is not { } open)
        {
            return null;
        }
        open.Window.GetPosition(out var x, out var y);
        return WindowsShell.CaptureScreen((int)(x * _density), (int)(y * _density), _pixelWidth, _pixelHeight);
    }

    /// <summary>
    /// Writes the screen under the window to <paramref name="path"/> (and the backdrop alone beside it), and says in the log what it shows: whether the
    /// corner away from the cat is the backdrop (transparent and clicks through) and the cat's body is not (drawn).
    /// </summary>
    private int TakeCapture(string path)
    {
        var after = Grab();
        if (_open is not { } open || after is null || _backdrop is null)
        {
            _log("pilot-buddy: the screen could not be captured (not Windows, or no display)");
            return 1;
        }
        if (_desk.Geometry is not { } geometry)
        {
            _log("pilot-buddy: the screen could not be captured (the cat has drawn no frame yet)");
            return 1;
        }
        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (folder is { Length: > 0 })
        {
            Directory.CreateDirectory(folder);
        }
        File.WriteAllBytes(path, PngWriter.Encode(after, _pixelWidth, _pixelHeight));
        var backdropPath = Path.ChangeExtension(path, ".backdrop.png");
        File.WriteAllBytes(backdropPath, PngWriter.Encode(_backdrop, _pixelWidth, _pixelHeight));

        var layout = geometry.Layout;
        var cornerX = layout.CatX < _pixelWidth / 2f ? _pixelWidth - 16 : 2;
        var cornerY = layout.CatY < _pixelHeight / 2f ? _pixelHeight - 16 : 2;
        var corner = MeanDifference(after, _backdrop, cornerX, cornerY, 14, 14);
        var body = MeanDifference(after, _backdrop, (int)(layout.CatX + 80 * layout.CatDevice), (int)(layout.CatY + 70 * layout.CatDevice), (int)(40 * layout.CatDevice), (int)(20 * layout.CatDevice));
        // Where a click at the cat's body would go, as the desktop says: this window (caught) or another (through).
        open.Window.GetPosition(out var wx, out var wy);
        var at = WindowsShell.WindowAt((int)(wx * _density + layout.CatX + 100 * layout.CatDevice), (int)(wy * _density + layout.CatY + 80 * layout.CatDevice));
        var clicks = at == 0 ? "unknown" : at == open.Window.GetNativeWindowHandle() ? "caught by the cat" : "passing through to the window below";
        _log($"pilot-buddy: capture {path} (backdrop alone: {backdropPath}); AlphaPresentation {open.Context.AlphaPresentation}; "
            + $"mean difference from the backdrop per channel: corner {corner} (0 means transparent), cat's body {body} (more than 20 means drawn); a click on the cat's body is {clicks} (click-through is {(_clickThrough ? "on" : "off")}); "
            + (corner < 3 && body > 20 ? "VERDICT: as expected" : "VERDICT: NOT as expected, look at the pictures"));
        return corner < 3 && body > 20 ? 0 : 3;
    }

    private int MeanDifference(byte[] a, byte[] b, int x, int y, int w, int h)
    {
        long sum = 0;
        var count = 0;
        for (var j = Math.Max(0, y); j < Math.Min(_pixelHeight, y + h); j++)
        {
            for (var i = Math.Max(0, x); i < Math.Min(_pixelWidth, x + w); i++)
            {
                var at = (j * _pixelWidth + i) * 4;
                sum += Math.Abs(a[at] - b[at]) + Math.Abs(a[at + 1] - b[at + 1]) + Math.Abs(a[at + 2] - b[at + 2]);
                count += 3;
            }
        }
        return count == 0 ? 0 : (int)(sum / count);
    }

    private void Loop(DateTimeOffset? deadline)
    {
        while (_running)
        {
            DateTimeOffset wakeAt;
            lock (_gate)
            {
                if (Interlocked.Exchange(ref _sessionChanged, 0) == 1)
                {
                    _presence.Update();
                }
                // Every turn: a lock or unlock (flagged and woken), a return from idle (the next wake) or the away time reached (a deadline in NextWake).
                _away.Update();
                TakeFromDisk();
                if (!_running)
                {
                    // Switched off: it leaves now, and not after its next sleep.
                    return;
                }
                ApplyTextInput();
                SnoozeEnded();
                // A desktop accent or light/dark change asks for a frame at once: consumed before NeedsFrame, which draws only on change.
                if (Interlocked.Exchange(ref _desktopChanged, 0) == 1)
                {
                    _theme = BuddyTheme.Read();
                    // Windows' Text size is read from AppShell's snapshot beside the accent (the watcher set the flag; no registry read here): the window follows it.
                    RefitText();
                    _policy.Redraw();
                }
                // In Free the cat walks off the nearest side and its paw badge sits on that screen edge: the window follows the phase (the dropped place comes back with the cat).
                _open?.Stage.Turn();
                PlaceCandidates();
                wakeAt = _policy.NextWake;
            }
            var now = _time.GetUtcNow();
            if (deadline is { } end)
            {
                if (now >= end)
                {
                    return;
                }
                wakeAt = wakeAt < end ? wakeAt : end;
            }
            // Sleep on the event queue until the next timer (or an event, or a wake from another thread); the cap is a deadline, not a poll.
            var sleep = wakeAt - now;
            var ms = (int)Math.Clamp(sleep.TotalMilliseconds, 1, LongestSleep.TotalMilliseconds);
            if (!WaitEventTimeout(out var evt, ms))
            {
                continue;
            }
            lock (_gate)
            {
                do
                {
                    Handle(evt);
                }
                while (_running && PollEvent(out evt));
            }
        }
    }

    /// <summary>The end of a snooze is the one change that comes with no event: the feed re-reads the cards then.</summary>
    private void SnoozeEnded()
    {
        var snoozed = _settings.IsSnoozed(_time.GetUtcNow());
        if (_snoozeSeen && !snoozed)
        {
            _feed.Refresh();
        }
        _snoozeSeen = snoozed;
    }

    private void Handle(Event evt)
    {
        var type = (EventType)evt.Type;
        if (evt.Type == _wakeEvent)
        {
            Volatile.Write(ref _wakePending, 0);
            return;
        }
        switch (type)
        {
            case EventType.Quit:
            case EventType.WindowCloseRequested:
                Leave();
                break;
            case EventType.MouseWheel:
                _desk.Wheel(evt.Wheel.Direction == MouseWheelDirection.Flipped ? -evt.Wheel.Y : evt.Wheel.Y, _pointerX, _pointerY);
                break;
            case EventType.MouseMotion:
                _pointerX = evt.Motion.X * _density;
                _pointerY = evt.Motion.Y * _density;
                _desk.PointerMoved(evt.Motion.X * _density, evt.Motion.Y * _density);
                ShowCursor(_desk.Cursor);
                break;
            case EventType.MouseButtonDown:
                _desk.ButtonDown(evt.Button.Button, evt.Button.X * _density, evt.Button.Y * _density);
                break;
            case EventType.MouseButtonUp:
                _desk.ButtonUp(evt.Button.Button, evt.Button.X * _density, evt.Button.Y * _density);
                ShowCursor(_desk.Cursor);
                break;
            case EventType.WindowMouseLeave:
                _desk.PointerLeft();
                ShowCursor(_desk.Cursor);
                break;
            case EventType.WindowFocusLost:
                _desk.FocusLost();
                break;
            case EventType.TextInput:
                _desk.TextTyped(System.Runtime.InteropServices.Marshal.PtrToStringUTF8(evt.Text.Text) ?? string.Empty);
                break;
            case EventType.TextEditing:
                // SdlVulkan has SDL leave the composition to the window (SDL_IME_IMPLEMENTED_UI): it shows nowhere unless the card draws it.
                _desk.TextComposed(System.Runtime.InteropServices.Marshal.PtrToStringUTF8(evt.Edit.Text) ?? string.Empty, evt.Edit.Start);
                break;
            case EventType.KeyDown:
                switch (evt.Key.Key)
                {
                    case Keycode.Escape:
                        _desk.Escape();
                        break;
                    case Keycode.Backspace:
                        _desk.BackspacePressed();
                        break;
                    case Keycode.Return or Keycode.KpEnter:
                        _desk.EnterPressed();
                        break;
                }
                break;
            case EventType.SystemThemeChanged:
                // Only a wake: AppShell's watcher feeds its snapshot, and the frame re-reads it (see DesktopChanged).
                Interlocked.Exchange(ref _desktopChanged, 1);
                break;
            case EventType.WindowDisplayChanged or EventType.DisplayAdded or EventType.DisplayRemoved:
                // The room the fit uses is the cat's display, which changed: fitted again before the window is placed for its size.
                RefitText();
                Place();
                break;
        }
    }

    private void DrawFrame() => _open?.Stage.DrawFrame();

    /// <inheritdoc />
    void IBuddySurface.SetPosition(int x, int y) => _open?.Window.SetPosition(x, y);

    /// <inheritdoc />
    bool IBuddySurface.SetShape(RgbaImage mask)
    {
        var set = _open?.Window.SetShape(mask) ?? false;
        if (!set)
        {
            _log("pilot-buddy: the window's shape was not set; clicks will not pass through");
        }
        return set;
    }

    /// <inheritdoc />
    void IBuddySurface.SetClickThrough(bool through)
    {
        _clickThrough = through;
        if (_open is { } open)
        {
            WindowsShell.SetClickThrough(open.Window.GetNativeWindowHandle(), through);
        }
    }

    /// <summary>Shows the window and keeps it on top (the host's own step, not one of the stage's turns).</summary>
    private void ShowWindow()
    {
        if (_open is { } open)
        {
            open.Window.Show();
            open.Window.SetAlwaysOnTop(true);
        }
    }

    /// <inheritdoc />
    BuddyWindowMetrics IBuddySurface.Resize(float designWidth, float designHeight)
    {
        if (_open is not { } open)
        {
            return new BuddyWindowMetrics(_pixelWidth, _pixelHeight, _unitWidth, _unitHeight, _scale);
        }
        // As the window was first sized: the design is drawn at the display's scale, the window asked for that many pixels and the scale is what it got.
        var wanted = Math.Max(open.Window.DisplayScale, 1f);
        open.Window.SetSizeInPixels((int)MathF.Ceiling(designWidth * wanted), (int)MathF.Ceiling(designHeight * wanted));
        open.Window.GetSizeInPixels(out var pixelWidth, out var pixelHeight);
        GetWindowSize(open.Window.Handle, out var unitWidth, out var unitHeight);
        // The swapchain (or the layered window's own image) follows the window's pixels; the atlas stays warm.
        open.Renderer.Resize((uint)pixelWidth, (uint)pixelHeight);
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        _unitWidth = unitWidth;
        _unitHeight = unitHeight;
        _density = unitWidth > 0 ? (float)pixelWidth / unitWidth : 1f;
        _scale = pixelWidth / designWidth;
        return new BuddyWindowMetrics(_pixelWidth, _pixelHeight, _unitWidth, _unitHeight, _scale);
    }

    /// <summary>
    /// Fits Windows' text size again for the cat's display and, when the scale drawn changes, resizes the window for it (the stage presents the empty frame, resizes,
    /// places, and the next frame is drawn at the new scale). One log line per applied change. Called on the loop's thread under the gate; reads only memory and SDL's displays.
    /// </summary>
    private void RefitText()
    {
        if (_open is not { } open || _follow is not { } follow)
        {
            return;
        }
        if (follow.Refit((float)DesktopTextScale.Factor, BuddyPlacement.Chosen(Displays(), _settings.Monitor), _scale / _density) is { } refit)
        {
            _textScale = refit.Fit.Scale;
            open.Stage.Resize(refit.DesignWidth, refit.DesignHeight, refit.Fit.Scale);
            _log(refit.Line());
        }
    }

    /// <inheritdoc />
    bool IBuddySurface.AtlasDirty => _open?.Renderer.FontAtlasDirty ?? false;

    /// <inheritdoc />
    void IBuddySurface.Present(BuddyFrame? frame)
    {
        if (_open is not { } open)
        {
            return;
        }
        var renderer = open.Renderer;
        // The frame schedule of SdlVulkan.Renderer 9.2 (SDL244) for a window that drives its own frames: a frame owed to the cat's own motion states
        // the cat's box and repaints it alone (the region is cleared to alpha 0 first, on a premultiplied swapchain or a layered window alike); any
        // other, and the empty frame, is full. Declared for EVERY frame, so every full frame is marked full: the damage is kept per swapchain image.
        if (frame?.Changed is { } changed)
        {
            _schedule.Narrow(changed);
        }
        else
        {
            _schedule.Full();
        }
        SdlVulkan.Renderer.FrameSchedule.Declare(renderer, _schedule.BeginFrame(null, null, false));
        if (renderer.BeginFrame(new RGBAColor32(0, 0, 0, 0)))
        {
            if (frame is not null)
            {
                BuddyScene.Draw(renderer, _font, frame.Palette, frame.View, _scale, false, frame.Corner, _desk.CardFactory<VulkanContext>(), frame.CatSize, frame.TextScale);
            }
            renderer.EndFrame();
        }
    }

    private bool _clickThrough;

    // The loop ends. The buddy no longer shows the cards, so the node's toasts come back at once (the node forgets it with the stream too).
    private void Leave()
    {
        _running = false;
        _feed.WindowVisible = false;
    }

    /// <summary>Takes up settings the watcher found on disk: the cat's own save is not one (the watcher is told it, so it stays silent).</summary>
    private void TakeFromDisk()
    {
        if (Interlocked.Exchange(ref _fromDisk, null) is not { } changed)
        {
            return;
        }
        if (!changed.IsOn && _options.Capture is null)
        {
            _log("pilot-buddy: switched off on pilot's Settings page, leaving");
            Leave();
            return;
        }
        var cornerMoved = Moves(changed);
        var monitorMoved = changed.Monitor != _settings.Monitor;
        _settings = changed;
        _model.LongSleep = changed.LongSleep;
        _hotkey.Apply(changed);
        _presence.Update();
        _feed.Refresh();
        if (monitorMoved)
        {
            RefitText();
        }
        if (cornerMoved)
        {
            Place();
        }
    }

    private void Apply(BuddySettings changed)
    {
        var cornerMoved = Moves(changed);
        var monitorMoved = changed.Monitor != _settings.Monitor;
        _settings = changed;
        _model.LongSleep = changed.LongSleep;
        _hotkey.Apply(changed);
        _presence.Update();
        // A file read the watcher handed over before this save is older than it: dropped, so TakeFromDisk never puts it back over the card's choice.
        Interlocked.Exchange(ref _fromDisk, null);
        _watcher?.Remember(changed);
        if (!changed.Save(_settingsPath))
        {
            _log($"pilot-buddy: the settings were not saved to {_settingsPath}");
        }
        _feed.Refresh();
        if (monitorMoved)
        {
            RefitText();
        }
        if (cornerMoved)
        {
            Place();
        }
    }

    /// <summary>Whether <paramref name="changed"/> puts the window somewhere else: another corner or placement, or (in Free) another stored position for this monitor.</summary>
    private bool Moves(BuddySettings changed) =>
        changed.CornerIndex != _settings.CornerIndex || changed.PlacementIndex != _settings.PlacementIndex || (changed.IsFree && changed.SizeIndex != _settings.SizeIndex)
        || (changed.IsFree && changed.Monitor is { } m && changed.FreeAt(m) != _settings.FreeAt(m));

    private List<DisplayArea> Displays()
    {
        var list = new List<DisplayArea>();
        var ids = GetDisplays(out var count);
        for (var i = 0; ids is not null && i < count; i++)
        {
            if (GetDisplayUsableBounds(ids[i], out var bounds))
            {
                list.Add(new DisplayArea(GetDisplayName(ids[i]) ?? $"display {ids[i]}", bounds.X, bounds.Y, bounds.W, bounds.H));
            }
        }
        return list;
    }

    /// <summary>Puts the window in the chosen corner of the chosen monitor (the primary one when none was chosen or it is gone).</summary>
    private void Place() => _open?.Stage.Place();

    // The text input the chat wants (1 on, 0 off) and the one applied; SDL's calls are main-thread only, so the loop applies it (ApplyTextInput).
    private int _textInputWanted, _textInputApplied;

    /// <inheritdoc />
    public void TextInput(bool on)
    {
        Volatile.Write(ref _textInputWanted, on ? 1 : 0);
        Wake();
    }

    // Raise requests made (the hotkey with the chat already open) and served; the loop raises the window once per new request.
    private int _raiseRequested, _raiseServed;

    /// <inheritdoc />
    public void Raise()
    {
        Interlocked.Increment(ref _raiseRequested);
        Wake();
    }

    // On the loop's thread: SDL's text input brought to what the chat wants.
    private void ApplyTextInput()
    {
        var raises = Volatile.Read(ref _raiseRequested);
        var window = _open?.Window;
        if (raises != _raiseServed && window is not null)
        {
            _raiseServed = raises;
            if (Volatile.Read(ref _textInputWanted) == 1 && _textInputApplied == 1)
            {
                RaiseWindow(window.Handle);
                StartTextInput(window.Handle);
            }
        }
        var wanted = Volatile.Read(ref _textInputWanted);
        if (wanted == _textInputApplied || window is null)
        {
            return;
        }
        _textInputApplied = wanted;
        if (wanted == 1)
        {
            // A click on the cat need not have given the always-on-top window the keyboard: it is raised to take it.
            RaiseWindow(window.Handle);
            StartTextInput(window.Handle);
        }
        else
        {
            StopTextInput(window.Handle);
        }
    }

    // Where the platform was last told that text is typed, in window coordinates.
    private (int X, int Y, int W, int H) _typingAt;

    // On the loop's thread, after the turn's frame: an input method opens its candidates under the text as it was drawn.
    private void PlaceCandidates()
    {
        if (_open?.Window is not { } window || _desk.Geometry?.Typing is not { } typing)
        {
            return;
        }
        int Units(float pixels) => (int)MathF.Round(pixels / _density);
        var at = (Units(typing.X), Units(typing.Y), Math.Max(1, Units(typing.W)), Math.Max(1, Units(typing.H)));
        if (at != _typingAt)
        {
            _typingAt = at;
            window.SetTextInputArea(_typingAt.X, _typingAt.Y, _typingAt.W, _typingAt.H, 0);
        }
    }

    /// <inheritdoc />
    public void MoveBy(int dx, int dy)
    {
        if (_open is not { } open)
        {
            return;
        }
        open.Window.GetPosition(out var x, out var y);
        open.Window.SetPosition(x + (int)MathF.Round(dx / _density), y + (int)MathF.Round(dy / _density));
    }

    /// <inheritdoc />
    public void Dropped()
    {
        if (_open is not { } open)
        {
            return;
        }
        open.Window.GetPosition(out var x, out var y);
        if (BuddyPlacement.Drop(_settings, Displays(), x, y, _unitWidth, _unitHeight, CatBox(), open.Stage.SceneCorner) is { } dropped)
        {
            // Corner: the chosen corner of the monitor it was dropped on is where it returns. Free: where it was dropped, clamped onto the work area, is remembered for that monitor.
            Apply(dropped.Settings);
            Place();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        DesktopSettings.Changed -= _onDesktopChanged;
        _desktopWatcher.Dispose();
        _watcher?.Dispose();
        _hotkey.Release();
        _session.Dispose();
        _deskPresence.Dispose();
        _hub.Dispose();
        _open?.Dispose();
        _app?.Dispose();
    }
}
