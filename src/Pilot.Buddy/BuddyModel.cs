namespace Pilot.Buddy;

/// <summary>What a notice is: an ask (a session waits on the person), trouble (CI failed or something is stuck) or good news (a PR merged, a flight landed).</summary>
public enum NoticeKind
{
    /// <summary>A watchtower session needs the person: amber bubble, "Open the chat" and "Later".</summary>
    Ask,

    /// <summary>CI failed or a leg is stuck: red bubble with the error icon, "Open the run" and "Later".</summary>
    Trouble,

    /// <summary>A PR merged or a flight landed: a bubble with no buttons for <see cref="BuddyModel.GoodNewsFor"/>, then the cat sleeps by itself.</summary>
    GoodNews,

    /// <summary>What came in while the person was away (#1846): one bubble with the counts, shown once on return and kept until "Later". Made by the model, never told to it.</summary>
    Digest,
}

/// <summary>
/// What the cat shows once on the person's return (#1846): the notices held while they were away and still open, failures first, then asks, then merged or
/// landed, each kind in the order it came. <see cref="Items"/> shrinks as the things close and the digest goes with its last item.
/// </summary>
public sealed record BuddyDigest(IReadOnlyList<BuddyNotice> Items)
{
    /// <summary>How many items are failures.</summary>
    public int Failures => Items.Count(i => i.Kind == NoticeKind.Trouble);

    /// <summary>How many items are asks.</summary>
    public int Asks => Items.Count(i => i.Kind == NoticeKind.Ask);

    /// <summary>How many items are merged or landed.</summary>
    public int Landed => Items.Count(i => i.Kind == NoticeKind.GoodNews);

    /// <summary>
    /// The counts in words, e.g. "1 failed · 2 asks for you · 1 merged or landed"; only the non-zero ones. The one wording of the counts: the digest's
    /// bubble and its card both read it.
    /// </summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Failures > 0)
            {
                parts.Add($"{Failures} failed");
            }
            if (Asks > 0)
            {
                parts.Add($"{Asks} {(Asks == 1 ? "ask" : "asks")} for you");
            }
            if (Landed > 0)
            {
                parts.Add($"{Landed} merged or landed");
            }
            return string.Join(" · ", parts);
        }
    }
}

/// <summary>One thing the cat tells. <paramref name="Id"/> is the key the host clears it by (a trouble clears when its failure does).</summary>
public sealed record BuddyNotice(string Id, NoticeKind Kind, string Title, string Body)
{
    /// <summary>What the button is called that opens the thing; null for the words of its kind (<see cref="SpeechBubble.PrimaryLabel"/>).</summary>
    public string? Opens { get; init; }
}

/// <summary>The cat's moods, as the model reports them (DSN-2 v5): what the window draws follows from this and <see cref="BuddyModel.GrumpyFace"/>.</summary>
public enum BuddyMood
{
    /// <summary>Curled up on its cushion, saying nothing.</summary>
    Asleep,

    /// <summary>Hovered while asleep: one eye open, the one-line summary in a bubble.</summary>
    OneEyeOpen,

    /// <summary>An ask is showing: wide eyes, a little "o", a yellow "!".</summary>
    Attention,

    /// <summary>Good news is showing: blush, a tiny smile, "...fine.".</summary>
    GoodNews,

    /// <summary>Trouble is showing: furious, red bubble.</summary>
    Trouble,
}

/// <summary>Whether the cat is here, walking off, away (only a badge at the edge) or walking back (#1381 section 2).</summary>
public enum AwayPhase
{
    /// <summary>On its cushion as ever.</summary>
    Present,

    /// <summary>The one-off leaving animation, after the long quiet sleep.</summary>
    Leaving,

    /// <summary>Away: the window shows only the clickable badge, and no frame is asked for.</summary>
    Gone,

    /// <summary>The one-off return animation, after a wake.</summary>
    Returning,
}

/// <summary>
/// The buddy's state, pure and driven by a <see cref="TimeProvider"/>: no thread, no timer, no frame loop. The host asks <see cref="Mood"/> and
/// the other reads whenever it draws, and sleeps until <see cref="NextWake"/> (the end of good news, the next breath) rather than ticking.
/// <para>
/// One bubble shows at a time; more notices queue behind it (trouble ahead of asks ahead of good news, each kind in the order it came). "Later"
/// puts the cat back to sleep for that notice only: the next one in the queue shows, and a trouble stays <em>open</em> after it, so the cat keeps
/// its grumpy face (<see cref="GrumpyFace"/>) while it sleeps until <see cref="Clear"/> says the failure is gone.
/// </para>
/// </summary>
public sealed class BuddyModel(TimeProvider time)
{
    /// <summary>How long good news shows before the cat goes back to sleep by itself.</summary>
    public static readonly TimeSpan GoodNewsFor = TimeSpan.FromSeconds(10);

    /// <summary>How long one breathing pose lasts: the body grows by two pixels for a step and back for the next.</summary>
    public static readonly TimeSpan BreathStep = TimeSpan.FromSeconds(2.5);

    private readonly List<BuddyNotice> _waiting = [];
    private readonly HashSet<string> _openFailures = new(StringComparer.Ordinal);
    private readonly DateTimeOffset _born = time.GetUtcNow();
    private readonly HashSet<string> _badged = new(StringComparer.Ordinal);
    private readonly List<BuddyNotice> _held = [];
    private bool _away;
    private BuddyDigest? _digest;
    private BuddyNotice? _current;
    private DateTimeOffset _shownAt;
    private bool _hover;
    private bool _engaged;
    private AwayPhase _phase;
    private DateTimeOffset _phaseAt;
    private DateTimeOffset? _quietSince;
    private TimeSpan? _longSleep;

    /// <summary>How long the leaving animation plays, and the return: each a second or two of frames, once.</summary>
    public static readonly TimeSpan LeaveFor = TimeSpan.FromSeconds(1.6), ReturnFor = TimeSpan.FromSeconds(1.2);

    /// <summary>One step of the leave and return animations: a frame each, and none between them.</summary>
    public static readonly TimeSpan AnimStep = TimeSpan.FromMilliseconds(100);

    /// <summary>The longest a gone cat's wake time is ahead: a deadline for the host's wait, not a poll (it draws nothing when it comes).</summary>
    public static readonly TimeSpan LongestIdle = TimeSpan.FromMinutes(1);

    /// <summary>The quiet sleep after which the cat goes away; null is never. The host sets it from the settings.</summary>
    public TimeSpan? LongSleep
    {
        get => _longSleep;
        set
        {
            _longSleep = value;
            // Never while the cat is leaving or gone: nothing would ever bring it back by itself, so it returns now.
            if (value is null && _phase is AwayPhase.Leaving or AwayPhase.Gone)
            {
                Wake();
            }
            Settle();
        }
    }

    /// <summary>Where the cat is now: here, leaving, gone or returning. Reading it lets a finished animation or an elapsed long sleep take effect.</summary>
    public AwayPhase Phase
    {
        get
        {
            Settle();
            return _phase;
        }
    }

    /// <summary>How far the animation of <see cref="Phase"/> is, 0 to 1 (Leaving: 0 on its cushion, 1 away; Returning: 0 away, 1 back). 0 for Present, 1 for Gone.</summary>
    public float AwayProgress
    {
        get
        {
            Settle();
            var spent = (time.GetUtcNow() - _phaseAt).TotalSeconds;
            return _phase switch
            {
                AwayPhase.Leaving => (float)Math.Clamp(spent / LeaveFor.TotalSeconds, 0, 1),
                AwayPhase.Returning => (float)Math.Clamp(spent / ReturnFor.TotalSeconds, 0, 1),
                AwayPhase.Gone => 1f,
                _ => 0f,
            };
        }
    }

    /// <summary>The animation's frame, one per <see cref="AnimStep"/> while leaving or returning and 0 otherwise: what the frame policy compares.</summary>
    public int AnimFrame
    {
        get
        {
            Settle();
            return _phase is AwayPhase.Leaving or AwayPhase.Returning ? (int)((time.GetUtcNow() - _phaseAt).Ticks / AnimStep.Ticks) : 0;
        }
    }

    /// <summary>A card (the peek, the settings, the chat) is open: the cat is not quietly asleep then, so it does not go away.</summary>
    public void Engaged(bool engaged)
    {
        _engaged = engaged;
        Settle();
    }

    /// <summary>Brings the cat back (a click on the badge): the return animation, then asleep or speaking. A no-op when it is here.</summary>
    public void Return() => Wake();

    private void Wake()
    {
        Settle();
        if (_phase is AwayPhase.Leaving or AwayPhase.Gone)
        {
            // A wake while still leaving walks back from where the cat is (the smoothstep is symmetric: leave progress p is the return's 1 - p), never from out of the window.
            var from = _phase == AwayPhase.Leaving ? 1 - Math.Clamp((time.GetUtcNow() - _phaseAt).TotalSeconds / LeaveFor.TotalSeconds, 0, 1) : 0;
            _phase = AwayPhase.Returning;
            _phaseAt = time.GetUtcNow() - TimeSpan.FromSeconds(from * ReturnFor.TotalSeconds);
        }
        _quietSince = null;
        Settle();
    }

    private bool Quiet => _current is null && _badged.Count == 0 && !_hover && !_engaged;

    // Moves the away lifecycle on to now: quiet long enough leads to leaving and on to gone, a finished return to present. Called on every read and write,
    // so the model needs no timer; the host sleeps until NextWake.
    private void Settle()
    {
        Advance();
        var now = time.GetUtcNow();
        if (_phase == AwayPhase.Returning && now - _phaseAt >= ReturnFor)
        {
            _phase = AwayPhase.Present;
            _quietSince = _phaseAt + ReturnFor;
        }
        if (_phase == AwayPhase.Present)
        {
            if (!Quiet)
            {
                _quietSince = null;
            }
            else
            {
                _quietSince ??= now;
                if (_longSleep is { } sleep && now - _quietSince >= sleep)
                {
                    _phase = AwayPhase.Leaving;
                    _phaseAt = _quietSince.Value + sleep;
                    _quietSince = null;
                }
            }
        }
        if (_phase == AwayPhase.Leaving && now - _phaseAt >= LeaveFor)
        {
            _phase = AwayPhase.Gone;
            _phaseAt += LeaveFor;
        }
    }

    /// <summary>The notice whose bubble shows now, or null. Reading it first lets a finished good news go.</summary>
    public BuddyNotice? Current
    {
        get
        {
            Advance();
            return _current;
        }
    }

    /// <summary>Notices behind the showing one (the peek lists them).</summary>
    public IReadOnlyList<BuddyNotice> Waiting => _waiting;

    /// <summary>True while a failure is open, shown or put off with "Later": the cat's face stays grumpy, asleep too.</summary>
    public bool GrumpyFace => _openFailures.Count > 0;

    /// <summary>The ids of the open failures.</summary>
    public IReadOnlyCollection<string> OpenFailures => _openFailures;

    /// <summary>Which of the five moods the cat is in now.</summary>
    public BuddyMood Mood => Current?.Kind switch
    {
        NoticeKind.Ask => BuddyMood.Attention,
        NoticeKind.Trouble => BuddyMood.Trouble,
        NoticeKind.GoodNews => BuddyMood.GoodNews,
        // The digest looks as grave as its most serious item.
        NoticeKind.Digest => _digest is { Failures: > 0 } ? BuddyMood.Trouble : _digest is { Asks: > 0 } ? BuddyMood.Attention : BuddyMood.GoodNews,
        // A badged card (another client shows the cards, #1357) wakes the cat to one eye open too, with no bubble.
        _ => _hover || _badged.Count > 0 ? BuddyMood.OneEyeOpen : BuddyMood.Asleep,
    };

    /// <summary>True while the pointer is over the cat: only then is the one-line summary shown, never for a badge alone.</summary>
    public bool Hovering => _hover;

    /// <summary>How many normal cards are held as a count badge instead of a bubble (a GUI shows the cards and has them).</summary>
    public int BadgeCount => _badged.Count;

    /// <summary>
    /// A normal card that another client shows: the cat wakes to one eye open with a count badge, and no bubble or toast comes of it. The same id
    /// badged twice counts once; <see cref="Clear"/> or <see cref="Unbadge"/> takes it off.
    /// </summary>
    public void Badge(string id)
    {
        _badged.Add(id);
        if (!_away)
        {
            Wake();
        }
    }

    /// <summary>The ids held as a badge, a copy: the feed rebuilds the set from the mirror at each fold.</summary>
    public IReadOnlyList<string> BadgedIds => [.. _badged];

    /// <summary>Takes a card off the badge (it shows as a bubble now, or is gone); true when it was on it.</summary>
    public bool Unbadge(string id)
    {
        var was = _badged.Remove(id);
        Settle();
        return was;
    }

    /// <summary>True when <paramref name="id"/> is held as a badge.</summary>
    public bool IsBadged(string id) => _badged.Contains(id);

    /// <summary>The breathing pose, 0 or 1: a step on a timer of <see cref="BreathStep"/>, not a frame loop.</summary>
    public int BreathPose => Phase == AwayPhase.Gone ? 0 : (int)((time.GetUtcNow() - _born).Ticks / BreathStep.Ticks % 2);

    /// <summary>The pointer is over the cat. It only matters while the cat sleeps; a showing bubble is not replaced by it.</summary>
    public void Hover(bool over)
    {
        _hover = over;
        if (over)
        {
            // The pointer on the badge (the only thing of a gone cat the window holds) brings it back.
            Wake();
        }
        else
        {
            Settle();
        }
    }

    /// <summary>
    /// Tells the cat something. A trouble also opens its failure (until <see cref="Clear"/>). A notice with the id of one already showing or
    /// waiting replaces it in place (a card raised again), so the queue never holds the same ask twice.
    /// </summary>
    public void Tell(BuddyNotice notice)
    {
        Advance();
        // While the person is away every new notice is held for the digest, a bubble that stayed up or not (#1846): nothing pops, and what came in while
        // away is all in the one digest on return.
        var holds = _away;
        if (!holds)
        {
            Wake();
        }
        if (notice.Kind == NoticeKind.Trouble)
        {
            _openFailures.Add(notice.Id);
        }
        if (Replace(notice))
        {
            return;
        }
        if (holds)
        {
            _held.Add(notice);
            return;
        }
        if (_current is null)
        {
            Show(notice);
            return;
        }
        // Behind the showing one: trouble ahead of asks ahead of good news, each kind in arrival order.
        var at = _waiting.Count;
        while (at > 0 && Rank(_waiting[at - 1].Kind) > Rank(notice.Kind))
        {
            at--;
        }
        _waiting.Insert(at, notice);
    }

    /// <summary>
    /// Puts <paramref name="notice"/> in place of the one with its id wherever that one is (held, showing, waiting or in the digest), and tells nothing new;
    /// false when no notice has that id. The feed uses it for a second word about the same thing (a flight's merge after its landing), so one thing is one item.
    /// </summary>
    public bool Replace(BuddyNotice notice)
    {
        Advance();
        var h = _held.FindIndex(w => w.Id == notice.Id);
        if (h >= 0)
        {
            _held[h] = notice;
            return true;
        }
        if (_current?.Id == notice.Id)
        {
            _current = notice;
            return true;
        }
        var i = _waiting.FindIndex(w => w.Id == notice.Id);
        if (i >= 0)
        {
            _waiting[i] = notice;
            return true;
        }
        if (_digest is { } digest && digest.Items.Any(d => d.Id == notice.Id))
        {
            _digest = new BuddyDigest([.. digest.Items.Select(d => d.Id == notice.Id ? notice : d)]);
            SyncDigestNotice();
            return true;
        }
        return false;
    }

    /// <summary>"Later" (or the button that opened it): this notice goes, the next one shows or the cat sleeps. A trouble's failure stays open.</summary>
    public BuddyNotice? Dismiss()
    {
        Advance();
        var gone = _current;
        _current = null;
        if (gone is { Kind: NoticeKind.Digest })
        {
            // The digest is a look back, not a bubble per notice: dropping it does not replay them. A say's failure has no card to close it, so it ends here.
            foreach (var item in _digest?.Items ?? [])
            {
                if (item.Id.StartsWith("say:", StringComparison.Ordinal))
                {
                    _openFailures.Remove(item.Id);
                }
            }
            _digest = null;
        }
        else if (gone is { } said && said.Id.StartsWith("say:", StringComparison.Ordinal))
        {
            // A failure the watchtower opened by saying it has no card to close it: it ends with its notice.
            _openFailures.Remove(said.Id);
        }
        ShowNext();
        Settle();
        return gone;
    }

    /// <summary>The thing the notice was about is over: its notice goes wherever it is, and a failure stops being open.</summary>
    public void Clear(string id)
    {
        Advance();
        _openFailures.Remove(id);
        _badged.Remove(id);
        _waiting.RemoveAll(w => w.Id == id);
        _held.RemoveAll(w => w.Id == id);
        if (_digest is { } digest && digest.Items.Any(i => i.Id == id))
        {
            // The digest goes with its last item, showing or waiting behind a bubble: no bare "While you were away" is left to pop later.
            var left = digest.Items.Where(i => i.Id != id).ToList();
            _digest = left.Count == 0 ? null : new BuddyDigest(left);
            SyncDigestNotice();
        }
        if (_current?.Id == id)
        {
            _current = null;
            ShowNext();
        }
        Settle();
    }

    /// <summary>True while the person is away (locked, or no input for the away time): notices are held, not shown. Set by <see cref="SetAway"/>.</summary>
    public bool PersonAway => _away;

    /// <summary>The notices held while the person is away, in the order they came.</summary>
    public IReadOnlyList<BuddyNotice> Held => _held;

    /// <summary>
    /// The digest showing now, waiting its turn behind a bubble, or set aside while the person is away again (it shows on their return, with what came
    /// in meanwhile folded in); null when there is none. There is never more than one.
    /// </summary>
    public BuddyDigest? Digest => _digest;

    /// <summary>The id of the digest's notice.</summary>
    public const string DigestId = "digest";

    private static BuddyNotice DigestNotice(BuddyDigest digest) => new(DigestId, NoticeKind.Digest, "While you were away", digest.Summary);

    /// <summary>
    /// The person left (true) or is back (false). Leaving changes nothing showing. Coming back with nothing held does nothing; with something held the cat
    /// wakes once (a gone one returns) and one digest shows, failures first, then asks, then merged or landed. A digest from an earlier return that is
    /// still up, waiting behind a bubble or set aside takes what was held in: there is one digest, never a second.
    /// </summary>
    public void SetAway(bool away)
    {
        Advance();
        if (_away == away)
        {
            return;
        }
        _away = away;
        if (away)
        {
            Settle();
            return;
        }
        var placed = _current is { Kind: NoticeKind.Digest } || _waiting.Exists(w => w.Kind == NoticeKind.Digest);
        if (_held.Count == 0 && (_digest is null || placed))
        {
            Settle();
            return;
        }
        // The earlier digest's items came first, so a stable sort by kind keeps the arrival order within each kind.
        _digest = new BuddyDigest([.. (_digest?.Items ?? []).Concat(_held).OrderBy(h => Rank(h.Kind))]);
        _held.Clear();
        Wake();
        if (placed)
        {
            SyncDigestNotice();
        }
        else if (_current is null)
        {
            Show(DigestNotice(_digest));
        }
        else
        {
            _waiting.Insert(0, DigestNotice(_digest));
        }
        Settle();
    }

    // Keeps the digest's one notice true to _digest wherever it is: its counts refreshed when it shows or waits, and gone (the next notice showing) with the
    // digest. It never places a digest that is set aside; SetAway does that on the return.
    private void SyncDigestNotice()
    {
        var at = _waiting.FindIndex(w => w.Kind == NoticeKind.Digest);
        if (_digest is null)
        {
            if (at >= 0)
            {
                _waiting.RemoveAt(at);
            }
            if (_current is { Kind: NoticeKind.Digest })
            {
                _current = null;
                ShowNext();
            }
            return;
        }
        if (_current is { Kind: NoticeKind.Digest })
        {
            _current = DigestNotice(_digest);
        }
        else if (at >= 0)
        {
            _waiting[at] = DigestNotice(_digest);
        }
    }

    /// <summary>When the model next changes by itself (good news ends, the breath turns), for the host to sleep until instead of polling.</summary>
    public DateTimeOffset NextWake
    {
        get
        {
            Settle();
            var now = time.GetUtcNow();
            if (_phase is AwayPhase.Leaving or AwayPhase.Returning)
            {
                // The animation: the next step, or its end, whichever comes first.
                var next = _phaseAt + AnimStep * ((now - _phaseAt).Ticks / AnimStep.Ticks + 1);
                var end = _phaseAt + (_phase == AwayPhase.Leaving ? LeaveFor : ReturnFor);
                return next < end ? next : end;
            }
            if (_phase == AwayPhase.Gone)
            {
                // Nothing changes by itself while gone: the host sleeps to its own deadline until an event (a hover, a click, a card) wakes it.
                return now + LongestIdle;
            }
            var breath = _born + BreathStep * ((now - _born).Ticks / BreathStep.Ticks + 1);
            if (_current is { Kind: NoticeKind.GoodNews })
            {
                var ends = _shownAt + GoodNewsFor;
                breath = ends < breath ? ends : breath;
            }
            // The long quiet sleep ends here: the leaving animation starts then, so the host must be awake for it.
            if (_quietSince is { } since && _longSleep is { } sleep && since + sleep is var leaves && leaves < breath)
            {
                breath = leaves;
            }
            return breath;
        }
    }

    private static int Rank(NoticeKind kind) => kind switch
    {
        NoticeKind.Trouble => 0,
        NoticeKind.Ask => 1,
        _ => 2,
    };

    private void Advance()
    {
        // Good news is the only thing that ends by itself; an ask or a trouble waits for the person.
        if (_current is { Kind: NoticeKind.GoodNews } && time.GetUtcNow() - _shownAt >= GoodNewsFor)
        {
            _current = null;
            ShowNext();
        }
    }

    private void ShowNext()
    {
        if (_away)
        {
            // The bubble that stayed is over and the person is still away: what waited behind it is held for the digest, not popped. A digest that waited
            // too loses only its notice: _digest stays, and SetAway shows it on the return with what was held folded in.
            _held.AddRange(_waiting.Where(w => w.Kind != NoticeKind.Digest));
            _waiting.Clear();
            return;
        }
        if (_waiting.Count == 0)
        {
            return;
        }
        var next = _waiting[0];
        _waiting.RemoveAt(0);
        Show(next);
    }

    private void Show(BuddyNotice notice)
    {
        _current = notice;
        _shownAt = time.GetUtcNow();
    }
}
