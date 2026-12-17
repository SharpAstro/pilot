using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

// The Flights page's Canvas view as a map: FlightMap places continents, routes and arcs in design units. The layout engine
// holds the click targets (planes, airports, gates, destinations, continent labels), each at its map point; one Fill leaf under
// them paints land, routes, arcs and the words by hand, scaled as the leaf's rect says, so all of it scrolls together.
internal sealed partial class FlightsView<TSurface>
{
    private const float LabelSize = 9f;
    // One line of a stop's label band: the second starts where the first ends.
    private const float StopLine = FlightMap.LabelLineTwo - FlightMap.LabelBandTop;
    private const int LabelChars = 10;

    /// <summary>How much the map says at a zoom: the flight codes and states only; names cut to the slot; whole names and steps.</summary>
    internal enum MapDetail { Codes, Cut, Whole }

    /// <summary>Below this scale only codes and states are drawn; from <see cref="WholeScale"/> up, names are whole.</summary>
    internal const float CodesBelowScale = 0.75f;
    internal const float WholeScale = 1.5f;
    private const float MinLabelSize = 6f;
    // The average advance of a glyph as a fraction of its size, and how much of the slot a word may take.
    private const float GlyphAdvance = 0.56f;
    private const float SlotUse = 0.94f;

    internal static MapDetail DetailOf(float scale) => scale < CodesBelowScale ? MapDetail.Codes : scale < WholeScale ? MapDetail.Cut : MapDetail.Whole;

    // A stop's word at a detail level: cut to ten characters, or whole, shrunk to fit the slot down to MinLabelSize and only then cut.
    // The character budget comes from the slot's width against a glyph's: both scale alike, so it holds at every zoom.
    private static (string Text, float Size) StopWord(string text, MapDetail detail)
    {
        if (detail != MapDetail.Whole)
        {
            return (Fit(text, LabelChars), LabelSize);
        }
        var size = MathF.Min(LabelSize, FlightMap.Slot * SlotUse / (MathF.Max(1, text.Length) * GlyphAdvance));
        if (size >= MinLabelSize)
        {
            return (text, size);
        }
        return (Fit(text, (int)(FlightMap.Slot * SlotUse / (MinLabelSize * GlyphAdvance))), MinLabelSize);
    }

    // The window's width in design units as of the last frame (the cards' width on the grid).
    private float _viewWidth;

    // Whether the last tree drew the map: the Canvas view.
    private bool _mapFits;

    // Whether the last render arranged the layer menu, so the pointer is held against where it is.
    private bool _layersOnShow;

    /// <summary>The clock whose timer wakes the page when the layer menu's idle delay ends: the system's, a fake in a test.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    // The one wake armed for the end of the layer menu's idle delay. Armed and read on the draw; the timer fires off it, so
    // the fired flag is volatile, and a fired timer counts as gone, so a wake that came a little early is armed again.
    private ITimer? _layersWake;
    private volatile bool _layersWakeFired;

    /// <summary>The map body's rect as the last frame drew it, surface units; for tests to aim a pointer.</summary>
    internal RectF32? MapBody => _mapBody;

    // The map's pan and zoom, and the clip that holds the map to its body (a scroll that never scrolls: only its viewport is used).
    private readonly MapViewport _vp = new();
    private readonly ListScrollController _mapClip = new() { Mode = ScrollBarMode.None };

    // The map body's rect as the last arrangement drew it, in surface units, and its size in design units; null until it draws.
    private RectF32? _mapBody;
    private (float Width, float Height)? _mapBodySeen;

    /// <summary>The map's viewport, for tests to read where it sits and to move it as a person does.</summary>
    internal MapViewport Viewport => _vp;

    /// <summary>Whether the page shows the map now: the Canvas view. A map wider than the page is panned, never swapped for the grid.</summary>
    public bool MapShown => CanvasShown && _mapFits;

    // Builds the map for the page and fits the view to it where what is shown has changed.
    private bool MapFits(FlightsScreen screen)
    {
        MapLayers.Nodes = [.. screen.Lines.GroupBy(l => l.Node?.Key ?? "").OrderByDescending(g => g.First().Node?.Here ?? true).ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => (g.Key, g.First().Node?.Name ?? "this node"))];
        // A node picked and not on the page (its feed has not arrived yet, or its flights landed) keeps the choice: the map shows
        // nothing for it until it appears, and only an explicit pick changes it.
        _map = FlightMap.Build(screen.Lines, MapLayers);
        // What is shown: not the snapshot, so a new leg or a changed state keeps the view the person set.
        var shown = (Mode, Play?.Choice, MapLayers.ShowLanded, MapLayers.ShowHeld, MapLayers.ArcsOnly, MapLayers.OnlyNode, MapLayers.ShowPrStates);
        _vp.Update(_map.Width, _map.Height, shown);
        return _mapFits = true;
    }

    // Called after a frame's layout: the body's size the map was drawn in. When it is not the one the tree was built for, the view
    // is told and the page is drawn again, so the targets and the painting both sit by the right fit.
    private bool NoteMapBody()
    {
        if (_mapBodySeen is not { } seen || (MathF.Abs(seen.Width - _vp.ViewWidth) < 0.5f && MathF.Abs(seen.Height - _vp.ViewHeight) < 0.5f))
        {
            return false;
        }
        _vp.SetView(seen.Width, seen.Height);
        return true;
    }

    // The map takes the pointer and the keys only while it is what the page shows, with no menu, wizard or flight page over it.
    private bool MapLive => MapShown && _mapBodySeen is not null && !IsDetailOpen && !Wizard.IsOpen && !_menu.IsOpen;

    // An overlay over the canvas (the About card) takes a plain left press itself, so it never starts a pan.
    // The chrome adds the rail's More menu, which the view does not know.
    private bool OverlayOpen => About is { IsOpen: true };

    // Whether Space is held (a left drag then moves the map); cleared by its release, or when the map goes away.
    private bool _space;

    /// <summary>Whether Space is held, so a left press pans instead of picking.</summary>
    internal bool SpaceHeld => _space;

    // The button that began the drag in flight, so only its release ends it.
    private MouseButton _panButton;

    // A view unit is a design unit of the map's body; the surface's coordinates are scaled and offset by the body's rect.
    private (float X, float Y) ToView(RectF32 body, float x, float y) => ((x - body.X) / Scale.X, (y - body.Y) / Scale.Y);

    // One zoom step of the keys and the wheel: the factor PanZoomController steps by.
    private const float ZoomStepFactor = 1.15f;
    private const float ArrowStep = 40f;
    private const float ArrowStepBig = 160f;

    /// <summary>Whether a point is covered by something painted after this page (the chrome's rule): the map takes no wheel turn or pinch there.</summary>
    internal Func<float, float, bool>? CoveredAt { get; set; }

    private bool HandleMapScroll(InputEvent.Scroll scroll)
    {
        if (!MapShown || _mapBodySeen is null || _mapBody is not { } body || !body.Contains(scroll.X, scroll.Y) || CoveredAt?.Invoke(scroll.X, scroll.Y) == true)
        {
            return false;
        }
        if ((scroll.Modifiers & InputModifier.Ctrl) != 0)
        {
            // Ctrl+wheel zooms about the pointer, as Figma does; the pointer's map point stays under it.
            var (vx, vy) = ToView(body, scroll.X, scroll.Y);
            if (_vp.ZoomAt(scroll.Delta > 0f ? ZoomStepFactor : 1f / ZoomStepFactor, vx, vy))
            {
                Changed?.Invoke();
            }
            return true;
        }
        _vp.Wheel(scroll.Delta, (scroll.Modifiers & InputModifier.Shift) != 0);
        Changed?.Invoke();
        return true;
    }

    /// <summary>
    /// The map's pointer input, which the window gives the page ahead of the router (a middle press over a target would be its
    /// click's otherwise): a pinch zooms about its point, a middle-button drag, a left drag with Space held, or a left drag that starts on empty canvas
    /// moves the map, and Space's release is noted. A left press on a row (or the pill, the layers menu or a continent's name) is left alone,
    /// so a click picks what is under it and a drag from a row never pans. True for what it took.
    /// </summary>
    internal bool HandleMapPointer(InputEvent evt)
    {
        switch (evt)
        {
            case InputEvent.KeyUp { Key: InputKey.Space }:
                _space = false;
                Changed?.Invoke();
                return false;
            // A pinch over a toast, the edge strip or the open bar is theirs, as the wheel is: the same CoveredAt rule as HandleMapScroll.
            case InputEvent.Pinch pinch when MapLive && _mapBody is { } pinchBody && pinchBody.Contains(pinch.X, pinch.Y) && CoveredAt?.Invoke(pinch.X, pinch.Y) != true:
                var (px, py) = ToView(pinchBody, pinch.X, pinch.Y);
                if (_vp.ZoomAt(pinch.Scale, px, py))
                {
                    Changed?.Invoke();
                }
                return true;
            case InputEvent.MouseDown down when MapLive && _mapBody is { } body && body.Contains(down.X, down.Y)
                && (down.Button == MouseButton.Middle || (down.Button == MouseButton.Left && (_space || (!OverlayOpen && IsEmptyCanvas(body, down.X, down.Y))))):
                _panButton = down.Button;
                var (vx, vy) = ToView(body, down.X, down.Y);
                _vp.BeginPan(vx, vy);
                Changed?.Invoke();
                return true;
            case InputEvent.MouseMove move when _vp.IsPanning && _mapBody is { } moving:
                var (mx, my) = ToView(moving, move.X, move.Y);
                if (_vp.UpdatePan(mx, my))
                {
                    Changed?.Invoke();
                }
                return true;
            case InputEvent.MouseUp up when _vp.IsPanning && up.Button == _panButton:
                _vp.EndPan();
                Changed?.Invoke();
                return true;
            default:
                return false;
        }
    }


    // The keys the map takes while it is shown. Ctrl+0 and Ctrl+1 are also the Ideas and Home pages' chords: the chrome offers them
    // here first (see PilotChrome.HandleInput), and they are the map's only while it is shown. Ctrl+= arrives as Plus (the
    // layout's Equals key).
    internal bool HandleMapKey(InputEvent.KeyDown key)
    {
        if (!MapLive)
        {
            return false;
        }
        var ctrl = (key.Modifiers & InputModifier.Ctrl) != 0;
        if (ctrl && (key.Modifiers & InputModifier.Alt) == 0)
        {
            switch (key.Key)
            {
                case InputKey.Plus:
                    _vp.ZoomCentre(ZoomStepFactor);
                    break;
                case InputKey.Minus:
                    _vp.ZoomCentre(1f / ZoomStepFactor);
                    break;
                case InputKey.D0:
                    _vp.Fit();
                    break;
                case InputKey.D1:
                    _vp.SetScale(1f);
                    break;
                default:
                    return false;
            }
            Changed?.Invoke();
            return true;
        }
        if (ctrl || (key.Modifiers & InputModifier.Alt) != 0)
        {
            return false;
        }
        var step = (key.Modifiers & InputModifier.Shift) != 0 ? ArrowStepBig : ArrowStep;
        switch (key.Key)
        {
            // Up, Down, Home and End move the selection through the rows as drawn; the view follows it.
            case InputKey.Up:
            case InputKey.Down:
            case InputKey.Home:
            case InputKey.End:
                MoveSelection(key.Key);
                break;
            case InputKey.Left:
                _vp.PanBy(step, 0f);
                break;
            case InputKey.Right:
                _vp.PanBy(-step, 0f);
                break;
            case InputKey.Space:
                _space = true;
                break;
            default:
                return false;
        }
        Changed?.Invoke();
        return true;
    }


    private const float PillWidth = 56f;
    private const float PillHeight = 26f;
    private const float PillGap = 12f;

    /// <summary>The zoom as the pill shows it: a whole percentage.</summary>
    internal string ZoomText => $"{(int)MathF.Round(_vp.Scale * 100f)}%";

    // The zoom pill, at the map's bottom-right and over the map: outside its transform, so it neither pans nor scales. A click opens
    // a small menu (Fit, 50%, 100%, 200%) under it.
    private Layout.Node ZoomPill()
    {
        // The layer menu is docked to the right edge and may run to the foot, so the pill sits beside it, never under it.
        var x = _vp.ViewWidth - PillWidth - PillGap - (MapLayers.Palette.Side == Layout.DockSide.Right ? FlightMapLayerPalette.PanelWidth + PillGap : 0f);
        var y = _vp.ViewHeight - PillHeight - PillGap;
        var pill = Layout.Builder.Text(ZoomText, 12f, Bright, TextAlign.Center)
            .Pad(0f, 5f)
            .WFixed(PillWidth)
            .Bg(UiThemes.NeutralNow.Bg)
            .BgHover(UiThemes.NeutralNow.Hover)
            .WithTooltip("Zoom: click to fit or set it. Ctrl+wheel zooms, Ctrl+0 fits, Ctrl+1 is 100%")
            .Follows(new HitResult.ButtonHit("map:zoom"), _ => OpenZoomMenu(x, y));
        return Layout.Builder.Anchored(pill, null, x, y, 0f, true);
    }

    private void OpenZoomMenu(float x, float y)
    {
        _menu.Items =
        [
            new DropdownItem<string>("Fit", "zoom-fit") { OnChoose = () => SetZoom(null) },
            new DropdownItem<string>("50%", "zoom-50") { OnChoose = () => SetZoom(0.5f) },
            new DropdownItem<string>("100%", "zoom-100") { OnChoose = () => SetZoom(1f) },
            new DropdownItem<string>("200%", "zoom-200") { OnChoose = () => SetZoom(2f) },
        ];
        var body = _mapBody ?? default;
        _menuAt = new RectF32(body.X + x * Scale.X, body.Y + y * Scale.Y, PillWidth * Scale.X, PillHeight * Scale.Y);
        _menu.IsOpen = true;
        Changed?.Invoke();
    }

    // A zoom the menu chose: a scale about the view's centre, or null to fit again.
    private void SetZoom(float? scale)
    {
        if (scale is { } s)
        {
            _vp.SetScale(s);
        }
        else
        {
            _vp.Fit();
        }
        Changed?.Invoke();
    }

    /// <summary>The zoom menu's entries, for tests to choose from: the same menu as a row's, opened by the pill.</summary>
    internal void ChooseZoom(string label) => _menu.Items.First(i => i.Label == label).OnChoose?.Invoke();

    private Layout.Node CanvasBody(FlightsScreen screen)
    {
        _chain = Selected >= 0 && Selected < screen.Lines.Count ? _map.Chain(screen.Lines[Selected].Node?.Key ?? "", screen.Lines[Selected].Code) : new HashSet<(string Node, string Code)>();
        var layers = FlightMapLayerPalette.Build(MapLayers, P, 11f, Scale, MapLayers.NoteChanged);
        // The page has flights and the layers left none: one line says which layer hides them, beside the menu that turns it back.
        // It wraps between two spaces of the menu's width, one each side where the menu may be docked, so no word runs under it.
        if (FlightMapLayers.Hiding(screen.Lines, MapLayers, _map) is { } hidden)
        {
            var clear = Layout.Builder.Spacer().WFixed(FlightMapLayerPalette.PanelWidth);
            var line = Layout.Builder.HStack(clear, Prose(hidden, 14f, Dim).WStar().HAuto(), clear).WithGap(Gutter).WStar().HAuto();
            var note = Layout.Builder.VStack(line).Pad(Gutter, 8f).Stretch();
            return Layout.Builder.Overlay(note, layers).Stretch();
        }
        // The grab hand under the pointer while Space is held or a drag moves the map (the move cursor: DIR.Lib has no grab one).
        var canvas = Layout.Builder.Fill(key: CanvasKey).Stretch();
        List<Layout.Node> stack = [_space || _vp.IsPanning ? canvas.WithCursor(CursorKind.Move) : canvas, .. MapTargets(screen)];
        // Clipped to the body, the map slides under it by the viewport's one transform, for the painting and the targets alike.
        var map = Stacked(stack, 0, stack.Count).WithScroll(_mapClip).Stretch();
        // The layer menu and the zoom pill float over the map, outside its pan, as the sky map's do over the sky.
        return Layout.Builder.Overlay(Layout.Builder.Overlay(map, layers), ZoomPill()).Stretch();
    }

    // The map's leaf and its targets, overlaid in list order, as a tree as deep as the log of their number. An Overlay holds two
    // nodes, and one per target nested in the last made the tree as deep as the targets were many: the layout engine measures
    // it by recursion, and a page of about 400 flights overflowed its stack and killed the window. Halves keep the order, so a
    // later target still paints over and is hit before an earlier one, and the planes, last, stay on top.
    private static Layout.Node Stacked(List<Layout.Node> nodes, int from, int count) => count == 1
        ? nodes[from]
        : Layout.Builder.Overlay(Stacked(nodes, from, count / 2), Stacked(nodes, from + count / 2, count - count / 2));

    // The panel is the node carrying the palette's own hit, which FloatingPalette puts on it; its parent, the Anchored, was given
    // the rect the palette floats in (the map's body, under the page's header), and its offset is measured from that rect's top.
    // Measured from the window's top instead, each frame moved it a header's height further down.
    private static readonly HitResult LayersPanelHit = new HitResult.ButtonHit(FlightMapLayerPalette.GripAction + ":Panel");

    // Where the palette landed, handed back so its stored offset follows the engine's clamp; and a frame asked for when the
    // palette needs one, or the fade stops wherever the last event left it (nothing else redraws while the pointer is still).
    private void NoteLayersArranged(IReadOnlyList<Layout.ArrangedNode<float>> arranged)
    {
        _layersOnShow = false;
        if (!MapShown)
        {
            return;
        }
        for (var i = 0; i < arranged.Count; i++)
        {
            if (!Equals(arranged[i].Node.Hit, LayersPanelHit))
            {
                continue;
            }
            var parent = i - 1;
            while (parent >= 0 && arranged[parent].Depth >= arranged[i].Depth)
            {
                parent--;
            }
            if (parent < 0)
            {
                return;
            }
            var (panel, inside) = (arranged[i].Bounds, arranged[parent].Bounds);
            MapLayers.Palette.NoteArranged(new RectF32(panel.X, panel.Y, panel.Width, panel.Height), new RectF32(inside.X, inside.Y, inside.Width, inside.Height), Scale);
            _layersOnShow = true;
            AskForLayersFrame(MapLayers.NoteMenuFit() ? TimeSpan.Zero : MapLayers.Palette.NextFrameIn);
            return;
        }
    }

    /// <summary>
    /// Asks for the layer menu's next frame as its <see cref="FloatingPaletteState.NextFrameIn"/> says (DIR.Lib 11.59): zero while the
    /// alpha moves, a frame per refresh; the time left of the idle delay while it waits, one wake when that ends and not a frame per
    /// refresh; null when nothing changes by itself (hovered, dragged or at rest). Internal for tests, which cannot age the palette.
    /// </summary>
    internal void AskForLayersFrame(TimeSpan? next)
    {
        if (next is not { } wait)
        {
            return;
        }
        if (wait <= TimeSpan.Zero)
        {
            Changed?.Invoke();
            return;
        }
        if (_layersWake is not null && !_layersWakeFired)
        {
            return;
        }
        _layersWake?.Dispose();
        _layersWakeFired = false;
        _layersWake = Time.CreateTimer(_ => { _layersWakeFired = true; Changed?.Invoke(); }, null, wait, Timeout.InfiniteTimeSpan);
    }

    /// <summary>
    /// Where the pointer is, for the map's layer menu: over it, the menu holds itself opaque, and off it, it fades again. A frame is
    /// asked for when that changes, so the fade starts without waiting for another event.
    /// </summary>
    public void NotePointer(float x, float y)
    {
        if (!_layersOnShow)
        {
            return;
        }
        var was = MapLayers.Palette.IsEngaged;
        MapLayers.Palette.NotePointer(x, y);
        if (MapLayers.Palette.IsEngaged != was)
        {
            Changed?.Invoke();
        }
    }

    // A click target at a map point: a spacer at its own size, floated at its place in the map (scaled by k).
    private Layout.Node Target(float cx, float cy, float r, Func<Layout.Node, Layout.Node> make)
    {
        var side = _vp.ViewLength(2f * r);
        var box = make(Layout.Builder.Spacer().WFixed(side).HFixed(side));
        return Layout.Builder.Anchored(box, null, _vp.ViewX(cx - r), _vp.ViewY(cy - r), 0f, false);
    }

    // A click target over a map box (x, y its top left), floated at its place in the map.
    private Layout.Node TargetBox(float x, float y, float w, float h, Func<Layout.Node, Layout.Node> make)
    {
        var box = make(Layout.Builder.Spacer().WFixed(_vp.ViewLength(w)).HFixed(_vp.ViewLength(h)));
        return Layout.Builder.Anchored(box, null, _vp.ViewX(x), _vp.ViewY(y), 0f, false);
    }

    // Where a row's note sits in map units: on the code line, from NoteLeft past the row's first slot edge to the continent's inner edge.
    private (float X, float Y, float Width, float Height) NoteBox(MapRoute route)
    {
        var c = _map.Continents.First(c => c.Key == route.Node);
        var x = (route.Gate?.X ?? route.Airports.FirstOrDefault()?.X ?? route.Destination.X) - FlightMap.Slot / 2f + FlightMap.NoteLeft;
        var w = Math.Max(0f, c.X + c.Width - FlightMap.Pad / 2f - x);
        return (x, route.Destination.Y + FlightMap.CodeTop, w, FlightMap.CodeBottom - FlightMap.CodeTop);
    }

    private int IndexOf(FlightsScreen screen, MapRoute route)
    {
        for (var i = 0; i < screen.Lines.Count; i++)
        {
            if (screen.Lines[i].Code == route.Flight && (screen.Lines[i].Node?.Key ?? "") == route.Node)
            {
                return i;
            }
        }
        return -1;
    }

    // Planes last, so they are over their airport as they are drawn.
    private IEnumerable<Layout.Node> MapTargets(FlightsScreen screen)
    {
        foreach (var c in _map.Continents)
        {
            // The continent's name: its node's flights, picked by a click on the first.
            var first = _map.Routes.FirstOrDefault(r => r.Node == c.Key);
            if (first is not null && IndexOf(screen, first) is >= 0 and var at)
            {
                var landWidth = c.Width * _vp.Scale;
                var landHeader = FlightMap.Header * _vp.Scale;
                yield return Layout.Builder.Anchored(
                    Layout.Builder.Spacer().WFixed(landWidth).HFixed(landHeader)
                        .WithTooltip(c.Unreachable ? $"{c.Name} is unreachable" : c.Here ? $"{c.Name}, this node" : c.Name)
                        .Clickable(new HitResult.ButtonHit($"map:{c.Key}"), _ => ListCursor.MoveTo(at)),
                    null, _vp.ViewX(c.X), _vp.ViewY(c.Y), 0f, false);
            }
        }
        // One band per row, under every other target of the row (and of the rows' own gates, airports, signs and planes), so a click
        // anywhere in the row's band picks the flight and the circles, the sign and the plane keep their own double-click and tip.
        foreach (var route in _map.Routes)
        {
            if (IndexOf(screen, route) is not (>= 0 and var at))
            {
                continue;
            }
            var line = screen.Lines[at];
            var (bx, by, bw, bh) = _map.RowBand(route);
            var bandWidth = bw * _vp.Scale;
            var bandHeight = bh * _vp.Scale;
            yield return Layout.Builder.Anchored(
                Layout.Builder.Spacer().WFixed(bandWidth).HFixed(bandHeight)
                    .Clickable(new HitResult.ButtonHit($"map:{line.Code}:row"), _ => ListCursor.MoveTo(at))
                    .WithContextMenu(pt => OpenMenu(line, at, pt)),
                null, _vp.ViewX(bx), _vp.ViewY(by), 0f, false);
        }
        foreach (var route in _map.Routes)
        {
            if (IndexOf(screen, route) is not (>= 0 and var index))
            {
                continue;
            }
            var line = screen.Lines[index];
            var brief = ChipBrief.Text(ChipBrief.Flight(line));
            Layout.Node Common(Layout.Node n, string id, Action? open = null) => n
                .Clickable(new HitResult.ButtonHit($"map:{line.Code}:{id}"), _ => ListCursor.MoveTo(index))
                .WithContextMenu(at => OpenMenu(line, index, at))
                .DoubleClickable(_ =>
                {
                    ListCursor.MoveTo(index);
                    (open ?? (() => OpenDetail(line.Code)))();
                })
                .WithCursor(CursorKind.Pointer);
            if (route.Gate is { } gate)
            {
                yield return Target(gate.X, gate.Y, FlightMap.AirportRadius, n => Common(n.WithTooltip($"{line.Code} is held at its gate: {gate.WaitsFor}"), "gate"));
            }
            if (route.Note is { } note)
            {
                // The note's own hover: its whole words, whatever the zoom or MaxNoteChars cut from it.
                var (nx, ny, nw, nh) = NoteBox(route);
                yield return TargetBox(nx, ny, nw, nh, n => Common(n.WithTooltip($"{line.Code}: {note.Whole}{(note.Leg is { } failed && line.TipOf(failed) is { } failedTip ? $"\n\n{failedTip.Text}" : "")}\n{brief}"), "note"));
            }
            foreach (var a in route.Airports)
            {
                var leg = a.Leg;
                var said = line.TipOf(leg) is { } legTip ? $"{legTip.Text}\n{brief}" : $"{line.Code}/{leg}: {StateWord(a.State)}{(a.StepsTotal > 0 ? $", {a.StepsDone}/{a.StepsTotal} steps" : "")}\n{brief}";
                yield return Target(a.X, a.Y, FlightMap.AirportRadius, n => Common(n.WithTooltip(said), "leg:" + leg, () => OpenDetail(line.Code, leg)));
                // The name and the state painted under the stop lie outside its square: the words are the leg's target too.
                yield return TargetBox(a.X - FlightMap.Slot / 2f, a.Y + FlightMap.LabelBandTop, FlightMap.Slot, FlightMap.LabelBandBottom - FlightMap.LabelBandTop,
                    n => Common(n.WithTooltip(said), "leg-name:" + leg, () => OpenDetail(line.Code, leg)));
            }
            var d = route.Destination;
            var url = line.Row.PullRequestUrl;
            yield return Target(d.X, d.Y, FlightMap.AirportRadius, n =>
            {
                var tip = DestinationTip(line, d);
                var node = n.WithTooltip(tip)
                    .WithContextMenu(at => OpenMenu(line, index, at))
                    .DoubleClickable(_ =>
                    {
                        ListCursor.MoveTo(index);
                        OpenDetail(line.Code);
                    })
                    .WithCursor(CursorKind.Pointer);
                // A click shows its PR on the Pull requests page where the node lists it, as the card's chip does; else opens its PR, else picks the flight.
                if (OnPullRequest is { } show && PullRequestLinks.RowOf(PullRequests, line.Row) is { } listed)
                {
                    return node.Clickable(new HitResult.ButtonHit($"flight:{line.Code}:pr-chip"), _ =>
                    {
                        ListCursor.MoveTo(index);
                        show(listed.Repo, listed.Number);
                    });
                }
                return url is not null && OnOpen is not null
                    ? node.Clickable(new HitResult.ButtonHit($"flight:{line.Code}:pr"), _ =>
                    {
                        ListCursor.MoveTo(index);
                        OnOpen?.Invoke(url);
                    })
                    : node.Clickable(new HitResult.ButtonHit($"map:{line.Code}:destination"), _ => ListCursor.MoveTo(index));
            });
        }
        foreach (var route in _map.Routes)
        {
            if (route.Plane is { } p && IndexOf(screen, route) is >= 0 and var index)
            {
                var line = screen.Lines[index];
                var leg = p.Leg;
                // The plane covers its stop and wins the hover, so over a leg it says the leg's tip as the stop does, then the flight's brief.
                var said = string.Join('\n', new[] { line.StaleMark, leg is null ? null : line.TipOf(leg)?.Text, ChipBrief.Text(ChipBrief.Flight(line)) }.OfType<string>());
                yield return Target(p.X, p.Y, FlightMap.PlaneRadius, n => n
                    .WithTooltip(said)
                    .Clickable(new HitResult.ButtonHit($"map:{line.Code}:plane"), _ => ListCursor.MoveTo(index))
                    .WithContextMenu(at => OpenMenu(line, index, at))
                    .DoubleClickable(_ =>
                    {
                        ListCursor.MoveTo(index);
                        if (leg is null)
                        {
                            OpenDetail(line.Code);
                        }
                        else
                        {
                            OpenDetail(line.Code, leg);
                        }
                    })
                    .WithCursor(CursorKind.Pointer));
            }
        }
    }

    private bool InChain(MapConnection c) => _chain.Contains((c.FromNode, c.From)) && _chain.Contains((c.ToNode, c.To));

    // The words the map painted last, each in the box it was drawn in: one Fill leaf paints them all, so the page's text check
    // (TextOverlap, which reads the arranged text leaves) never sees them, and a test holds them apart from these.
    private readonly List<(string Text, RectF32 Box)> _words = [];

    /// <summary>The words the last frame painted on the map and their boxes, surface units.</summary>
    internal IReadOnlyList<(string Text, RectF32 Box)> MapWords => _words;

    // A word in a box of its line's height: by default its size and the room around it; a line under a stop is given StopLine, so the
    // band's two lines meet and never share a pixel.
    private void Label(string text, float x, float y, float w, float s, float size, RGBAColor32 color, TextAlign align = TextAlign.Center, float line = 0f)
    {
        var h = (line > 0f ? line : size * 1.4f) * s;
        _words.Add((text, new RectF32(x, y, w, h)));
        DrawText(text, FontPath, x, y, w, h, size * s, color, align, TextAlign.Center);
    }

    // The map, in the leaf's rect (the body): placed by the viewport.
    private void DrawCanvas(Layout.Content.Fill fill, RectF32 rect)
    {
        if (fill.Key != CanvasKey || _map.Height <= 0f || _map.Width <= 0f)
        {
            return;
        }
        _words.Clear();
        _mapBody = rect;
        _mapBodySeen = (Scale.ToDesignX(rect.Width), Scale.ToDesignY(rect.Height));
        // One scale and one offset, the targets' own: a target stays over what is painted under it.
        var s = _vp.Scale * Scale.X;
        float X(float v) => rect.X + _vp.ViewX(v) * Scale.X;
        float Y(float v) => rect.Y + _vp.ViewY(v) * Scale.Y;
        var thin = Math.Max(1, (int)MathF.Round(2f * s));

        foreach (var c in _map.Continents)
        {
            FillRect(X(c.X), Y(c.Y), c.Width * s, c.Height * s, c.Here ? P.LandHere : P.Land, 14f * s);
            // The node code alone: a node's key is where it is (an address on the LAN), which labels nothing.
            var name = c.Name + (c.Unreachable ? " (unreachable)" : "");
            Label(Fit(name, (int)(c.Width / 6.5f)), X(c.X + 12f), Y(c.Y + 6f), (c.Width - 24f) * s, s, 13f, c.Unreachable ? Faint : Bright, TextAlign.Near);
        }

        foreach (var route in _map.Routes)
        {
            DrawRoute(route, s, X, Y, thin);
        }

        // The picked flight's chain last, so its connections lie over the rest where they cross.
        var order = Enumerable.Range(0, _map.Connections.Count).OrderBy(i => InChain(_map.Connections[i]));
        foreach (var i in order)
        {
            DrawConnection(_map.Connections[i], i, s, X, Y, thin);
        }

        foreach (var route in _map.Routes)
        {
            if (route.Plane is { } p)
            {
                DrawPlane(route, p, s, X, Y);
            }
        }
    }

    private void DrawRoute(MapRoute route, float s, Func<float, float> X, Func<float, float> Y, int thin)
    {
        var line = _lineOf(route);
        var picked = line is not null && Selected >= 0 && Selected < _screen.Lines.Count && _screen.Lines[Selected].Code == route.Flight && (_screen.Lines[Selected].Node?.Key ?? "") == route.Node;
        var detail = DetailOf(_vp.Scale);
        var d = route.Destination;
        var c = _map.Continents.First(c => c.Key == route.Node);
        var rowTop = d.Y - FlightMap.RowHeight / 2f + 8f;
        var (rowX, rowY, rowW, rowH) = (X(c.X + 6f), Y(rowTop), (c.Width - 12f) * s, (FlightMap.RowHeight - 6f) * s);
        if (picked)
        {
            FillRect(rowX, rowY, rowW, rowH, RowFocusBg, 8f * s);
        }
        else if (_chain.Contains((route.Node, route.Flight)))
        {
            // A chained row is edged and keeps the land under its words (pilot #494): LinkedBg all but vanished on the land, and a fill that
            // shows on it in the red-only night palette hid the row's dim words.
            FillRect(rowX, rowY, rowW, rowH, P.ChainEdge, 8f * s);
            FillRect(rowX + thin, rowY + thin, rowW - 2f * thin, rowH - 2f * thin, c.Here ? P.LandHere : P.Land, 8f * s - thin);
        }
        var landed = line?.Row.State == FlightState.Landed || line?.Stale is not null;
        var startX = route.Gate?.X ?? route.Airports.FirstOrDefault()?.X ?? d.X;
        Label(route.Flight, X(startX - FlightMap.Slot / 2f), Y(d.Y + FlightMap.CodeTop), (route.Note is null ? FlightMap.Slot * 2f : FlightMap.NoteLeft) * s, s, 11f, landed ? Dim : Bright, TextAlign.Near);
        // What the row says when no plane says it (pilot #1298): queued and why, between legs, a failed leg, on hold. On the code line,
        // where the continent is laid wide enough to read it whole; the whole text is on its hover too.
        if (route.Note is { } rowNote)
        {
            var (nx, ny, nw, nh) = NoteBox(route);
            var fits = Math.Max(1, (int)(nw / FlightMap.NoteAdvance));
            Label(Fit(NoteText(rowNote), fits), X(nx), Y(ny), nw * s, s, FlightMap.NoteSize, P.MapNote, TextAlign.Near, line: nh);
        }

        // Segments: a leg reached (done or flying) makes the run into it passed; the rest is ahead, dashed.
        var stops = new List<(float X, float Y, bool Reached)>();
        if (route.Gate is { } gate)
        {
            stops.Add((gate.X, gate.Y, true));
        }
        stops.AddRange(route.Airports.Select(a => (a.X, a.Y, a.State is AirportState.Done or AirportState.Flying)));
        stops.Add((d.X, d.Y, d.Status == DestinationStatus.Merged));
        for (var i = 1; i < stops.Count; i++)
        {
            var (x0, y0, _) = stops[i - 1];
            var (x1, y1, reached) = stops[i];
            if (reached)
            {
                Renderer.DrawLine(X(x0), Y(y0), X(x1), Y(y1), landed ? Faint : P.RoutePassed, thin);
            }
            else
            {
                Renderer.DrawLineDashed(X(x0), Y(y0), X(x1), Y(y1), P.RouteAhead, DashLength * s, GapLength * s, thin);
            }
        }

        var r = FlightMap.AirportRadius * s;
        if (route.Gate is { } g)
        {
            FillRect(X(g.X) - r, Y(g.Y) - r, 2f * r, 2f * r, Held, 3f * s);
            Label("gate", X(g.X - FlightMap.Slot / 2f), Y(g.Y + FlightMap.LabelBandTop), FlightMap.Slot * s, s, LabelSize, Held, line: StopLine);
            if (detail != MapDetail.Codes)
            {
                var (wait, waitSize) = StopWord(g.WaitsFor, detail);
                Label(wait, X(g.X - FlightMap.Slot / 2f), Y(g.Y + FlightMap.LabelLineTwo), FlightMap.Slot * s, s, waitSize, Dim, line: StopLine);
            }
        }
        foreach (var a in route.Airports)
        {
            var (cx, cy) = (X(a.X), Y(a.Y));
            switch (a.State)
            {
                case AirportState.Done:
                    Renderer.FillEllipse(new RectInt(new PointInt((int)(cx + r), (int)(cy + r)), new PointInt((int)(cx - r), (int)(cy - r))), P.RoutePassed);
                    break;
                case AirportState.Flying:
                    Renderer.FillEllipse(new RectInt(new PointInt((int)(cx + r), (int)(cy + r)), new PointInt((int)(cx - r), (int)(cy - r))), Flying);
                    break;
                case AirportState.Failed:
                    Renderer.FillEllipse(new RectInt(new PointInt((int)(cx + r), (int)(cy + r)), new PointInt((int)(cx - r), (int)(cy - r))), Failed);
                    Renderer.DrawLine(cx - r * 0.5f, cy - r * 0.5f, cx + r * 0.5f, cy + r * 0.5f, Ground, thin);
                    Renderer.DrawLine(cx - r * 0.5f, cy + r * 0.5f, cx + r * 0.5f, cy - r * 0.5f, Ground, thin);
                    break;
                default:
                    Renderer.FillEllipse(new RectInt(new PointInt((int)(cx + r), (int)(cy + r)), new PointInt((int)(cx - r), (int)(cy - r))), P.RouteAhead);
                    var inner = r - 2f * s;
                    Renderer.FillEllipse(new RectInt(new PointInt((int)(cx + inner), (int)(cy + inner)), new PointInt((int)(cx - inner), (int)(cy - inner))), Ground);
                    break;
            }
            if (detail != MapDetail.Codes)
            {
                var (leg, legSize) = StopWord(a.Leg, detail);
                Label(leg, X(a.X - FlightMap.Slot / 2f), Y(a.Y + FlightMap.LabelBandTop), FlightMap.Slot * s, s, legSize, Body, line: StopLine);
            }
            var state = detail == MapDetail.Whole && a.StepsTotal > 0 ? $"{StateWord(a.State)} {a.StepsDone}/{a.StepsTotal}" : StateWord(a.State);
            var stateColor = a.State == AirportState.Failed ? Failed : a.State == AirportState.Flying ? Flying : Dim;
            Label(state, X(a.X - FlightMap.Slot / 2f), Y(a.Y + FlightMap.LabelLineTwo), FlightMap.Slot * s, s, LabelSize, stateColor, line: StopLine);
        }

        // The destination is a square sign, its PR and its status in words under it.
        // PR states off: the destination is a plain sign, its PR number kept and no status in colour or words.
        var color = !MapLayers.ShowPrStates ? P.RouteAhead : d.Status switch
        {
            DestinationStatus.Merged => Landed,
            _ => DestinationColour(d.Status) switch
            {
                MapTone.Failed => Failed,
                MapTone.Progress => Flying,
                MapTone.Waiting => Held,
                _ => P.RouteAhead,
            },
        };
        FillRect(X(d.X) - r, Y(d.Y) - r, 2f * r, 2f * r, color, 2f * s);
        if (d.Status == DestinationStatus.NoPr && MapLayers.ShowPrStates)
        {
            FillRect(X(d.X) - r + 2f * s, Y(d.Y) - r + 2f * s, 2f * r - 4f * s, 2f * r - 4f * s, Ground, 1f * s);
        }
        if (detail != MapDetail.Codes)
        {
            Label(SignOf(line?.Row.Repo ?? "", d.PullRequest), X(d.X - FlightMap.Slot / 2f), Y(d.Y + FlightMap.LabelBandTop), FlightMap.Slot * s, s, LabelSize, Body, line: StopLine);
        }
        if (MapLayers.ShowPrStates)
        {
            Label(StatusWord(d.Status), X(d.X - FlightMap.Slot / 2f), Y(d.Y + FlightMap.LabelLineTwo), FlightMap.Slot * s, s, LabelSize, color, line: StopLine);
        }
    }

    private FlightLine? _lineOf(MapRoute route) =>
        _screen.Lines.FirstOrDefault(l => l.Code == route.Flight && (l.Node?.Key ?? "") == route.Node);

    private void DrawPlane(MapRoute route, MapPlane p, float s, Func<float, float> X, Func<float, float> Y)
    {
        var held = route.Gate is not null && p.Leg is null;
        var color = held ? Held : Flying;
        var (cx, cy, r) = (X(p.X), Y(p.Y), FlightMap.PlaneRadius * s);
        var thick = Math.Max(2, (int)MathF.Round(2f * s));
        // A ring around the stop, its stroke inside the plane's radius (the renderer centres a stroke on the radius it is given),
        // and a plane in it: fuselage, wing, tail.
        var ring = r - thick / 2;
        Renderer.DrawEllipse(new RectInt(new PointInt((int)(cx + ring), (int)(cy + ring)), new PointInt((int)(cx - ring), (int)(cy - ring))), color, thick);
        Renderer.DrawLine(cx - r * 0.55f, cy, cx + r * 0.6f, cy, Bright, thick);
        Renderer.DrawLine(cx - r * 0.1f, cy, cx - r * 0.45f, cy - r * 0.5f, Bright, thick);
        Renderer.DrawLine(cx - r * 0.1f, cy, cx - r * 0.45f, cy + r * 0.5f, Bright, thick);
    }

    private void DrawConnection(MapConnection c, int index, float s, Func<float, float> X, Func<float, float> Y, int thin)
    {
        var lit = InChain(c);
        var color = c.Held ? Held : lit ? Bright : Dim;
        var thick = lit ? Math.Max(2, (int)MathF.Round(3f * s)) : thin;
        var (x0, y0, x1, y1) = (X(c.X0), Y(c.Y0), X(c.X1), Y(c.Y1));
        float tx, ty;
        if (c.Domestic)
        {
            // Out of the destination's side, down the corridor between rows, along the margin and into the entry from the left:
            // dashed runs that stay off every label.
            for (var i = 1; i < c.Path.Count; i++)
            {
                DrawDashedRun(X(c.Path[i - 1].X), Y(c.Path[i - 1].Y), X(c.Path[i].X), Y(c.Path[i].Y), color, thick, ArrowDashes.Phase(index), DashLength * s, GapLength * s);
            }
            (x1, y1) = (X(c.Path[^1].X), Y(c.Path[^1].Y));
            (tx, ty) = (X(c.Path[^2].X), Y(c.Path[^2].Y));
        }
        else
        {
            // An intercontinental arc: a curve bowed up out of the land, drawn as short strokes, dashed while it holds.
            var mx = (c.X0 + c.X1) / 2f;
            var cy = MathF.Max(4f, MathF.Min(c.Y0, c.Y1) - 0.12f * MathF.Abs(c.X1 - c.X0) - 24f);
            var (px, py) = (x0, y0);
            (tx, ty) = (x0, y0);
            const int steps = 28;
            for (var i = 1; i <= steps; i++)
            {
                var t = i / (float)steps;
                var u = 1f - t;
                var nx = X(u * u * c.X0 + 2f * u * t * mx + t * t * c.X1);
                var ny = Y(u * u * c.Y0 + 2f * u * t * cy + t * t * c.Y1);
                if (!c.Held || i % 3 != 0)
                {
                    Renderer.DrawLine(px, py, nx, ny, color, thick);
                }
                (tx, ty) = (px, py);
                (px, py) = (nx, ny);
            }
        }
        var head = ArrowHead * s;
        var angle = MathF.Atan2(y1 - ty, x1 - tx);
        foreach (var spread in new[] { 0.45f, -0.45f })
        {
            Renderer.DrawLine(x1, y1, x1 - head * MathF.Cos(angle - spread), y1 - head * MathF.Sin(angle - spread), color, thick);
        }
    }
}
