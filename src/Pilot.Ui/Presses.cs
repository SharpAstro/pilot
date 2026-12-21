using System.Collections.Concurrent;
using System.Collections.Immutable;
using DIR.Lib;

namespace Pilot.Ui;

/// <summary>
/// The feedback of a button that asks the node something (the owner, 2026-10-29: "all buttons should always have a feedback in one
/// form or the other"). A press is <b>working</b> on the frame it is pressed (the button reads its working label, dimmed, with no
/// hit, so it takes no second press), then <b>taken</b> (the page says so at once, until a read shows the outcome or the mark
/// lapses) or <b>refused</b> (the node's words, kept beside the button). Everything is keyed by what the button is about (a card's
/// id, a PR's URL) and swapped whole with <see cref="ImmutableInterlocked"/>: the press's continuation and the render thread both
/// touch it, and the UI never waits (LayoutDrivenTests.NothingInTheUiWaits).
/// </summary>
/// <remarks>
/// A node-bound button is made through <see cref="Button"/>, which records its hit id in <see cref="Made"/>; a test arranges every
/// page and lists the node-bound buttons that are not in it (ButtonFeedbackTests).
/// </remarks>
internal sealed class Presses
{
    /// <summary>How long a taken mark stands without a read showing the outcome: the row cannot say "reviewing" for a review that never ran.</summary>
    public TimeSpan TakenFor { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long the button of a press that ended shows its done or refused mark before it returns to rest; separate from <see cref="TakenFor"/>, which pages read through <see cref="IsTaken"/>.</summary>
    public TimeSpan DoneFor { get; set; } = TimeSpan.FromSeconds(3);

    /// <summary>Asked for a redraw at the press and at the answer (the host's <c>RequestRedraw</c>, or the page's own Changed).</summary>
    public Action? Changed { get; set; }

    /// <summary>The one clock of the marks and of the lapse timers: a mark's time and the timer that redraws at its end read the same one, so the redraw never comes before the mark says the window ended (#1778).</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    // The lapse timers, by key: held so a timer nobody references is not collected before it fires.
    private ImmutableDictionary<string, ITimer> _lapses = ImmutableDictionary.Create<string, ITimer>(StringComparer.Ordinal);

    // The hit id of the press with the node now, by key.
    private ImmutableDictionary<string, string> _pending = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);
    private ImmutableDictionary<string, string> _refused = ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);
    // Timestamps of Time of the presses the node took.
    private ImmutableDictionary<string, long> _taken = ImmutableDictionary.Create<string, long>(StringComparer.Ordinal);

    // The taken presses that wait for the row to show a new state: the button pressed and the state the page read at the press.
    private ImmutableDictionary<string, TakenWait> _waits = ImmutableDictionary.Create<string, TakenWait>(StringComparer.Ordinal);

    private readonly record struct TakenWait(string Hit, string State);

    /// <summary>The hit id of the press of <paramref name="key"/> that the node took and that still waits for the row to change (within <see cref="TakenFor"/>), or null.</summary>
    public string? WaitingOf(string key) =>
        Volatile.Read(ref _waits).TryGetValue(key, out var w) && IsTaken(key) ? w.Hit : null;

    private ImmutableDictionary<string, PressMark> _marks = ImmutableDictionary.Create<string, PressMark>(StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<string, byte> MadeIds = new(StringComparer.Ordinal);

    /// <summary>Records a hit as made for the node by a control the helper cannot wrap (a Segmented bar's segments, a disabled button): the guard in the tests reads it.</summary>
    internal static void MarkMade(string hit) => MadeIds.TryAdd(hit, 0);

    /// <summary>The hit ids of every node-bound button made through <see cref="Button"/> so far, for the test that lists the ones that bypass it.</summary>
    internal static IReadOnlyCollection<string> Made => [.. MadeIds.Keys];

    /// <summary>
    /// Whether nothing here changes with time or the node's answer: no press is with the node, none is taken and none shows its done or refused mark
    /// (each of those lapses on a timer). A chrome part drawn from presses is kept between frames only while this holds (PIL1443).
    /// </summary>
    public bool Quiet => Volatile.Read(ref _pending).IsEmpty && Volatile.Read(ref _taken).IsEmpty && Volatile.Read(ref _marks).IsEmpty;

    /// <summary>The refusals as a value that is the same for as long as they are (the dictionary is swapped whole), for a kept part's key.</summary>
    public object RefusedState => Volatile.Read(ref _refused);

    /// <summary>Whether any press, of any key, is with the node now: a page's "working" line.</summary>
    public bool AnyPending => !Volatile.Read(ref _pending).IsEmpty;

    /// <summary>Whether any press whose key starts with <paramref name="prefix"/> is with the node now.</summary>
    public bool AnyPendingWith(string prefix) => Volatile.Read(ref _pending).Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>The hit id of the button of <paramref name="key"/> whose press is with the node now, or null.</summary>
    public string? PendingOf(string key) => Volatile.Read(ref _pending).GetValueOrDefault(key);

    /// <summary>What the node said when it refused the last press of <paramref name="key"/>, in its words; null when it did not.</summary>
    public string? RefusedOf(string key) => Volatile.Read(ref _refused).GetValueOrDefault(key);

    /// <summary>Whether the node took a press of <paramref name="key"/> and no read has shown the outcome yet; lapses after <see cref="TakenFor"/>.</summary>
    public bool IsTaken(string key)
    {
        if (!Volatile.Read(ref _taken).TryGetValue(key, out var at))
        {
            return false;
        }
        if (Time.GetElapsedTime(at) < TakenFor)
        {
            return true;
        }
        ImmutableInterlocked.TryRemove(ref _taken, key, out _);
        return false;
    }

    /// <summary>Marks the press of <paramref name="hit"/> as with the node (null clears it), for a host that runs the press itself.</summary>
    public void NotePending(string key, string? hit) =>
        ImmutableInterlocked.Update(ref _pending, d => hit is null ? d.Remove(key) : d.SetItem(key, hit));

    /// <summary>Keeps the node's words beside the button of <paramref name="key"/>; null clears them.</summary>
    public void NoteRefused(string key, string? why) =>
        ImmutableInterlocked.Update(ref _refused, d => why is null ? d.Remove(key) : d.SetItem(key, why));

    /// <summary>Drops the refusals of every key that starts with <paramref name="prefix"/>: a new press on one control of a group clears what any of them said.</summary>
    public void ClearRefusedWith(string prefix) =>
        ImmutableInterlocked.Update(ref _refused, d => d.RemoveRange(d.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal))));

    /// <summary>The first refusal of a key that starts with <paramref name="prefix"/>, or null when none has one.</summary>
    public string? RefusedWith(string prefix) =>
        Volatile.Read(ref _refused).FirstOrDefault(r => r.Key.StartsWith(prefix, StringComparison.Ordinal)).Value;

    /// <summary>Marks the press of <paramref name="key"/> as taken now.</summary>
    public void NoteTaken(string key) =>
        ImmutableInterlocked.AddOrUpdate(ref _taken, key, Time.GetTimestamp(), (_, _) => Time.GetTimestamp());

    /// <summary>Drops the taken mark of <paramref name="key"/>: a read showed the outcome, which takes over.</summary>
    public void ClearTaken(string key)
    {
        ImmutableInterlocked.TryRemove(ref _taken, key, out _);
        ImmutableInterlocked.TryRemove(ref _waits, key, out _);
    }

    /// <summary>
    /// Presses the button <paramref name="hit"/> of <paramref name="key"/>: working now (a redraw is asked), then <paramref name="ask"/>
    /// runs; null is taken (the mark is set), text is a refusal in the node's words, and so is a thrown
    /// <see cref="HttpRequestException"/>, <see cref="IOException"/>, <see cref="InvalidOperationException"/> or
    /// <see cref="System.Text.Json.JsonException"/>, in its message. A press while one is with the node does nothing.
    /// Returns the refusal, or null when it was taken (or ignored).
    /// </summary>
    public async Task<string?> PressAsync(string key, string hit, Func<CancellationToken, Task<string?>> ask, CancellationToken ct = default, Func<string, string>? say = null, string? stateAtPress = null)
    {
        if (!ImmutableInterlocked.TryAdd(ref _pending, key, hit))
        {
            return null;
        }
        // Accepted: a press on another button of the row drops the first one's wait (the shared _pending dims the whole row meanwhile anyway).
        ImmutableInterlocked.TryRemove(ref _waits, key, out _);
        NoteRefused(key, null);
        ImmutableInterlocked.TryRemove(ref _marks, key, out _);
        // Said on the button at once: a press with nothing to show for it reads as a press that missed.
        Changed?.Invoke();
        string? refused = null;
        try
        {
            try
            {
                refused = await ask(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
            {
                refused = ex.Message;
            }
            // The outcome is recorded before the press stops being pending: a draw (or a reader of IsTaken) between the two saw
            // neither, so a switch read its old state for a frame (AutopilotSwitchTests failed on CI so, #842's queue run).
            if (refused is null)
            {
                if (stateAtPress is not null)
                {
                    ImmutableInterlocked.AddOrUpdate(ref _waits, key, new TakenWait(hit, stateAtPress), (_, _) => new TakenWait(hit, stateAtPress));
                }
                NoteTaken(key);
            }
            else
            {
                refused = say is null ? refused : say(refused);
                NoteRefused(key, refused);
            }
            ImmutableInterlocked.AddOrUpdate(ref _marks, key, new PressMark(hit, refused is not null, Time.GetTimestamp()), (_, _) =>
                new PressMark(hit, refused is not null, Time.GetTimestamp()));
        }
        finally
        {
            ImmutableInterlocked.TryRemove(ref _pending, key, out _);
        }
        var changed = Changed;
        if (changed is not null && DoneFor > TimeSpan.Zero && Volatile.Read(ref _marks).TryGetValue(key, out var mark))
        {
            // The button returns to rest without a click: one more redraw when the window lapses. Nothing waits on a thread.
            // Armed before the outcome redraw, so whoever waits on that redraw (a page test's gate) finds the lapse timer in place.
            ArmLapse(key, mark, 0);
        }
        if (changed is not null && refused is null && stateAtPress is not null && TakenFor > TimeSpan.Zero)
        {
            ArmTakenLapse(key);
        }
        changed?.Invoke();
        return refused;
    }

    // The wait's label depends on TakenFor ending, so one more redraw comes then: a lost read cannot leave the working words up until something else draws.
    // As ArmLapse: a timer that fires before IsTaken says the window ended (the timer queue ticks coarsely, #1778) waits out the rest and redraws then;
    // a newer press (a new taken mark) or a read that cleared the wait ends the chain, and the hops are capped so it ends with its owner.
    private void ArmTakenLapse(string key)
    {
        if (Volatile.Read(ref _taken).TryGetValue(key, out var at))
        {
            ArmTakenLapse(key, at, 0);
        }
    }

    private void ArmTakenLapse(string key, long at, int hop)
    {
        var lapseKey = key + "#taken";
        var rest = TakenFor - Time.GetElapsedTime(at);
        if (rest < TimeSpan.Zero)
        {
            rest = TimeSpan.Zero;
        }
        // Rounded up to whole milliseconds: a sub-millisecond delay is 0 and would fire at once, again and again.
        rest = TimeSpan.FromMilliseconds(Math.Ceiling(rest.TotalMilliseconds));
        var self = new System.Runtime.CompilerServices.StrongBox<ITimer>();
        var timer = Time.CreateTimer(_ =>
        {
            var mine = self.Value;
            ImmutableInterlocked.Update(ref _lapses, d => d.TryGetValue(lapseKey, out var held) && ReferenceEquals(held, mine) ? d.Remove(lapseKey) : d);
            mine?.Dispose();
            if (!Volatile.Read(ref _taken).TryGetValue(key, out var now) || now != at || !Volatile.Read(ref _waits).ContainsKey(key))
            {
                return;
            }
            if (hop < MaxLapseHops && Time.GetElapsedTime(at) < TakenFor)
            {
                ArmTakenLapse(key, at, hop + 1);
                return;
            }
            Changed?.Invoke();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        self.Value = timer;
        ImmutableInterlocked.AddOrUpdate(ref _lapses, lapseKey, timer, (_, old) =>
        {
            old.Dispose();
            return timer;
        });
        timer.Change(rest, Timeout.InfiniteTimeSpan);
    }

    // A timer that fires before MarkOf says the window ended (the timer queue ticks coarsely against the timestamp, #1778) waits out the rest
    // and redraws then; a newer press or a read that dropped the mark ends the chain, and the hops are capped so it ends with its owner.
    private const int MaxLapseHops = 5;

    private void ArmLapse(string key, PressMark mark, int hop)
    {
        var rest = DoneFor - Time.GetElapsedTime(mark.At);
        if (rest < TimeSpan.Zero)
        {
            rest = TimeSpan.Zero;
        }
        // Rounded up to whole milliseconds: a sub-millisecond delay is 0 and would fire at once, again and again.
        rest = TimeSpan.FromMilliseconds(Math.Ceiling(rest.TotalMilliseconds));
        var self = new System.Runtime.CompilerServices.StrongBox<ITimer>();
        var timer = Time.CreateTimer(_ =>
        {
            // Only this timer leaves the table: a newer press of the key may have armed its own since.
            var mine = self.Value;
            ImmutableInterlocked.Update(ref _lapses, d => d.TryGetValue(key, out var held) && ReferenceEquals(held, mine) ? d.Remove(key) : d);
            mine?.Dispose();
            if (!Volatile.Read(ref _marks).TryGetValue(key, out var now) || now != mark)
            {
                return;
            }
            if (hop < MaxLapseHops && Time.GetElapsedTime(mark.At) < DoneFor)
            {
                ArmLapse(key, mark, hop + 1);
                return;
            }
            Changed?.Invoke();
        }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        self.Value = timer;
        ImmutableInterlocked.AddOrUpdate(ref _lapses, key, timer, (_, old) =>
        {
            old.Dispose();
            return timer;
        });
        timer.Change(rest, Timeout.InfiniteTimeSpan);
    }

    /// <summary>The brief outcome mark of a press: which button was pressed, whether the node refused it, and when it ended.</summary>
    public readonly record struct PressMark(string Hit, bool Refused, long At);

    /// <summary>The outcome mark of the last press of <paramref name="key"/> while it is within <see cref="DoneFor"/>, else null.</summary>
    public PressMark? MarkOf(string key)
    {
        if (!Volatile.Read(ref _marks).TryGetValue(key, out var mark))
        {
            return null;
        }
        if (Time.GetElapsedTime(mark.At) < DoneFor)
        {
            return mark;
        }
        ImmutableInterlocked.TryRemove(ref _marks, key, out _);
        return null;
    }

    /// <summary>The done or refused word of <paramref name="key"/> as a dimmed line, for a page whose button goes away after the press; null outside the window.</summary>
    public Layout.Node? DoneLine(string key, float size) =>
        MarkOf(key) is { } mark && PendingOf(key) is null
            ? Layout.Builder.Text(mark.Refused ? RefusedWord : DoneWord, size, Palette.Current.Dim).Selectable().RowH(18f)
            : null;

    private const string DoneWord = "done";
    private const string RefusedWord = "refused";

    private static Layout.Node Mark(bool refused) =>
        Layout.Builder.Text(refused ? RefusedWord : DoneWord, 12f, Palette.Current.Dim, TextAlign.Center).Pad(10f, 4f).WAuto().Bg(Palette.Current.MenuBg);

    /// <summary>
    /// A node-bound button: <paramref name="idle"/> (made with <paramref name="hit"/>) while nothing of <paramref name="key"/> is with the
    /// node, else <paramref name="working"/>, told whether this is the button pressed: the same button dimmed, with no hit.
    /// <paramref name="doneMark"/> false is for a switch or a setting's choice, whose new state is itself the outcome: once the node
    /// took the press the button shows it at once, not "done" in its place (the owner, 2026-11-07); a refusal is still marked.
    /// </summary>
    public Layout.Node Button(string key, string hit, Func<Layout.Node> idle, Func<bool, Layout.Node> working, bool doneMark = true)
    {
        MadeIds.TryAdd(hit, 0);
        if (PendingOf(key) is { } pressed)
        {
            return working(pressed == hit);
        }
        return MarkOf(key) is { } mark && mark.Hit == hit && (doneMark || mark.Refused) ? Mark(mark.Refused) : idle();
    }

    /// <summary>
    /// A node-bound button whose outcome is a new state of its row (put into maintenance, connect, forget): the press must have been made with
    /// <c>stateAtPress</c> (what the page read then). Once the node took it, the button keeps its working words (dimmed, no hit, never the done
    /// mark) while <paramref name="stateNow"/> still equals that state; once it differs the taken mark is cleared and the idle button shows the
    /// new state. The wait is capped by <see cref="TakenFor"/>, after which the button is idle again so a lost read cannot leave it dead.
    /// A refusal is still marked refused.
    /// </summary>
    public Layout.Node WaitingButton(string key, string hit, Func<Layout.Node> idle, Func<bool, Layout.Node> working, string stateNow)
    {
        MadeIds.TryAdd(hit, 0);
        if (PendingOf(key) is { } pressed)
        {
            return working(pressed == hit);
        }
        if (Volatile.Read(ref _waits).TryGetValue(key, out var wait) && wait.Hit == hit)
        {
            if (IsTaken(key) && wait.State == stateNow)
            {
                return working(true);
            }
            ClearTaken(key);
        }
        return MarkOf(key) is { } mark && mark.Hit == hit && mark.Refused ? Mark(true) : idle();
    }

    /// <summary>
    /// Drops the taken wait of <paramref name="key"/> unless its button is one of <paramref name="drawn"/> (the hits just built for it, none when the
    /// row or band is gone). A wait whose button vanished with its outcome would otherwise sit until <see cref="TakenFor"/> and capture the next,
    /// unrelated button that has the same hit and state (a new reboot request after a cancelled one). A press with the node now is left alone.
    /// </summary>
    public void KeepWaitFor(string key, params string[] drawn)
    {
        if (PendingOf(key) is null && Volatile.Read(ref _waits).TryGetValue(key, out var wait) && Array.IndexOf(drawn, wait.Hit) < 0)
        {
            ClearTaken(key);
        }
    }

    /// <summary>
    /// As <see cref="Button"/>, for a press that another page's <see cref="Presses"/> runs (a row's Merge asks through its card): the
    /// working state is read from <paramref name="pendingOf"/>, the hit id of the press with the node now or null.
    /// </summary>
    public static Layout.Node ButtonOf(string hit, Func<string?> pendingOf, Func<Layout.Node> idle, Func<bool, Layout.Node> working, Func<PressMark?>? markOf = null)
    {
        MadeIds.TryAdd(hit, 0);
        if (pendingOf() is { } pressed)
        {
            return working(pressed == hit || pressed.Length > 0);
        }
        return markOf?.Invoke() is { } mark && mark.Hit == hit ? Mark(mark.Refused) : idle();
    }

    /// <summary>The refusal of <paramref name="key"/> as a wrapped line in <paramref name="color"/>, or null while a press is with the node or when nothing was refused.</summary>
    public Layout.Node? RefusalLine(string key, float size, RGBAColor32 color, int maxLines, int lineChars = 0) =>
        PendingOf(key) is null && RefusedOf(key) is { } why ? WrappedProse.Paragraphs(why, size, color, maxLines, lineChars) : null;
}
