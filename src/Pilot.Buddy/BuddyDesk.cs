using Pilot.Ui;
using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Buddy;

/// <summary>Which card is open above (or below) the cat, in the bubble's place.</summary>
public enum DeskCard
{
    /// <summary>None: the bubble of the notice, the hover summary or nothing shows.</summary>
    None,

    /// <summary>The sessions at a glance (click).</summary>
    Peek,

    /// <summary>What the cat watches and what wakes it (right-click).</summary>
    Settings,

    /// <summary>The one-line chat input, under the bubble of an ask or a trouble (click on the cat while it speaks).</summary>
    Chat,
}

/// <summary>What is under a point of the window.</summary>
public enum TargetKind
{
    /// <summary>Nothing of the drawing: the click would pass through.</summary>
    None,

    /// <summary>The cat's body, the part that peeks on a click and drags.</summary>
    Cat,

    /// <summary>The "z Z" over the sleeping cat.</summary>
    Zzz,

    /// <summary>The cushion the cat sits on.</summary>
    Cushion,

    /// <summary>The paw badge a gone cat leaves at the edge: hover or click brings the cat back.</summary>
    Badge,

    /// <summary>The bubble, off its buttons.</summary>
    Bubble,

    /// <summary>One of the bubble's buttons; <see cref="Target.Id"/> is its label.</summary>
    BubbleButton,

    /// <summary>The open card, off its hits.</summary>
    Card,

    /// <summary>A hit of the open card; <see cref="Target.Id"/> is its id.</summary>
    CardHit,
}

/// <summary>The mouse cursor the pointer wants over the buddy window.</summary>
public enum BuddyCursor
{
    /// <summary>The arrow: nothing pressable under the pointer.</summary>
    Arrow,

    /// <summary>The hand: a pressable hit (a link, a choice, a button, a row, a settings control).</summary>
    Hand,

    /// <summary>The I-beam: the chat's text input.</summary>
    IBeam,
}

/// <summary>A thing under the pointer and, for a button or a card's hit, which.</summary>
public readonly record struct Target(TargetKind Kind, string? Id = null, int Nth = 0);

/// <summary>
/// Where the last drawn scene put its parts (device pixels), so the window can say what a point is on. Built from the <see cref="SceneLayout"/> the scene
/// returned, so hit testing and drawing share one source.
/// </summary>
public sealed class BuddyGeometry(SceneLayout layout)
{
    /// <summary>The scene's own layout.</summary>
    public SceneLayout Layout { get; } = layout;

    /// <summary>The "z Z" box in the cat's own design pixels (see <see cref="GrumpCat"/>): the corner of the cat's box a click can wake.</summary>
    public const float ZzzX = 150, ZzzY = 0, ZzzWidth = 48, ZzzHeight = 30;

    // Cards and bubbles are drawn and hit at the scene scale times the text scale.
    private float S => Layout.CardScale;

    private float C => Layout.CatDevice;

    /// <summary>The cat's body: its box down to the cushion.</summary>
    public (float X, float Y, float W, float H) CatBody => (Layout.CatX, Layout.CatY, GrumpCat.Width * C, GrumpCat.CushionY * C);

    /// <summary>The cushion under the cat.</summary>
    public (float X, float Y, float W, float H) Cushion => (Layout.CatX + 5 * C, Layout.CatY + GrumpCat.CushionY * C, GrumpCat.CushionWidth * C, GrumpCat.CushionHeight * C);

    /// <summary>The "z Z" over a sleeping cat.</summary>
    public (float X, float Y, float W, float H) Zzz => (Layout.CatX + ZzzX * C, Layout.CatY + ZzzY * C, ZzzWidth * C, ZzzHeight * C);

    /// <summary>The paw badge of a cat that went away, or null when none shows.</summary>
    public (float X, float Y, float W, float H)? Badge => Layout.BadgeW > 0 ? (Layout.BadgeX, Layout.BadgeY, Layout.BadgeW, Layout.BadgeH) : null;

    /// <summary>The bubble's rectangle, or null when none shows.</summary>
    public (float X, float Y, float W, float H)? Bubble => Layout.Bubble is { } b ? (Layout.BubbleX, Layout.BubbleY, b.Width * S, b.Height * S) : null;

    /// <summary>The open card's rectangle, or null when none shows.</summary>
    public (float X, float Y, float W, float H)? Card => Layout.Card is { } c ? (Layout.CardX, Layout.CardY, c.Width * S, c.Height * S) : null;

    /// <summary>Where an input method's candidates belong (<see cref="ChatCard.Typing"/>), or null when no box takes text.</summary>
    public (float X, float Y, float W, float H)? Typing =>
        Layout.Card is ChatCard { Typing: { } t } ? (Layout.CardX + t.X * S, Layout.CardY + t.Y * S, t.Width * S, t.Height * S) : null;

    private static bool In((float X, float Y, float W, float H) r, float x, float y) => x >= r.X && x < r.X + r.W && y >= r.Y && y < r.Y + r.H;

    /// <summary>What is at (<paramref name="x"/>, <paramref name="y"/>), the topmost first: a button or a hit, then the bubble or the card, then the cat.</summary>
    public Target At(float x, float y, bool asleep)
    {
        if (Badge is { } badge && In(badge, x, y))
        {
            return new Target(TargetKind.Badge);
        }
        if (Layout.GoneAway)
        {
            // Only the badge is there: everything else is the desktop's.
            return default;
        }
        if (Layout.Card is { } card && Card is { } cardBox && In(cardBox, x, y))
        {
            return card.HitAt((x - cardBox.X) / S, (y - cardBox.Y) / S) is { } hit ? new Target(TargetKind.CardHit, hit.Id, hit.Nth) : new Target(TargetKind.Card);
        }
        if (Layout.Bubble is { } bubble && Bubble is { } bubbleBox && In(bubbleBox, x, y))
        {
            var bx = (x - bubbleBox.X) / S;
            var by = (y - bubbleBox.Y) / S;
            foreach (var button in bubble.Buttons)
            {
                if (bx >= button.X && bx < button.X + button.Width && by >= button.Y && by < button.Y + button.Height)
                {
                    return new Target(TargetKind.BubbleButton, button.Label);
                }
            }
            return new Target(TargetKind.Bubble);
        }
        if (asleep && In(Zzz, x, y))
        {
            return new Target(TargetKind.Zzz);
        }
        if (In(CatBody, x, y))
        {
            return new Target(TargetKind.Cat);
        }
        return In(Cushion, x, y) ? new Target(TargetKind.Cushion) : default;
    }
}

/// <summary>What the desk asks of the window it sits in: a fake in a test, the SDL window in the host.</summary>
public interface IBuddyWindow
{
    /// <summary>Moves the window by (<paramref name="dx"/>, <paramref name="dy"/>) pixels while the cat is dragged.</summary>
    void MoveBy(int dx, int dy);

    /// <summary>The drag ended: the window snaps to the chosen corner of the monitor it was dropped on and remembers it.</summary>
    void Dropped();

    /// <summary>
    /// The chat card opened (<paramref name="on"/>) or closed: the window takes the keyboard and starts SDL's text input, without which no typed
    /// character reaches <see cref="BuddyDesk.TextTyped"/> (the chat box took no keys), or stops it. Called from any thread (a card opened over the
    /// pipe comes from its pool thread): the window applies it on its own thread.
    /// </summary>
    void TextInput(bool on)
    {
    }

    /// <summary>
    /// Asks the window to be raised and given the keyboard again, even when text input is already on: the wake hotkey pressed with the chat open, after
    /// Windows refused the first raise (the foreground lock), when no focus loss will come to close the card. Applied on the window's own thread.
    /// </summary>
    void Raise()
    {
    }
}

/// <summary>
/// What the person does to the cat, as the window's events reach it (DSN-2 v5): hover opens one eye, a click peeks (or, while the cat speaks, opens the
/// chat under its bubble), a right-click opens the settings, a drag moves the window, a click elsewhere or a lost focus closes the card. Pure: it
/// holds no window and no clock of its own, so a test drives it with a fake <see cref="IBuddyWindow"/>, and with a <c>startLink</c> of its own, so that
/// no browser starts (<see cref="SystemOpen.Link"/>). <see cref="Version"/> moves on every change of what is drawn, which is what the frame policy reads.
/// </summary>
public sealed class BuddyDesk(
    BuddyModel model, BuddyFeed feed, BuddyChat chat, IGuiHandOff gui, IBuddyWindow window,
    Func<BuddySettings> settings, Action<BuddySettings> changeSettings, TimeProvider time, TimeZoneInfo zone, object gate, Action wake, Action<string>? log = null, Func<string, bool>? startLink = null)
{
    /// <summary>The gate the window draws under, shared with the chat, the link and the relay.</summary>
    public object Gate => gate;

    /// <summary>The pointer must move this far from where it went down before a press is a drag, not a click.</summary>
    public const float DragThreshold = 4;

    private long _version;
    private (float X, float Y, int Button, Target Target)? _press;
    private bool _dragging;
    private bool _inputFocus;

    // The one card revealed in the chat's answer (a press on its id), null with none; and whether the next frame scrolls it into view.
    private string? _revealed;
    private int _revealedNth;
    private bool _scrollToReveal;

    // The first answer line the person scrolled to (from the top, so text arriving below leaves the lines on screen where they are); null follows the newest.
    private int? _scrollTop;

    // Fractional lines a touchpad's small wheel deltas have added up to but not yet moved, within one gesture (see WheelPause).
    private float _wheelRemainder;

    // When the last wheel event came, on the desk's clock (its monotonic timestamp); null before any.
    private long? _lastWheel;

    /// <summary>How many lines one wheel notch moves the answer.</summary>
    public const int WheelLines = 3;

    /// <summary>
    /// A pause between wheel events this long ends a gesture: the next starts with no fraction left over, as does one turning the other way or one after the
    /// pointer left the answer area, so a leftover never shifts where a new gesture starts.
    /// </summary>
    public static readonly TimeSpan WheelPause = TimeSpan.FromMilliseconds(300);

    /// <summary>The peek row's hit id (<c>row:N</c>) under the pointer, or null: it gets the highlight, the hand cursor and, when cut, its whole text.</summary>
    public string? HoveredHit { get; private set; }

    /// <summary>Which copy of <see cref="HoveredHit"/> is under the pointer (a card id named twice), 0 for the first.</summary>
    public int HoveredNth { get; private set; }

    /// <summary>True while the pointer is on a pressable peek row.</summary>
    public bool OverRow => HoveredHit is not null;

    /// <summary>The cursor the hit under the pointer wants: the hand over any card hit but the chat input, the I-beam over the input, else the arrow. Changing it never bumps the version or repaints.</summary>
    public BuddyCursor Cursor { get; private set; }

    private BuddyCursor CursorFor(Target target) => target switch
    {
        { Kind: TargetKind.CardHit, Id: "input" } => BuddyCursor.IBeam,
        // The cut asked line only shows its whole text; an id the mirror lacks does nothing when pressed: both keep the arrow.
        { Kind: TargetKind.CardHit, Id: { } cut } when ChatCard.IsCutLine(cut) => BuddyCursor.Arrow,
        { Kind: TargetKind.CardHit, Id: { } id } when id.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal) => feed.Mirror.Cards.ContainsKey(id[ChatMarkdown.CardPrefix.Length..]) ? BuddyCursor.Hand : BuddyCursor.Arrow,
        { Kind: TargetKind.CardHit or TargetKind.BubbleButton } => BuddyCursor.Hand,
        _ => BuddyCursor.Arrow,
    };

    /// <summary>The card open now.</summary>
    public DeskCard Card { get; private set; }

    /// <summary>Moves on every change of what the scene draws that the model does not report itself (a card opened, a button pressed, a character typed).</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Where the last frame put things; set by the host after each draw.</summary>
    public BuddyGeometry? Geometry
    {
        get => _geometry;
        set
        {
            _geometry = value;
            // The frame that scrolled a fresh reveal into view fixes that position as the person's own, so a later wheel starts from it.
            if (_scrollToReveal && value?.Layout.Card is ChatCard drawn && drawn.RevealedId is { } shown && shown == _revealed && drawn.RevealFirstRow >= 0)
            {
                _scrollTop = drawn.TopRow >= drawn.FollowTop ? null : drawn.TopRow;
                _scrollToReveal = false;
            }
            else if (_scrollToReveal && RevealedCard is null)
            {
                // The card left the mirror before a frame drew it: nothing to scroll to.
                _scrollToReveal = false;
            }
            // A new layout can put another hit under a still pointer (a click opened another card, a streamed answer moved a link): work the cursor out again.
            if (_pointerAt is { } at && _press is null)
            {
                Cursor = CursorFor(TargetAt(at.X, at.Y));
            }
        }
    }

    private BuddyGeometry? _geometry;
    private (float X, float Y)? _pointerAt;

    /// <summary>True while a drag is moving the window.</summary>
    public bool Dragging => _dragging;

    /// <summary>The scene's card, built with the pen it is measured with, or null while none is open.</summary>
    public Func<Pen<TSurface>, BuddyCard>? CardFactory<TSurface>() => Card switch
    {
        DeskCard.Peek => pen => PeekCard.Build(pen, feed.Peek(), HoveredHit),
        DeskCard.Settings => pen => SettingsCard.Build(pen, settings()),
        DeskCard.Chat => pen => ChatCard.Build(pen, chat, _scrollTop, HoveredHit, feed.CardTip, RevealedCard, _scrollToReveal, HoveredNth, _revealedNth),
        _ when ShownDigest is { } digest => pen => DigestCard.Build(pen, digest, HoveredHit),
        _ when HoverShows => pen => HoverCard.Build(pen, feed.Hover()),
        _ => null,
    };

    /// <summary>True while the digest of what came in while the person was away is the notice showing (#1846) and no card is open: it is drawn as a card, with rows to press.</summary>
    private bool DigestShows => ShownDigest is not null;

    /// <summary>The digest while it is the notice showing and no card is open; null otherwise.</summary>
    private BuddyDigest? ShownDigest => Card == DeskCard.None && model.Current is { Kind: NoticeKind.Digest } ? model.Digest : null;

    /// <summary>True while the hover list shows in the card's place: the pointer is on the cat (or the list), it sleeps with one eye open and no card is open.</summary>
    private bool HoverShows => Card == DeskCard.None && model.Hovering && model.Mood == BuddyMood.OneEyeOpen;

    /// <summary>
    /// What the open card (or the hover summary) would draw, as one string: the frame policy compares it with the last frame's, so a session that began
    /// to ask while the peek is open repaints it and a node event that changes nothing shown does not. The caller holds the gate.
    /// </summary>
    public string ContentKey() => Card switch
    {
        DeskCard.Peek => feed.Peek() is { } peek ? "peek|" + peek.Header + "|" + string.Join('|', peek.Rows.Select(r => $"{r.State},{r.Node},{r.What},{r.Status}")) + "|" + HoveredHit : "peek",
        DeskCard.Chat => $"chat|{chat.Input}|{chat.Composing}|{chat.Answer}|{chat.Refused}|{chat.DisabledReason}|{chat.Notice}|{chat.Working}|{chat.PendingAsk?.Question}|{chat.PendingAsk?.Keeps}|{chat.Question}|{_scrollTop}|{HoveredHit}|{HoveredNth}|{ChatTipText()}|{RevealKey()}|{_revealedNth}",
        DeskCard.Settings => "settings|" + settings(),
        _ when ShownDigest is { } digest => "digest|" + string.Join('|', digest.Items.Select(i => $"{i.Id},{i.Kind},{i.Title},{i.Body}")) + "|" + HoveredHit,
        _ => HoverShows ? "hover|" + feed.Hover().Text : string.Empty,
    };

    // The revealed card as the mirror holds it now, or null with none revealed or the card gone.
    private CardRow? RevealedCard => _revealed is not null && feed.Mirror.Cards.TryGetValue(_revealed, out var card) ? card : null;

    // What the reveal draws, as one string: the card's state, outcome, summary and choices, so a card that closes while revealed repaints.
    private string RevealKey() => _revealed is null ? string.Empty
        : RevealedCard is { } c ? $"{c.Id},{c.State},{c.Outcome},{ChatCard.SummaryOf(c)},{string.Join(';', c.Choices.Select(x => x.Label + x.AsksFor))}" : _revealed + "?";

    // The tooltip the hovered chat hit shows now, so a card that changes in the mirror while hovered repaints and nothing else does.
    private string? ChatTipText() => HoveredHit is null ? null
        : HoveredHit == ChatCard.AskedId ? chat.Question
        : HoveredHit == ChatCard.StandingId ? chat.DisabledReason ?? chat.Notice
        : HoveredHit == ChatCard.AskTextId ? chat.PendingAsk?.Question
        : HoveredHit == ChatCard.AskKeepsId ? chat.PendingAsk?.Keeps
        : HoveredHit == ChatCard.RevealSummaryId ? RevealedCard is { } shown ? ChatCard.SummaryOf(shown) : null : HoveredHit.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal) ? feed.CardTip(HoveredHit[ChatMarkdown.CardPrefix.Length..]) : null;

    private void Changed() => Interlocked.Increment(ref _version);

    private bool Asleep => model.Current is null;

    private Target TargetAt(float x, float y) => Geometry?.At(x, y, Asleep) ?? default;

    /// <summary>The pointer moved (window pixels). A drag moves the window; otherwise the cat's eye follows whether the pointer is on it.</summary>
    public void PointerMoved(float x, float y)
    {
        if (_press is { } press && !_dragging && press.Button == 1 && press.Target.Kind is TargetKind.Cat or TargetKind.Zzz or TargetKind.Cushion
            && MathF.Abs(x - press.X) + MathF.Abs(y - press.Y) > DragThreshold)
        {
            _dragging = true;
        }
        if (_dragging && _press is { } grab)
        {
            window.MoveBy((int)MathF.Round(x - grab.X), (int)MathF.Round(y - grab.Y));
            return;
        }
        _pointerAt = (x, y);
        if (OverAnswer(x, y) is null)
        {
            // Off the answer the gesture is over: a fraction left from it does not carry into the next.
            _wheelRemainder = 0;
        }
        TrackRow(TargetAt(x, y));
        Cursor = CursorFor(TargetAt(x, y));
        var over = TargetAt(x, y).Kind is TargetKind.Cat or TargetKind.Zzz or TargetKind.Cushion or TargetKind.Badge || OnHoverList(x, y);
        SetHover(over);
    }

    // The hover list stays while the pointer travels to it from the cat, over the gap between them, so a row can be pressed.
    private bool OnHoverList(float x, float y)
    {
        if (!HoverShows || Geometry?.Card is not { } box)
        {
            return false;
        }
        var gap = BuddyScene.BubbleGap * Geometry.Layout.Scale;  // the gap is the scene's, not the text's
        return x >= box.X - gap && x < box.X + box.W + gap && y >= box.Y - gap && y < box.Y + box.H + gap;
    }

    private void TrackRow(Target target)
    {
        var id = target is { Kind: TargetKind.CardHit, Id: { } hit }
            && (((Card == DeskCard.Peek || DigestShows) && hit.StartsWith("row:", StringComparison.Ordinal))
                || (Card == DeskCard.Chat && (ChatCard.IsCutLine(hit) || hit.StartsWith(ChatCard.ChoicePrefix, StringComparison.Ordinal)
                    || hit.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal)))) ? hit : null;
        var nth = id is null ? 0 : target.Nth;
        if (id != HoveredHit || nth != HoveredNth)
        {
            HoveredHit = id;
            HoveredNth = nth;
            Changed();
        }
    }

    /// <summary>
    /// The wheel turned by <paramref name="dy"/> notches (positive is up, toward earlier text) with the pointer at (<paramref name="x"/>, <paramref name="y"/>) in
    /// window pixels. It scrolls the chat's answer by whole lines when the pointer is over the answer area, clamped to the text; reaching the bottom follows
    /// the newest text again.
    /// </summary>
    public void Wheel(float dy, float x, float y)
    {
        if (OverAnswer(x, y) is not { } card)
        {
            _wheelRemainder = 0;
            return;
        }
        if (card.FollowTop == 0 || dy == 0)
        {
            return;
        }
        // A new gesture (after a pause, or turning the other way) starts from a whole line, not from what the last one left over.
        var now = time.GetTimestamp();
        if ((_lastWheel is { } last && time.GetElapsedTime(last, now) >= WheelPause) || MathF.Sign(dy) != MathF.Sign(_wheelRemainder))
        {
            _wheelRemainder = 0;
        }
        _lastWheel = now;
        // Start from the desk's own position, not the drawn card's: several wheel events can arrive before one draw.
        var total = _wheelRemainder + dy * WheelLines;
        // A small epsilon keeps ten 0.1 deltas from adding up to 2.9999998 and waiting for one more.
        var whole = (int)MathF.Truncate(total + MathF.Sign(total) * 1e-3f);
        _wheelRemainder = total - whole;
        var next = Math.Clamp((_scrollTop ?? card.FollowTop) - whole, 0, card.FollowTop);
        if (whole != 0 && (next <= 0 || next >= card.FollowTop))
        {
            _wheelRemainder = 0;
        }
        int? scroll = next >= card.FollowTop ? null : next;
        if (scroll != _scrollTop)
        {
            _scrollTop = scroll;
            Changed();
        }
    }

    // The chat card when the pointer at (x, y), in window pixels, is over its answer area, else null.
    private ChatCard? OverAnswer(float x, float y)
    {
        if (Card != DeskCard.Chat || Geometry is not { Card: { } box } geometry || geometry.Layout.Card is not ChatCard card || card.AnswerArea is not { } area)
        {
            return null;
        }
        var s = geometry.Layout.CardScale;
        return x < box.X + area.X * s || x >= box.X + (area.X + area.W) * s || y < box.Y + area.Y * s || y >= box.Y + (area.Y + area.H) * s ? null : card;
    }

    // Pins the answer to its newest text again (a card opened, a question sent), with no wheel fraction left from before.
    private void Follow()
    {
        // A new question, a card opened or closed: the revealed card folds.
        _revealed = null;
        _revealedNth = 0;
        _scrollToReveal = false;
        _scrollTop = null;
        _wheelRemainder = 0;
    }

    /// <summary>The pointer left the window.</summary>
    public void PointerLeft()
    {
        _pointerAt = null;
        _wheelRemainder = 0;
        TrackRow(default);
        Cursor = BuddyCursor.Arrow;
        SetHover(false);
    }

    private void SetHover(bool over)
    {
        // The hover only matters while the cat sleeps with nothing open; the model keeps it and shows it when it can.
        var was = model.Mood;
        model.Hover(over && Card == DeskCard.None);
        if (model.Mood != was)
        {
            Changed();
        }
    }

    /// <summary>A button went down at (<paramref name="x"/>, <paramref name="y"/>): 1 is the left one, 3 the right one.</summary>
    public void ButtonDown(int button, float x, float y) => _press = (x, y, button, TargetAt(x, y));

    /// <summary>The button came up: it ends a drag, or it was a click on what it went down on.</summary>
    public void ButtonUp(int button, float x, float y)
    {
        var press = _press;
        _press = null;
        if (_dragging)
        {
            _dragging = false;
            window.Dropped();
            Changed();
            return;
        }
        if (press is not { } p || p.Button != button)
        {
            return;
        }
        var up = TargetAt(x, y);
        // A click is a press and a release on the same thing.
        if (up != p.Target)
        {
            return;
        }
        if (button == 3)
        {
            if (up.Kind is TargetKind.Cat or TargetKind.Zzz or TargetKind.Cushion)
            {
                Open(Card == DeskCard.Settings ? DeskCard.None : DeskCard.Settings);
            }
            return;
        }
        if (button != 1)
        {
            return;
        }
        switch (up.Kind)
        {
            case TargetKind.Badge:
                // A click on the badge brings the cat back (a hover did already; this is for a pointer that came in with a press).
                model.Return();
                Changed();
                break;
            case TargetKind.Cat:
            case TargetKind.Zzz:
            case TargetKind.Cushion:
                // #1381 section 5: the chat is always reachable, from a sleeping or idle cat too (the input focused); the peek card is one link away.
                Open(Card != DeskCard.None ? DeskCard.None : DeskCard.Chat);
                break;
            case TargetKind.BubbleButton when up.Id is { } bubble:
                PressBubbleButton(bubble);
                break;
            case TargetKind.CardHit when up.Id is { } cardHit:
                PressCardHit(cardHit, up.Nth);
                break;
            case TargetKind.None:
                // A click that reaches the window off the drawing (the window had no shape): closes the card.
                Open(DeskCard.None);
                break;
        }
    }

    /// <summary>The window lost the focus: a click anywhere else closes the card.</summary>
    public void FocusLost()
    {
        _press = null;
        _dragging = false;
        _inputFocus = false;
        Open(DeskCard.None);
        SetHover(false);
    }

    /// <summary>Opens the settings card, as a right-click does: for <c>pilot-buddy settings</c>, the way back to the switch while clicks pass through a sleeping cat.</summary>
    public void ShowSettings() => Open(DeskCard.Settings);

    /// <summary>
    /// The wake hotkey (#1574): brings a gone-away cat back, wakes it and opens the chat with the input focused (the window raised and text input on). With
    /// the chat already open it stays open and the window is asked for the keyboard again. The caller holds the gate.
    /// </summary>
    public void Summon()
    {
        model.Return();
        if (Card == DeskCard.Chat)
        {
            window.Raise();
            Changed();
            return;
        }
        Open(DeskCard.Chat);
    }

    /// <summary>Esc closes the card.</summary>
    public void Escape() => Open(DeskCard.None);

    private void Open(DeskCard card)
    {
        if (card == Card)
        {
            return;
        }
        // The window's text input follows the chat only: asked when the chat opens or closes, not on a switch between the other cards.
        var chatChanged = (card == DeskCard.Chat) != (Card == DeskCard.Chat);
        Card = card;
        Follow();
        HoveredHit = null;
        HoveredNth = 0;
        Cursor = BuddyCursor.Arrow;
        _inputFocus = card == DeskCard.Chat;
        if (chatChanged)
        {
            window.TextInput(card == DeskCard.Chat);
            // The input method drops what it composes when text input stops, and says so to a card that is no longer there.
            chat.Compose(string.Empty, 0);
        }
        model.Engaged(card != DeskCard.None);
        chat.CardOpen = card == DeskCard.Chat;
        model.Hover(false);
        if (card == DeskCard.Chat)
        {
            _ = RunAsync(ct => chat.RefreshAsync(ct));
        }
        Changed();
    }

    private void PressBubbleButton(string label)
    {
        var notice = model.Current;
        if (label == SpeechBubble.LaterLabel)
        {
            model.Dismiss();
            Changed();
            return;
        }
        // "Open the chat" / "Open the run": the GUI opens the card the notice is about; the notice has been seen, so the cat sleeps.
        if (notice is not null)
        {
            // The hand-off blocks (a GUI's channel, or the GUI starting), so it runs on the pool; the notice is dismissed only once the GUI has taken it,
            // else it stays showing: a CI failure must not be gone because pilot-gui was not running.
            var id = notice.Id;
            HandOff(notice.Id.StartsWith("card:", StringComparison.Ordinal) ? BuddyFeed.CardLink(notice.Id["card:".Length..]) : string.Empty, () =>
            {
                if (model.Current is { } now && now.Id == id)
                {
                    model.Dismiss();
                }
            });
        }
    }

    private void PressCardHit(string id, int nth)
    {
        switch (Card)
        {
            case DeskCard.Settings:
                if (id == "done")
                {
                    Open(DeskCard.None);
                }
                else if (SettingsCard.Press(settings(), id, time.GetUtcNow(), zone) is { } changed)
                {
                    changeSettings(changed);
                    Changed();
                }
                break;
            case DeskCard.None when ShownDigest is not null && id == DigestCard.LaterId:
                model.Dismiss();
                Changed();
                break;
            case DeskCard.None when ShownDigest is { } shownDigest && id.StartsWith("row:", StringComparison.Ordinal) && int.TryParse(id.AsSpan(4), out var digestRow):
                // A row of the digest hands the GUI that item's card or flight; a say has no link and opens the chat.
                var items = shownDigest.Items;
                if (digestRow >= 0 && digestRow < items.Count)
                {
                    if (feed.DigestLink(items[digestRow]) is { } digestLink)
                    {
                        HandOff(digestLink, null);
                    }
                    else
                    {
                        Open(DeskCard.Chat);
                    }
                }
                break;
            case DeskCard.None when HoverShows && id.StartsWith("row:", StringComparison.Ordinal) && int.TryParse(id.AsSpan(4), out var hoverRow):
                // A row of the hover list hands the GUI that card's link.
                var hoverRows = feed.Hover().Rows;
                if (hoverRow >= 0 && hoverRow < hoverRows.Count)
                {
                    HandOff(hoverRows[hoverRow].Link ?? string.Empty, null);
                }
                break;
            case DeskCard.Peek when id == PeekCard.TalkId:
                Open(DeskCard.Chat);
                break;
            case DeskCard.Chat when id == ChatCard.SessionsId:
                Open(DeskCard.Peek);
                break;
            case DeskCard.Peek when id.StartsWith("row:", StringComparison.Ordinal) && int.TryParse(id.AsSpan(4), out var row):
                var rows = feed.Peek().Rows;
                if (row >= 0 && row < rows.Count)
                {
                    HandOff(rows[row].Link ?? string.Empty, null);
                }
                break;
            case DeskCard.Chat:
                PressChat(id, nth);
                break;
        }
    }

    private void PressChat(string id, int nth)
    {
        if (id == "more")
        {
            _ = RunAsync(_ =>
            {
                chat.OpenInGui();
                return Task.CompletedTask;
            });
        }
        else if (id == "whatsgoing")
        {
            Follow();
            _ = RunAsync(ct => chat.AskWhatsGoingOnAsync(ct));
        }
        else if (id.StartsWith("choice:", StringComparison.Ordinal) && int.TryParse(id.AsSpan(7), out var i) && chat.PendingAsk is { } ask && i >= 0 && i < ask.Choices.Count)
        {
            var button = ask.Choices[i];
            _ = RunAsync(ct => chat.PressAsync(button, ct));
        }
        else if (id.StartsWith(ChatMarkdown.LinkPrefix, StringComparison.Ordinal) && int.TryParse(id.AsSpan(ChatMarkdown.LinkPrefix.Length), out var n)
            && Geometry?.Layout.Card is ChatCard card && n >= 0 && n < card.LinkUrls.Count)
        {
            var link = card.LinkUrls[n];
            _ = RunAsync(_ =>
            {
                chat.SayMissed(SystemOpen.Link(link, startLink)?.Said);
                return Task.CompletedTask;
            });
        }
        else if (id.StartsWith(ChatMarkdown.CardPrefix, StringComparison.Ordinal))
        {
            // A card id the mirror holds toggles its reveal; a press on another id moves it; an id the mirror lacks does nothing.
            var cardId = id[ChatMarkdown.CardPrefix.Length..];
            if (feed.Mirror.Cards.ContainsKey(cardId))
            {
                // The same copy folds it; another copy of the same id (or another id) moves it there.
                var same = _revealed == cardId && _revealedNth == nth;
                _revealed = same ? null : cardId;
                _revealedNth = same ? 0 : nth;
                _scrollToReveal = _revealed is not null;
                Changed();
            }
        }
        else if (id.StartsWith(ChatCard.ChoicePrefix, StringComparison.Ordinal) && id.LastIndexOf(':') is var colon && colon > ChatCard.ChoicePrefix.Length
            && int.TryParse(id.AsSpan(colon + 1), out var number) && feed.Mirror.Cards.TryGetValue(id[ChatCard.ChoicePrefix.Length..colon], out var answered)
            && answered.State == CardState.Open && ChatCard.OnlyOpens(answered) is null && number >= 1 && number <= answered.Choices.Length && answered.Choices[number - 1].AsksFor is null)
        {
            var answeredId = answered.Id;
            var choice = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            _ = RunAsync(ct => chat.AnswerCardAsync(answeredId, choice, ct));
        }
        else if (id.StartsWith(ChatCard.GuiPrefix, StringComparison.Ordinal) && feed.Mirror.Cards.ContainsKey(id[ChatCard.GuiPrefix.Length..]))
        {
            HandOff(feed.CardLinkFor(id[ChatCard.GuiPrefix.Length..]), null);
        }
        else if (id == "input")
        {
            _inputFocus = true;
        }
    }

    /// <summary>Typed text goes to the chat input while the chat card is open.</summary>
    public void TextTyped(string text)
    {
        if (Card == DeskCard.Chat && _inputFocus)
        {
            chat.Type(text);
            Changed();
        }
    }

    /// <summary>What an input method composes in the chat input (<see cref="BuddyChat.Compose"/>).</summary>
    public void TextComposed(string text, int caret)
    {
        if (Card == DeskCard.Chat && _inputFocus)
        {
            chat.Compose(text, caret);
            Changed();
        }
    }

    /// <summary>Backspace in the chat input.</summary>
    public void BackspacePressed()
    {
        if (Card == DeskCard.Chat && _inputFocus)
        {
            chat.Backspace();
            Changed();
        }
    }

    /// <summary>Enter in the chat input sends it to the watchtower.</summary>
    public void EnterPressed()
    {
        if (Card == DeskCard.Chat && _inputFocus)
        {
            Follow();
            _ = RunAsync(ct => chat.EnterAsync(ct));
        }
    }

    /// <summary>
    /// Hands <paramref name="link"/> to the running GUI, starting it when none runs, on the thread pool. <paramref name="taken"/> runs under the gate once the GUI took
    /// it (not when neither worked); the window repaints either way.
    /// </summary>
    private void HandOff(string link, Action? taken) => _ = RunAsync(_ =>
    {
        if (gui.Open(link) || gui.Launch(link))
        {
            if (taken is not null)
            {
                lock (gate)
                {
                    taken();
                }
            }
        }
        return Task.CompletedTask;
    });

    /// <summary>
    /// A chat verb runs on the thread pool; the desk repaints when it ends, under the gate the host draws under. Nothing awaits the task, so it never ends
    /// faulted: whatever the work throws is caught here, and the window repaints and wakes whatever it was.
    /// </summary>
    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        try
        {
            await Task.Run(() => work(CancellationToken.None)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled: nothing to say, the repaint below shows where it stands.
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException)
        {
            // The node did not answer: the chat card shows why from the feed's own state on the next frame.
        }
        catch (Exception ex)
        {
            // Anything else would go unobserved and leave the card as it was: log it, then repaint as ever.
            log?.Invoke($"pilot-buddy: a chat action failed ({ex.GetType().Name}): {ex.Message}");
        }
        lock (gate)
        {
            Changed();
        }
        wake();
    }

    /// <summary>A card opened by the watchtower's <c>buddy_point</c> or a change from outside the person's hand reports itself through the model; this only repaints.</summary>
    public void Touch() => Changed();
}
