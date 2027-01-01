using System.Collections.Immutable;
using DIR.Lib;
using Pilot.Contracts;
using static Pilot.Ui.TranscriptEntryView;

namespace Pilot.Ui;

/// <summary>
/// The Chat page: the conversation with the node's watchtower as one chat, read from the node's chat feed (<see cref="Load"/>,
/// which spans every watchtower there has been) and followed live while the page is open, pinned to its end until scrolled up
/// (<see cref="ScrollAnchor.Bottom"/>), reading only what came after what it has. The person's messages and the replies (in
/// Markdown) are the body; each tool call is one folded line, as on the Sessions page, a divider says where a fresh
/// watchtower began, a working… line says it is at work, what was said and not yet taken waits dimmed, and a question it asked
/// has its choices as buttons, a click on one saying it. A box at the foot sends through <see cref="OnSend"/>
/// (the node's tell): Enter sends, Shift+Enter starts a new line. A refusal is said in the chat itself.
/// </summary>
internal sealed partial class ChatView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    /// <summary>How often an open page asks for what came after.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    /// <summary>How many notices (a choice that did not go, a refused restart) the chat keeps showing.</summary>
    internal const int NoticesKept = 3;

    private const float Gutter = 16f;

    // The status line under the box (how fast the watchtower answers): its text and the row it takes.
    private const float StatusSize = 11f;
    private const float StatusHeight = 16f;

    // The question's card and the feed share the page's height by these weights, the card taking its content up to its share
    // and never under AskMinHeight, so a long question with many choices on a short window cannot squeeze the feed to nothing
    // or push the box off the page: past its share the question's text scrolls on its own, the choices under it always in view.
    private const float AskWeight = 35f;
    private const float FeedWeight = 65f;
    private const float AskPadY = 6f;

    // The choices under the question's text, and the least the text keeps: a header and a line. The card's floor holds those
    // and two rows of choices, so a short window never draws a row of pills past the card.
    private const float ChoiceHeight = 24f;
    private const float ChoiceGap = 8f;
    private const float ChoiceLineGap = 4f;
    private const float AskTextMinHeight = 40f;
    private const float AskMinHeight = 2 * AskPadY + AskTextMinHeight + ChoiceGap + 2 * ChoiceHeight + ChoiceLineGap;

    private static RGBAColor32 PageBg => TranscriptPane.Ground;
    private static RGBAColor32 FootBg => Palette.Current.RowAltBg;
    private static RGBAColor32 Marked => Palette.Current.Marked;

    // What the follow has read, as one immutable record swapped whole: the follow appends on the pool, the render thread
    // reads the record it finds, and neither ever waits on the other.
    // Ids is the stable id (TranscriptEntry.Id) of each held entry and the feed index it was read at, kept beside Entries in the
    // same record so the two always agree: the follow keys on the id, since a feed index shifts when the feed gains a divider.
    // Epoch names the feed's indexing the entries were read under: a token swapped for a new one whenever the held list's indices
    // may all have moved (a reread, another node's feed). The render thread's row caches are keyed by feed index, so it forgets
    // them when the Epoch of the list it is about to draw is not the one it last drew. It travels with the list it belongs to, so
    // a render that still holds the old list neither takes the signal away from the next render nor draws new rows from old caches.
    private sealed record Held(ImmutableList<TranscriptEntry> Entries, ImmutableDictionary<string, int> Ids, int Total, string? Problem, bool Working, string? Question, string[] Choices, string[] Queued, string?[] QueuedIds, string? Partial, string? Doing, string[] QueuedBehind, ChatTiming[] Timings, ChatAsk[] Asks, object Epoch)
    {
        public static readonly Held Empty = Fresh();

        // An empty list under an epoch of its own.
        public static Held Fresh() => new([], ImmutableDictionary<string, int>.Empty, 0, null, false, null, [], [], [], null, null, [], [], [], new object());

        /// <summary>Whether a page of the feed has been read into it: until then the chat says it is loading, not that nothing was said.</summary>
        public bool Read { get; init; }

        /// <summary>The feed's own account of what is going on, in plain words (a design's "drafting", "held until 22:00 UTC"); null where the feed has none.</summary>
        public string? Status { get; init; }

        /// <summary>The node's page says a stop of the running turn is written and the turn still runs (#1848).</summary>
        public bool Stopping { get; init; }

        /// <summary>Who stopped the last turn, as the node's page says; null while no stop is shown.</summary>
        public ChatStopped? Stopped { get; init; }

        /// <summary>The ids of the tool calls the node says run now (<see cref="ChatPage.Running"/>); null when it says nothing (idle, an older node, not a stream watchtower).</summary>
        public string[]? Running { get; init; }

        /// <summary>The standing jobs the node's page says stand (<see cref="ChatPage.Schedules"/>), swapped whole with each page.</summary>
        public ChatSchedule[] Schedules { get; init; } = [];

        /// <summary>The always-allow rules the node's page lists (PIL1857); empty with none.</summary>
        public ChatAllowRule[] Allowed { get; init; } = [];

        /// <summary>Where the node says the rules are kept; null from an older node.</summary>
        public string? AllowedKeptIn { get; init; }

        /// <summary>How the last asks ended, as the node's page gives them.</summary>
        public ChatAnswer[] Answered { get; init; } = [];

        /// <summary>How the watchtower stands while it does not run (<see cref="ChatPage.WatchtowerDown"/>, #2301); null while it runs and from an older node.</summary>
        public WatchtowerDown? Down { get; init; }

        /// <summary>The current watchtower's session row, the meter's source (PIL1859); null with none and from an older node.</summary>
        public SessionRow? Row { get; init; }

        /// <summary>The pair the node starts and resumes the watchtower on, the switch's chosen segments; null where the node says none.</summary>
        public string? Setting { get; init; }

        /// <summary>The pairs the switch offers, as the node gave them.</summary>
        public string[]? Pairs { get; init; }

        /// <summary>Why the running watchtower is not on <see cref="Setting"/> yet, in the node's words; null when it is.</summary>
        public string? SwitchWaits { get; init; }

        /// <summary>The share of the window, in percent, at which the idle watchtower is compacted.</summary>
        public double? CompactShare { get; init; }

        /// <summary>The minutes idle and the context, in tokens, past which it is compacted under that share too.</summary>
        public int? CompactIdleMinutes { get; init; }
        public long? CompactAbove { get; init; }
    }

    /// <summary>A picture pasted into the box, sent with the next message (PIL1151): its file name and bytes.</summary>
    internal sealed record ChatPicture(string Name, byte[] Bytes);

    private Held _held = Held.Empty;
    private CancellationTokenSource? _following;

    // Completed to wake the follow's pause at once: a fresh one is swapped in at each look, so a wake during a read is not lost.
    private TaskCompletionSource _nudge = NewNudge();

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive, Anchor = ScrollAnchor.Bottom };
    /// <summary>The legs the window knows (<see cref="PilotChrome{TSurface}.Legs"/>): a leg's name in the chat says what the leg is for, its state and its flight.</summary>
    public LegBook Legs
    {
        get;
        set
        {
            field = value;
            _entries.Legs = value;
        }
    } = LegBook.Empty;

    private readonly TranscriptEntryView _entries = new() { PromptLabel = "you", AssistantLabel = "watchtower", AssistantLines = int.MaxValue, Gallery = new() };
    // The Held.Epoch _entries' index-keyed caches were last built under: a render clears them first when the list it draws has another.
    private object _rowsEpoch = Held.Empty.Epoch;
    private readonly ChatComposer _composer = new();

    // The question card's own scroll, fresh for each question so a new one starts at its top.
    // What the render reads of the held entries on every frame, kept for the list it was made from and carried on as entries are appended,
    // so a frame with nothing new asks nothing of the whole transcript (PIL907): the entries as the chat shows them (a thinking entry left
    // out, a card's quote folded in; each one the same record frame after frame, so its row is the same node), the ids and words the
    // outbox is matched against, and where the person and the watchtower last spoke. Read and changed on the render thread only.
    private sealed class Shown
    {
        public required object Epoch;
        public int Count;
        public readonly List<TranscriptEntry> Quoted = [];
        // The runs of identical errors folded into one entry, by that entry's feed index (the run's newest).
        public readonly Dictionary<int, ErrorRun> Runs = [];
        // The standing runs folded into a line, by the index of the run's first entry, and the index of the run the entries now being added belong to.
        public readonly Dictionary<int, JobRun> Jobs = [];
        public int OpenJob = -1;
        // The entries folded under a standing run's line (its calls and what they gave back), each by its index, with the index of that line: shown once the line is opened.
        public readonly Dictionary<int, int> FoldedJobEntries = [];
        public readonly HashSet<string> SendIds = new(StringComparer.Ordinal);
        public readonly List<string> UnnamedUserTexts = [];
        public TranscriptEntry? LastAssistant;
        public int LastAssistantAt = -1;
        public int LastPersonAt = -1;
    }

    private Shown? _shown;

    // The held entries' derived view: the one kept when the epoch is the same (the held indices have not moved, so the list only grew)
    // and brought up to the entries appended since, else made anew.
    private Shown ShownOf(Held held)
    {
        var shown = _shown;
        if (shown is null || !ReferenceEquals(shown.Epoch, held.Epoch) || shown.Count > held.Entries.Count)
        {
            shown = _shown = new Shown { Epoch = held.Epoch };
        }
        for (var i = shown.Count; i < held.Entries.Count; i++)
        {
            var entry = held.Entries[i];
            if (entry.Job is null && entry.Kind is TranscriptKind.User or TranscriptKind.Divider)
            {
                // Somebody else's prompt, or a fresh watchtower: the run before it is over, whether it replied or not.
                shown.OpenJob = -1;
            }
            if (entry.Quiet == true)
            {
                // A quiet reply shows nothing; the run's line says it.
                if (shown.Jobs.TryGetValue(shown.OpenJob, out var quiet) && quiet.Job == entry.Job)
                {
                    shown.Jobs[shown.OpenJob] = quiet with { Quiet = true };
                }
                continue;
            }
            if (entry.Job is { } job)
            {
                // A standing run (#1858): its message becomes one dim line; its tool calls and their results fold under that line until it is opened; a
                // reply with words is an ordinary reply after the line.
                if (entry is { Kind: TranscriptKind.User, Note: true })
                {
                    shown.OpenJob = entry.Index;
                    shown.Jobs[entry.Index] = new JobRun(job, 0, false, false, entry.At);
                    shown.Quoted.Add(entry);
                    continue;
                }
                if (shown.Jobs.TryGetValue(shown.OpenJob, out var open) && open.Job == job)
                {
                    if (entry.Kind == TranscriptKind.ToolUse)
                    {
                        shown.Jobs[shown.OpenJob] = open with { Calls = open.Calls + 1 };
                    }
                    if (entry.Kind is TranscriptKind.ToolUse or TranscriptKind.ToolResult || entry is { Kind: TranscriptKind.Error, ToolUseId: not null })
                    {
                        shown.FoldedJobEntries[entry.Index] = shown.OpenJob;
                        shown.Quoted.Add(entry);
                        continue;
                    }
                    if (entry.Kind == TranscriptKind.Assistant && entry.Text.Trim().Length == 0)
                    {
                        continue;
                    }
                    if (entry.Kind == TranscriptKind.Assistant)
                    {
                        shown.Jobs[shown.OpenJob] = open with { Reported = true };
                    }
                }
            }
            if (entry is { Kind: TranscriptKind.Error, ToolUseId: null } && shown.Quoted.Count > 0
                && shown.Quoted[^1] is { Kind: TranscriptKind.Error, ToolUseId: null } previous && previous.Text == entry.Text)
            {
                // The same error again right after it: one entry for the run, the newest (so its row is rebuilt, and it stamps the last time).
                shown.Runs.Remove(previous.Index, out var run);
                shown.Runs[entry.Index] = new ErrorRun((run?.Count ?? 1) + 1, run?.First ?? previous.At);
                shown.Quoted[^1] = entry;
            }
            else if (entry.Kind != TranscriptKind.Thinking)
            {
                shown.Quoted.Add(AsQuoted(entry));
            }
            if (entry.Kind == TranscriptKind.Assistant)
            {
                shown.LastAssistant = entry;
                shown.LastAssistantAt = i;
            }
            if (entry is { Kind: TranscriptKind.User, From: null, Note: false })
            {
                shown.LastPersonAt = i;
            }
            if (entry.Kind == TranscriptKind.User)
            {
                if (entry.SendId is { } sendId)
                {
                    shown.SendIds.Add(sendId);
                }
                else
                {
                    shown.UnnamedUserTexts.Add(entry.Text);
                }
            }
        }
        shown.Count = held.Entries.Count;
        return shown;
    }

    private ListScrollController _askScroll = NewAskScroll();
    private string? _askedKey;

    // A choice that did not go or a restart that was refused, said in the chat in red until the next one goes (a typed message
    // that did not go stays in the outbox as a failed line). Swapped whole from the pool.
    private ImmutableList<string> _notices = [];

    /// <summary>The chat's node-bound buttons and sends: working at once, no second press, a refusal said in the chat (<see cref="Presses"/>).</summary>
    internal Presses Presses { get; } = new();

    // What the person sent that the feed may not show yet, in the order it was sent: queued behind the ones before it, sending while
    // the node has it, then kept (sent) until the feed carries it. Each entry holds the send it was made for, resolved at Enter, so
    // a later switch of node or quote does not redirect it. One drain delivers them one after another.
    private ImmutableList<Out> _outbox = [];
    private int _draining;

    private enum OutState { Queued, Sending, Sent, Failed }

    private sealed record Out(Guid Id, string Text, Func<string, Task<string?>> Send, string Key, string Hit, OutState State, TaskCompletionSource Done, Quoted? About = null, string? Reason = null, string? Where = null, ChatPicture? Picture = null)
    {
        // The id this send goes to the node with (its request id), which the feed's entry and queued line for it carry back.
        public string SendId => Id.ToString("N");
    }

    private static TaskCompletionSource NewNudge() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static ListScrollController NewAskScroll() => new() { Mode = ScrollBarMode.None };

    /// <summary>
    /// Reads the chat feed after an entry (its last entries, for -1): the node's chat route. Null leaves the page empty and
    /// read-only, as a snapshot file's is.
    /// </summary>
    public Func<int, CancellationToken, Task<ChatPage>>? Load { get; set; }

    /// <summary>
    /// Says a message to the watchtower: null when the node took it, else what it said in refusing it. Null leaves the page
    /// without its box and its buttons, as a snapshot file's is.
    /// </summary>
    public Func<string, Task<string?>>? OnSend { get; set; }

    /// <summary>
    /// Says words about a card to the watchtower (the node's <c>tell card/id</c>), given the card, its node (null: this window's)
    /// and the words: null when the node took it, else what it said in refusing it. Null sends a message about a card as a plain one.
    /// </summary>
    public Func<CardRow, NodeMark?, string, Task<string?>>? OnSendAboutCard { get; set; }

    /// <summary>
    /// Reads another node's chat feed, given that node: its client's chat route. Null leaves another node's chat unread
    /// (<see cref="SwitchTo"/> then shows a problem rather than this node's feed).
    /// </summary>
    public Func<NodeMark, int, CancellationToken, Task<ChatPage>>? LoadOn { get; set; }

    /// <summary>Says a message to another node's watchtower, given that node: null when it took it, else what it said in refusing it.</summary>
    public Func<NodeMark, string, Task<string?>>? OnSendOn { get; set; }

    /// <summary>
    /// Cancels the turn the watchtower is on so the queued message with the given send id is answered next (the node's <c>chat-now</c>):
    /// null when the node did it, else what it said in refusing it. Null leaves a queued line without its Answer now.
    /// </summary>
    public Func<string, Task<string?>>? OnAnswerNow { get; set; }

    /// <summary>Cancels the turn another node's watchtower is on for a queued message, given that node and the send id; as <see cref="OnAnswerNow"/>.</summary>
    public Func<NodeMark, string, Task<string?>>? OnAnswerNowOn { get; set; }

    /// <summary>How long a queued line has to wait before its Answer now pill shows (PIL1010): a line the watchtower takes at once never flashes one.</summary>
    public static readonly TimeSpan AnswerNowDelay = TimeSpan.FromSeconds(3);

    /// <summary>The clock the Answer now delay is judged by, and the timer that redraws when it ends: the system's, a fake in a test. The page reads no other clock for it.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    // When the page first saw each queued send id; an id that left the queue is dropped. Read and written on the draw only.
    private readonly Dictionary<string, DateTimeOffset> _firstSeen = new(StringComparer.Ordinal);
    private ITimer? _pillTimer;
    private DateTimeOffset _pillTimerDue;
    private volatile bool _pillTimerFired; // set off the draw thread: a fired timer counts as gone, so an early fire re-arms

    // Raises Changed once, when the pill of the first waiting line comes due: a timer of the Time provider, never a sleep or a poll.
    private void RedrawAt(DateTimeOffset due, DateTimeOffset now)
    {
        if (_pillTimer is not null && !_pillTimerFired && _pillTimerDue == due)
        {
            return;
        }
        _pillTimer?.Dispose();
        _pillTimerDue = due;
        _pillTimerFired = false;
        _pillTimer = Time.CreateTimer(_ => { _pillTimerFired = true; Changed?.Invoke(); }, null, due - now, Timeout.InfiniteTimeSpan);
    }

    // The node the conversation is with; null is this window's own. Swapped whole.
    private NodeMark? _node;

    /// <summary>The node whose watchtower the page talks to; null when it is this window's own node's.</summary>
    public NodeMark? Node => Volatile.Read(ref _node);

    /// <summary>
    /// Points the page at <paramref name="node"/>'s watchtower (null, or this window's own: this node's): what is held, the
    /// notices and a quoted card are dropped, and an open page reads that node's feed from its start.
    /// </summary>
    public void SwitchTo(NodeMark? node)
    {
        node = node is { Here: false } ? node : null;
        if (Volatile.Read(ref _node)?.Where == node?.Where)
        {
            return;
        }
        var open = _following is not null;
        Close();
        Volatile.Write(ref _node, node);
        // Another feed, another indexing: a fresh epoch, so no cache built for the old node's indices is drawn from.
        Volatile.Write(ref _held, Held.Fresh());
        Volatile.Write(ref _notices, []);
        // What was sent for the old node stays in the outbox and is delivered to it; its page draws only its own entries, so a
        // failed line is back with Retry and Edit when the person returns. Only what is done with (sent) goes.
        RemoveFromOutbox(m => m.State == OutState.Sent);
        Volatile.Write(ref _about, null);
        _confirmRestart = false;
        Presses.NoteRefused(StartKey, null);
        if (open)
        {
            Open();
        }
        Changed?.Invoke();
    }

    /// <summary>The name of the node whose watchtower the page talks to: the chosen node's, else this window's own (its mark, else its machine).</summary>
    internal string WatchtowerOwner => Node?.Name ?? Nodes?.Choices.FirstOrDefault(c => c.Here)?.Name ?? Environment.MachineName;

    /// <summary>The page's name: the fleet chat, held by this node's watchtower, else the chosen node's watchtower.</summary>
    internal string Title => Node is { } on ? $"Watchtower · {on.Name}" : "Fleet chat";

    /// <summary>Whether another node's chat can be read from here; null asks <see cref="LoadOn"/>. A node that cannot says so on its pill.</summary>
    public Func<NodeMark, bool>? CanRead { get; set; }

    /// <summary>Whether <paramref name="node"/>'s chat can be shown here: this node's always, another's as <see cref="CanRead"/> says.</summary>
    public bool Readable(NodeMark node) => node.Here || (CanRead?.Invoke(node) ?? LoadOn is not null);

    // The chat page's own cursor and list id for its node bar, so the bar never takes the page's arrow keys (every segment has its own hit).
    private readonly ListCursor _nodeCursor = new();
    internal const string NodeBarListId = "chat:nodes";

    // The top bar's node bar on this page (PIL1728): the header's one joined accent bar (NodeFilter.Bar), a single choice of watchtower,
    // the current one chosen; none while there is one node. A down node or one whose chat cannot be read is told in words ("last heard
    // 11:00", "chat not readable"), not by dim ink: DIR.Lib's Segmented has no per-segment ink yet, so dimming those segments waits on
    // SharpAstro/DIR.Lib#385.
    internal List<Layout.Node> NodeBar()
    {
        var bar = new List<Layout.Node>();
        if (Nodes is not { Choices.Count: > 1 } nodes)
        {
            return bar;
        }
        var current = Node?.Where;
        var options = new List<Layout.ButtonGroupOption<string>>();
        var byKey = new Dictionary<string, NodeMark>(StringComparer.Ordinal);
        string? chosen = null;
        foreach (var choice in nodes.Choices)
        {
            if (choice.Here ? current is null : choice.Where == current)
            {
                chosen = choice.Key;
            }
            var down = nodes.Down.TryGetValue(choice.Key, out var since);
            var label = NodeFilter.Label(choice, since, down);
            if (!Readable(choice))
            {
                label += " · chat not readable";
            }
            byKey[choice.Key] = choice;
            options.Add(new(choice.Key, label) { Hit = new HitResult.ButtonHit($"chat:node:{choice.Key}") });
        }
        IReadOnlySet<string> lit = chosen is null ? new HashSet<string>() : new HashSet<string>(StringComparer.Ordinal) { chosen };
        bar.Add(NodeFilter.Bar(options, lit, (key, _) => SwitchTo(byKey[key]), _nodeCursor, NodeBarListId, Night?.Palette));
        return bar;
    }

    // What the page reads and sends through now: this node's, or the chosen node's.
    private Func<int, CancellationToken, Task<ChatPage>>? CurrentLoad() => Node is { } node
        ? (after, ct) => LoadOn is { } on ? on(node, after, ct) : throw new InvalidOperationException($"{node.Name}'s chat cannot be read from here")
        : Load;

    private Func<string, Task<string?>>? CurrentSend() => Node is { } node
        ? (OnSendOn is { } on ? text => on(node, text) : null)
        : OnSend;

    // The picture-taking send of what the box sends to now (this node's, or the chosen node's); null when that watchtower has none.
    private Func<string, (string Name, byte[] Bytes)?, Task<string?>>? CurrentPictureSend() => Node is { } node
        ? (OnSendOnWithPicture is { } on ? (text, picture) => on(node, text, picture) : null)
        : OnSendWithPicture;

    // The picture send of the target a message would go to now, with the quote resolved as SendAsync resolves it, and that target's name.
    private (Func<string, (string Name, byte[] Bytes)?, Task<string?>>? Send, string Target) ResolvePictureTarget()
    {
        if (Volatile.Read(ref _about) is { } quoted && OnSendAboutCard is not null)
        {
            if (quoted.Node is { Here: false } other && Node?.Where != other.Where && CurrentSend() is not null)
            {
                // The words name the card and its node, as the plain send's do.
                var toShown = CurrentPictureSend();
                var named = quoted.Card;
                return (toShown is null ? null : (text, picture) => toShown(AboutOtherNodesCard(named, other, text), picture), Node is { } shown ? $"{shown.Name}'s watchtower" : "the fleet chat");
            }
            var card = quoted.Card;
            var cardNode = quoted.Node;
            return (OnSendAboutCardWithPicture is { } about ? (text, picture) => about(card, cardNode, text, picture) : null, $"card {card.Id}");
        }
        return (CurrentPictureSend(), Node is { } on ? $"{on.Name}'s watchtower" : "the fleet chat");
    }

    /// <summary>Stops the turn the watchtower is on, as the CLI's Esc does (#1848); null when the node did it, else its refusal. Unset where the chat has no turn to stop (a design's chat).</summary>
    public Func<Task<string?>>? OnStop { get; set; }

    /// <summary>Stops the turn another node's watchtower is on; as <see cref="OnStop"/>.</summary>
    public Func<NodeMark, Task<string?>>? OnStopOn { get; set; }

    private readonly ListScrollController _stripScroll = new() { Mode = ScrollBarMode.None };
    private const float StripWeight = 30f;

    private const string StopKey = "chat:stop";

    /// <summary>The width kept beside the box for Stop, so the box does not move when the button comes and goes.</summary>
    internal const float StopSlotWidth = 92f;

    private Func<Task<string?>>? CurrentStop() => Node is { } node
        ? (OnStopOn is { } on ? () => on(node) : null)
        : OnStop;

    /// <summary>
    /// Esc in the box while a turn runs (as the node's page says) stops the turn and leaves the box's text as it is: true when it did.
    /// False with no turn running, no stop callback, or the box not holding the keyboard, so Esc does what it did before.
    /// </summary>
    public bool HandleStop(InputEvent evt)
    {
        if (evt is not InputEvent.KeyDown { Key: InputKey.Escape } || Ui.Focus.Current != _composer.Input || _composer.Input.IsComposing)
        {
            return false;
        }
        return Stop();
    }

    // Presses Stop: one stop per turn, through the press tracking so the render never waits on the node.
    private bool Stop()
    {
        var held = Volatile.Read(ref _held);
        if (CurrentStop() is not { } stop || !held.Working || held.Stopping || Presses.PendingOf(StopKey) is not null)
        {
            return false;
        }
        var run = StopAsync(stop);
        Track?.Invoke(() => run, "chat stop");
        return true;
    }

    private async Task StopAsync(Func<Task<string?>> stop)
    {
        await Presses.PressAsync(StopKey, StopKey, _ => stop());
        Refresh();
        Changed?.Invoke();
    }

    private Func<string, Task<string?>>? CurrentAnswerNow() => Node is { } node
        ? (OnAnswerNowOn is { } on ? sendId => on(node, sendId) : null)
        : OnAnswerNow;

    // The card the next message is about, quoted above the box until it goes or is dropped; swapped whole.
    private sealed record Quoted(CardRow Card, NodeMark? Node);

    private Quoted? _about;

    /// <summary>The card the next message is about, as the quote above the box holds it; null when none.</summary>
    public CardRow? QuotedCard => Volatile.Read(ref _about)?.Card;

    /// <summary>
    /// Quotes <paramref name="card"/> (raised on <paramref name="node"/>) above the box, what is sent next being about it, and
    /// gives the box the keyboard. What is typed is kept.
    /// </summary>
    public void Attach(CardRow card, NodeMark? node)
    {
        Volatile.Write(ref _about, new Quoted(card, node));
        Ui.Focus.Focus(Input);
        Changed?.Invoke();
    }

    private string? _screen;

    /// <summary>The title of the design screen the next message is about (a frame's Point at this), shown as the About chip above the box; null when none.</summary>
    public string? ScreenTitle => Volatile.Read(ref _screen);

    /// <summary>Ties the next message to the design screen <paramref name="title"/> (an About chip above the box), or with null drops the tie. What is typed is kept.</summary>
    public void AttachScreen(string? title)
    {
        if (Volatile.Read(ref _screen) == title)
        {
            return;
        }
        Volatile.Write(ref _screen, title);
        Changed?.Invoke();
    }

    /// <summary>The message as it goes to the designer when it is about a screen: <c>About "title": words</c> (a quote in the title is made a single quote, so the first <c>": </c> ends the title).</summary>
    internal static string AboutScreen(string title, string words) => $"About \"{title.ReplaceLineEndings(" ").Replace('"', '\'')}\": {words}";

    /// <summary>Reads <see cref="AboutScreen"/>'s form back, or false for any other text.</summary>
    internal static bool TryParseScreen(string text, out string title, out string words)
    {
        title = words = "";
        const string start = "About \"";
        if (!text.StartsWith(start, StringComparison.Ordinal))
        {
            return false;
        }
        var end = text.IndexOf("\": ", start.Length, StringComparison.Ordinal);
        if (end < 0)
        {
            return false;
        }
        title = text[start.Length..end];
        words = text[(end + 3)..];
        return true;
    }

    // What a sent line says in the chat: a message about a screen shows the About chip and then the words.
    private static string ShownOut(string text) => TryParseScreen(text, out var title, out var words) ? $"> About: {title}\n{words}" : text;

    // An outbox line: its words, and a short marker for a picture that goes with it (held apart from the words) or one its text names; never the path.
    private static string ShownOut(Out mine) => WithoutPath(ShownOut(mine.Text), mine.Picture is null ? 0 : 1);

    /// <summary>Drops the card the next message was about; it is then sent as a plain one.</summary>
    public void Detach()
    {
        Volatile.Write(ref _about, null);
        Changed?.Invoke();
    }

    /// <summary>
    /// Stops the watchtower and starts a fresh one: null when the node took it, else what it said in refusing it. A stop-gap
    /// for a watchtower gone quiet when it should not have; the node keeps one running by itself. Null leaves the page
    /// without the button.
    /// </summary>
    public Func<Task<string?>>? OnRestart { get; set; }

    /// <summary>
    /// Starts the watchtower where it does not run (the node's <c>start-watchtower</c>, #2301): null when the node took it, else
    /// what it said in refusing it. Null leaves the row that says so without its button.
    /// </summary>
    public Func<Task<string?>>? OnStart { get; set; }

    // The header's New watchtower was pressed and waits for its confirm: it stops what the watchtower is doing.
    private bool _confirmRestart;

    /// <summary>Runs the task a click starts where the host tracks it (its <c>tracker.Run</c>, drained at shutdown); null leaves it to run unobserved.</summary>
    public Action<Func<Task>, string>? Track { get; set; }

    /// <summary>Called when what it shows changed, from whichever thread: the host redraws.</summary>
    public Action? Changed
    {
        get => _entries.Changed;
        set
        {
            _entries.Changed = value;
            Presses.Changed = value;
        }
    }

    /// <summary>Opens a link in a reply. Null leaves links as coloured text.</summary>
    public Action<string>? OpenLink
    {
        get => _entries.OpenLink;
        set => _entries.OpenLink = value;
    }

    /// <summary>
    /// Opens a <c>pilot:</c> link in a reply (a card in the For you panel): with it the reply's cards, PRs and web addresses are links (PIL1860,
    /// <see cref="ChatLinks"/>). Null leaves them as the watchtower wrote them.
    /// </summary>
    public Action<PilotLink>? OpenPilotLink
    {
        get => _entries.OpenPilotLink;
        set => _entries.OpenPilotLink = value;
    }

    /// <summary>
    /// Opens a file a reply names, at its line, in an editor (PIL1860): the host finds it and starts the editor off the render thread. Null leaves a
    /// file link doing nothing. Never the shell's open.
    /// </summary>
    internal Action<FileRef>? OpenFileLink
    {
        get => _entries.OpenFile;
        set => _entries.OpenFile = value;
    }

    /// <summary>Puts text on the clipboard: a refused command's Copy. Null where the host has no clipboard.</summary>
    public Action<string>? CopyText
    {
        get => _entries.CopyText;
        set => _entries.CopyText = value;
    }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The ? card and the update light, in the top bar.</summary>
    public AboutCard? About { get; set; }

    /// <summary>The window's node selection, whose pills the top bar shows.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The box the message is typed in: the host focuses it to give the page the keyboard.</summary>
    public TextEditorState Input => _composer.Input;

    /// <summary>Whether the page is open and following the feed.</summary>
    public bool IsOpen => _following is not null;

    /// <summary>The entries it holds now, oldest first.</summary>
    public IReadOnlyList<TranscriptEntry> Entries => Volatile.Read(ref _held).Entries;

    /// <summary>The words of the turn the watchtower is on, as the last read carried them (not as the list shows them while held under the pointer); null with none.</summary>
    internal string? Partial => Volatile.Read(ref _held).Partial;

    /// <summary>What a choice or restart was refused with, as the chat shows it, oldest first.</summary>
    public IReadOnlyList<string> Notices => Volatile.Read(ref _notices);

    /// <summary>
    /// Takes Shift+Enter as a new line in the box while it has the keyboard: true when it did. The host offers every key
    /// here ahead of the router, which would send on Enter.
    /// </summary>
    public bool HandleNewLine(InputEvent evt) => _composer.HandleKey(evt, Ui.Focus);

    /// <summary>
    /// Puts <paramref name="text"/> in the box, the caret at its end and the keyboard in it, for the person to finish and send:
    /// what was there is replaced (Plan a leg's start of a message).
    /// </summary>
    public void Prefill(string text)
    {
        _composer.Clear();
        Input.InsertText(text);
        Ui.Focus.Focus(Input);
    }

    /// <summary>
    /// Called on the pool after each page of the feed is merged in, with the page and whether it was a first read of the feed (from its start): the design page
    /// looks in it for a version that was published (PIL1151). Null for none.
    /// </summary>
    public Action<ChatPage, bool>? Fed { get; set; }

    /// <summary>
    /// What the chat is with, as a word: the label of the other side's words, the box's placeholder and the empty chat's line. "watchtower" on the Chat page,
    /// "designer" on a design's page (PIL1151).
    /// </summary>
    public string Who
    {
        get => _entries.AssistantLabel;
        set => _entries.AssistantLabel = value;
    }

    /// <summary>
    /// True where the chat is a part of another page (PIL1151: beside a design's prototype): <see cref="Tree"/> is then the feed, a status line and the box
    /// with no header, no page ground and no ? card, for the host's page to place. The host also lists <see cref="Scrolls"/> among its own.
    /// </summary>
    public bool Embedded { get; set; }

    /// <summary>The scroll the feed uses, for the page the chat is embedded in to take its wheel.</summary>
    internal IEnumerable<ListScrollController> Scrolls => PageScrolls;

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll];

    /// <summary>The line an embedded chat shows while nothing has been said; null shows the watchtower's.</summary>
    public string? EmptyText { get; set; }

    /// <summary>The picture on the system clipboard, as the Ideas page's box takes it; null where the host has none (a terminal), and Ctrl+V is the text's.</summary>
    public Func<(byte[] Bytes, string Ext)?>? GetClipboardImage { get; set; }

    /// <summary>
    /// The text on the system clipboard, or null: when it holds text, Ctrl+V pastes the text even with a picture beside it (#1363: Word,
    /// Outlook, Excel and Teams put a bitmap beside the text they copy, and the box took the bitmap and pasted no text).
    /// </summary>
    public Func<string?>? GetClipboardText { get; set; }

    /// <summary>
    /// Says a message with the picture that was pasted before it (null with none): null when the node took it, else what it said in refusing it. Set where a message
    /// can carry a picture (a design's chat); the picture is taken at Enter, so a later paste goes with the next message.
    /// </summary>
    public Func<string, (string Name, byte[] Bytes)?, Task<string?>>? OnSendWithPicture { get; set; }

    /// <summary>As <see cref="OnSendWithPicture"/>, to another node's watchtower, given that node. Null: that watchtower takes no picture.</summary>
    public Func<NodeMark, string, (string Name, byte[] Bytes)?, Task<string?>>? OnSendOnWithPicture { get; set; }

    /// <summary>As <see cref="OnSendAboutCard"/> with a picture: the card, its node (null: this window's), the words and the picture. Null: a card's tell takes no picture.</summary>
    public Func<CardRow, NodeMark?, string, (string Name, byte[] Bytes)?, Task<string?>>? OnSendAboutCardWithPicture { get; set; }

    private ChatPicture? _picture;

    /// <summary>The picture waiting to go with the next message, or null.</summary>
    internal ChatPicture? PendingPicture => Volatile.Read(ref _picture);

    // Ctrl+V in the box: a picture on the clipboard waits for the next message and the box keeps its text. False when there is none, or
    // when the clipboard holds text beside it: the text is what was copied, and its paste goes on (#1363).
    private bool PastePicture()
    {
        if (GetClipboardImage is null || ResolvePictureTarget().Send is null || GetClipboardText?.Invoke() is { Length: > 0 } || GetClipboardImage() is not { } image)
        {
            return false;
        }
        Volatile.Write(ref _picture, new ChatPicture($"pasted.{image.Ext}", image.Bytes));
        Changed?.Invoke();
        return true;
    }

    /// <summary>Drops the pasted picture before it was sent.</summary>
    internal void DropPicture()
    {
        Volatile.Write(ref _picture, null);
        Changed?.Invoke();
    }

    /// <summary>Puts <paramref name="text"/> in the box at the caret, with a space between it and what is there, and gives the box the keyboard.</summary>
    public void InsertAtCaret(string text)
    {
        var typed = Input.Text;
        Input.InsertText(typed.Length == 0 || char.IsWhiteSpace(typed[^1]) ? text : " " + text);
        Ui.Focus.Focus(Input);
        Changed?.Invoke();
    }

    /// <summary>Reads the feed from its start again, for another feed (another design): what is held, sent and noted is dropped, and an open chat follows the new one.</summary>
    public void Restart()
    {
        var open = _following is not null;
        Close();
        Volatile.Write(ref _held, Held.Fresh());
        Volatile.Write(ref _notices, []);
        RemoveFromOutbox(m => true);
        Volatile.Write(ref _picture, null);
        _composer.Clear();
        _entries.Reset();
        if (open)
        {
            Open();
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Holds <paramref name="page"/> as the feed's first read without following it: a capture's chat, which is a moment and reads nothing on the pool. What
    /// was held is replaced.
    /// </summary>
    public void Hold(ChatPage page)
    {
        Volatile.Write(ref _held, Merge(Held.Fresh(), page, true));
        Changed?.Invoke();
    }

    /// <summary>Starts following the feed (after what it already holds) until <see cref="Close"/>; does nothing while it already is.</summary>
    public void Open()
    {
        if (_following is not null || CurrentLoad() is not { } load)
        {
            return;
        }
        var following = _following = new CancellationTokenSource();
        _scroll.ScrollToEnd();
        // Started on the pool: its first stretch (finding the node's client, a first read) ran on the render thread.
        _ = Task.Run(() => FollowAsync(load, following.Token));
    }

    /// <summary>Stops following: what was read stays, and the next <see cref="Open"/> reads on from it.</summary>
    public void Close()
    {
        _following?.Cancel();
        _following?.Dispose();
        _following = null;
        _pillTimer?.Dispose();
        _pillTimer = null;
    }

    /// <summary>Asks the follow to read now rather than at its next look: after a message went.</summary>
    public void Refresh() => Volatile.Read(ref _nudge).TrySetResult();

    // Whether a page after the held last index shows the feed's indices moved under what is held (see FollowAsync). An entry
    // without an Id (an older node) cannot show it, and keeps the index rule.
    private static bool Shifted(Held held, ChatPage page)
    {
        if (page.Entries.Length == 0)
        {
            return false;
        }
        var known = 0;
        foreach (var entry in page.Entries)
        {
            if (entry.Id is { } id && held.Ids.TryGetValue(id, out var at))
            {
                if (at != entry.Index)
                {
                    return true;
                }
                known++;
            }
        }
        return known == page.Entries.Length && page.Total > held.Total;
    }

    // What the follow holds once the page is in. Appends only the entries whose Id is not held (one without an Id: whose Index is
    // past the held last, as before). With `whole` the page is the feed read again from its start: it is the held list, in the order
    // the feed gives, each id once, with every index as the feed has it now.
    private static Held Merge(Held held, ChatPage page, bool whole)
    {
        var entries = whole ? ImmutableList.CreateBuilder<TranscriptEntry>() : held.Entries.ToBuilder();
        var ids = whole ? ImmutableDictionary.CreateBuilder<string, int>() : held.Ids.ToBuilder();
        var last = whole || held.Entries.Count == 0 ? int.MinValue : held.Entries[^1].Index;
        foreach (var entry in page.Entries)
        {
            if (entry.Id is { } id)
            {
                if (ids.TryAdd(id, entry.Index))
                {
                    entries.Add(entry);
                }
            }
            else if (entry.Index > last)
            {
                entries.Add(entry);
            }
        }
        // A reread may have moved every index: a new epoch tells the render to forget its index-keyed caches.
        return new Held(entries.ToImmutable(), ids.ToImmutable(), page.Total, null, page.Working, page.PendingQuestion, page.Choices ?? [], page.Queued ?? [], page.QueuedIds ?? [],
            page.Partial, page.Doing, page.QueuedBehind ?? [], page.Timings ?? [], page.Asks ?? [], whole ? new object() : held.Epoch) { Read = true, Status = page.Status, Stopping = page.Stopping == true, Stopped = page.Stopped, Allowed = page.Allowed ?? [], AllowedKeptIn = page.AllowedKeptIn, Answered = page.Answered ?? [], Running = page.Running, Schedules = page.Schedules ?? [],
            Down = page.WatchtowerDown, Row = page.WatchtowerRow, Setting = page.WatchtowerSetting, Pairs = page.WatchtowerChoices, SwitchWaits = page.SwitchWaits, CompactShare = page.CompactShare, CompactIdleMinutes = page.CompactIdleMinutes, CompactAbove = page.CompactAbove };
    }

    private async Task FollowAsync(Func<int, CancellationToken, Task<ChatPage>> load, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var nudge = NewNudge();
            Volatile.Write(ref _nudge, nudge);
            try
            {
                var had = Volatile.Read(ref _held);
                var after = had.Entries.Count == 0 ? -1 : had.Entries[^1].Index;
                var page = await load(after, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                var renumbered = after >= 0 && page.Total <= after;
                // The feed shifted: an entry already held comes back at another index (a divider went in below it), or the page
                // after the held last index brings nothing but entries already held while the feed grew. Its new entries sit
                // somewhere else than after the held last index, so read it all again and merge by id.
                var reread = renumbered || (after >= 0 && Shifted(had, page));
                if (reread)
                {
                    // Renumbered: the feed is shorter than what is held (an earlier watchtower's transcript is gone, so every index
                    // dropped), and asking after the old index would skip the entries that now sit below it. Read it all again.
                    page = await load(-1, cancellationToken).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                // A reread holds the newest TranscriptBook.FirstRead entries the feed gives, as a fresh open does: the entries before
                // that window are not asked for again, and the folds opened by index cannot be matched to the new indices, so they
                // close. That is accepted: a feed that shifted (or renumbered) has no older indexing to keep them under.
                // The row caches (parsed Markdown, opened folds) are keyed by feed index, and every held entry may now sit at another
                // one: the merged list carries a new epoch (see Held), so the render thread (which owns them) forgets them before it
                // builds rows from it, and no row is drawn with its neighbour's text.
                ImmutableInterlocked.Update(ref _held, held => Merge(held, page, reread));
                Fed?.Invoke(page, after < 0 || reread);
                Changed?.Invoke();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
            {
                ImmutableInterlocked.Update(ref _held, held => held with { Problem = ex.Message });
                Changed?.Invoke();
            }
            try
            {
                // Until the next look, or until a message just sent asks for one sooner.
                await Task.WhenAny(Task.Delay(Every, cancellationToken), nudge.Task).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Sends what is in the box, as Enter does: the message and its quote move out of the box at once into the outbox, which delivers
    /// them one after another through <see cref="OnSend"/> (<see cref="OnSendAboutCard"/> with a card quoted), each to the target it
    /// was sent to. A refusal is said in the chat. Does nothing with nothing typed or no host to send. The task ends when this
    /// message was delivered, refused or dropped.
    /// </summary>
    public Task SendAsync()
    {
        if (_composer.IsEmpty || CurrentSend() is null)
        {
            return Task.CompletedTask;
        }
        // A held picture needs a target that takes one: with none, nothing is sent and the box keeps the words and the picture.
        var (pictureSend, target) = ResolvePictureTarget();
        if (PendingPicture is not null && pictureSend is null)
        {
            ImmutableInterlocked.Update(ref _notices, notices => notices.Add($"{target} cannot take a picture: Drop sends the words alone") is var more && more.Count > NoticesKept ? more.RemoveAt(0) : more);
            _scroll.ScrollToEnd();
            Changed?.Invoke();
            return Task.CompletedTask;
        }
        var message = _composer.Message;
        if (Volatile.Read(ref _screen) is { } screen)
        {
            message = AboutScreen(screen, message);
            Volatile.Write(ref _screen, null);
        }
        var quoted = Volatile.Read(ref _about);
        Func<string, Task<string?>>? send = null;
        // A message about a card goes through the card's tell.
        if (quoted is not null && OnSendAboutCard is { } aboutCard)
        {
            // Another node's card, asked about in a chat that is not that node's (the fleet chat, when its chat cannot be read
            // here), goes to the shown watchtower as plain words naming the card and its node: it passes the work on with tell
            // --node. In the card's own node's chat it is that node's tell card/<id>, as this node's card is here.
            if (quoted.Node is { Here: false } other && Node?.Where != other.Where && CurrentSend() is { } toWatchtower)
            {
                send = words => toWatchtower(AboutOtherNodesCard(quoted.Card, other, words));
            }
            else
            {
                send = words => aboutCard(quoted.Card, quoted.Node, words);
            }
        }
        else
        {
            quoted = null;
        }
        // A picture pasted before the Enter goes with this message, taken now so a later paste is the next one's.
        var picture = Interlocked.Exchange(ref _picture, null);
        if (picture is not null && pictureSend is { } withPicture)
        {
            // The send holds the picture, so a Retry of a refused message carries it again; the failed line keeps it too, for an Edit to put back in the box.
            send = words => withPicture(words, (picture.Name, picture.Bytes));
        }
        else if (send is null && Node is null && OnSendWithPicture is { } own)
        {
            // This node's own chat (a design's too) sends through the send that takes a picture, with none.
            send = words => own(words, null);
        }
        // The guard at the top found a send to use; one that went away since leaves the box as it is.
        if ((send ?? CurrentSend()) is not { } chosen)
        {
            return Task.CompletedTask;
        }
        var queued = Enqueue(message, chosen, SendKey, SendKey, about: quoted, picture: picture);
        _composer.Clear();
        if (quoted is not null)
        {
            Interlocked.CompareExchange(ref _about, null, quoted);
        }
        return queued;
    }

    private const string SendKey = "chat:send";
    private const string ChoiceKey = "chat:choice";
    private const string RestartKey = "chat:restart";
    private const string StartKey = "chat:start";

    private const float DownSize = 13f;

    /// <summary>What is told this node's watchtower about a card of another node: the card, its node and its title, and then the words.</summary>
    internal static string AboutOtherNodesCard(CardRow card, NodeMark node, string words) =>
        $"About card {card.Id} of node {node.Name} ({card.Title.ReplaceLineEndings(" ")}): {words}";

    /// <summary>Says <paramref name="message"/> to the watchtower: a choice button's label, or what was typed.</summary>
    public Task SendAsync(string message) => CurrentSend() is { } send ? Enqueue(message, send, SendKey, SendKey) : Task.CompletedTask;

    // Puts a message at the back of the outbox and starts the drain when it is not running; ends when this message is done with.
    private Task Enqueue(string message, Func<string, Task<string?>> send, string key, string hit, string label = "chat send", Quoted? about = null, ChatPicture? picture = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return Task.CompletedTask;
        }
        var entry = new Out(Guid.NewGuid(), message, send, key, hit, OutState.Queued, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), about, null, Node?.Where, picture);
        ImmutableInterlocked.Update(ref _outbox, o => o.Add(entry));
        _scroll.ScrollToEnd();
        StartDrain(label);
        Changed?.Invoke();
        return entry.Done.Task;
    }

    private void StartDrain(string label)
    {
        if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0)
        {
            var run = DrainAsync();
            Track?.Invoke(() => run, label);
        }
    }

    // Delivers the queued messages one after another, each to its own send, until none is left.
    private async Task DrainAsync()
    {
        var finished = false;
        try
        {
            while (true)
            {
                var next = Volatile.Read(ref _outbox).FirstOrDefault(m => m.State == OutState.Queued);
                if (next is null)
                {
                    Volatile.Write(ref _draining, 0);
                    // One queued between the look and the release finds no drain: take the job back.
                    if (!Volatile.Read(ref _outbox).Any(m => m.State == OutState.Queued) || Interlocked.CompareExchange(ref _draining, 1, 0) != 0)
                    {
                        finished = true;
                        return;
                    }
                    continue;
                }
                var going = false;
                ImmutableInterlocked.Update(ref _outbox, o =>
                {
                    going = o.Any(m => m.Id == next.Id && m.State == OutState.Queued);
                    return going ? Mark(o, next.Id, OutState.Sending) : o;
                });
                if (!going)
                {
                    continue;
                }
                Changed?.Invoke();
                string? refused;
                try
                {
                    refused = await Presses.PressAsync(next.Key, next.Hit, _ =>
                    {
                        // The send reads it before its first await: the request id is the echo's, so the feed's entry for it is the same row.
                        ChatCommands.SendId.Value = next.SendId;
                        return next.Send(next.Text);
                    });
                }
                catch (Exception ex)
                {
                    // Any throw, a connect timeout (a cancellation) included, is a failed delivery: the drain has no token of its own.
                    refused = ex.Message;
                }
                try
                {
                    // A typed message that did not go stays in the conversation, failed, with its reason; a choice's refusal is a notice.
                    var kept = refused is not null && next.Key == SendKey;
                    ImmutableInterlocked.Update(ref _outbox, o => refused is null ? Mark(o, next.Id, OutState.Sent)
                        : kept ? ImmutableList.CreateRange(o.Select(m => m.Id == next.Id ? m with { State = OutState.Failed, Reason = refused } : m))
                        : o.RemoveAll(m => m.Id == next.Id));
                    if (!kept)
                    {
                        ImmutableInterlocked.Update(ref _notices, notices => refused is null
                            ? []
                            : notices.Add($"{refused} · {Clip(next.Text)}") is var more && more.Count > NoticesKept ? more.RemoveAt(0) : more);
                    }
                    Refresh();
                    Changed?.Invoke();
                }
                finally
                {
                    next.Done.TrySetResult();
                }
            }
        }
        finally
        {
            if (!finished)
            {
                Volatile.Write(ref _draining, 0);
            }
        }
    }

    private static ImmutableList<Out> Mark(ImmutableList<Out> outbox, Guid id, OutState state) =>
        ImmutableList.CreateRange(outbox.Select(m => m.Id == id ? m with { State = state } : m));

    private void RemoveFromOutbox(Func<Out, bool> which)
    {
        var gone = new List<Out>();
        ImmutableInterlocked.Update(ref _outbox, o =>
        {
            gone.Clear();
            gone.AddRange(o.Where(which));
            return o.RemoveAll(m => which(m));
        });
        foreach (var m in gone)
        {
            m.Done.TrySetResult();
        }
    }

    /// <summary>The reasons of the typed messages that did not go and are still shown as failed, oldest first.</summary>
    internal IReadOnlyList<string> Failures => [.. Volatile.Read(ref _outbox).Where(m => m.State == OutState.Failed).Select(m => m.Reason ?? "")];

    /// <summary>Sends a failed message again, to the same target, at the end of the queue.</summary>
    internal void Retry(Guid id)
    {
        var found = false;
        ImmutableInterlocked.Update(ref _outbox, o =>
        {
            var failed = o.FirstOrDefault(m => m.Id == id && m.State == OutState.Failed);
            found = failed is not null;
            return failed is null ? o : o.RemoveAll(m => m.Id == id).Add(failed with { State = OutState.Queued, Reason = null });
        });
        if (!found)
        {
            return;
        }
        _scroll.ScrollToEnd();
        StartDrain("chat retry");
        Changed?.Invoke();
    }

    /// <summary>
    /// Takes a failed message back into the box (after what is typed there, on a new line) and its card back into the quote, and
    /// removes the failed line.
    /// </summary>
    internal void Edit(Guid id)
    {
        Out? failed = null;
        ImmutableInterlocked.Update(ref _outbox, o =>
        {
            failed = o.FirstOrDefault(m => m.Id == id && m.State == OutState.Failed);
            return failed is null ? o : o.RemoveAll(m => m.Id == id);
        });
        if (failed is null)
        {
            return;
        }
        var typed = _composer.IsEmpty ? "" : _composer.Input.Text;
        _composer.Clear();
        Input.InsertText(typed.Length == 0 ? failed.Text : typed + "\n" + failed.Text);
        if (failed.About is not null && Volatile.Read(ref _about) is null)
        {
            Volatile.Write(ref _about, failed.About);
        }
        // Its picture goes back on the box too, unless another was pasted since: the next send carries it, once.
        if (failed.Picture is not null)
        {
            Interlocked.CompareExchange(ref _picture, failed.Picture, null);
        }
        Ui.Focus.Focus(Input);
        Changed?.Invoke();
    }

    /// <summary>Drops a message still queued, never sent; one the node has or has had stays.</summary>
    internal void Drop(Guid id)
    {
        RemoveFromOutbox(m => m.Id == id && m.State == OutState.Queued);
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>Asks the node for a fresh watchtower; a refusal is said in the chat as a refused message is.</summary>
    public async Task RestartAsync()
    {
        if (OnRestart is not { } restart)
        {
            return;
        }
        if (Presses.PendingOf(RestartKey) is not null)
        {
            return;
        }
        var refused = await Presses.PressAsync(RestartKey, "chat:restart-yes", _ => restart());
        // The confirm stays up while the node has it, so its working label shows; it goes with the answer.
        _confirmRestart = false;
        ImmutableInterlocked.Update(ref _notices, notices => refused is null
            ? []
            : notices.Add($"{refused} · a new watchtower") is var more && more.Count > NoticesKept ? more.RemoveAt(0) : more);
        _scroll.ScrollToEnd();
        Refresh();
        Changed?.Invoke();
    }

    private static string Clip(string message)
    {
        var line = message.ReplaceLineEndings(" ");
        return line.Length > 60 ? line[..59] + "…" : line;
    }

    /// <summary>How many rows the last frame built rather than took from the row cache (PIL907): none when nothing changed.</summary>
    internal int RowsBuilt => _entries.RowsBuilt;

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    /// <summary>The rect the transcript's list shows through, read by StreamingChatTests (Pilot.Gui.Tests sees internals).</summary>
    internal RectF32 ListViewport => _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    public void Render(RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        NoteHeight(bounds);
        RenderLayout(Tree(), bounds, drawFill: Gallery.DrawFill);
    }

    /// <summary>The window's shared gallery (PIL1366): a person's message with a picture draws its thumbnail through it, and a click opens it window-wide.</summary>
    public AttachmentGallery Gallery
    {
        get => _entries.Gallery ?? throw new InvalidOperationException("the chat's entries hold no gallery");
        set => _entries.Gallery = value;
    }

    /// <summary>The page as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells.</summary>
    internal Layout.Node Tree()
    {
        UsePalette(Night);
        var held = Volatile.Read(ref _held);
        _composer.Input.OnCommit = _ => SendAsync();
        _composer.Input.Placeholder = ScreenTitle is { } aboutScreen ? $"About \"{aboutScreen}\": what should change?" : Embedded ? $"Message the {Who}" : Node is { } to ? $"Message {to.Name}'s watchtower" : "Message the fleet chat";
        // Ctrl+V with a picture on the clipboard keeps it for the next message; with none the paste is the text's.
        _composer.Input.OnKeyOverride = GetClipboardImage is null ? null : key => key == TextInputKey.Paste && PastePicture();
        _entries.OpenDivider = OpenDivider;
        _entries.Cells = Cells;
        _entries.PictureNode = Node;
        var canSend = CurrentSend() is not null;
        if (held.Down is not null)
        {
            // Nothing is there to stop: an ask left open is dropped with its button.
            _confirmRestart = false;
        }
        var buttons = new List<Layout.Node>();
        if (!_scroll.IsFollowingEnd)
        {
            buttons.Add(Layout.Builder.Button("Jump to end", Layout.ButtonKind.Standard, () =>
            {
                _scroll.ScrollToEnd();
                Changed?.Invoke();
            }, UiThemes.Current, hit: new HitResult.ButtonHit("chat:end")));
        }
        if (AllowedButton(held) is { } allowedButton)
        {
            buttons.Add(allowedButton);
        }
        if (Node is not null)
        {
            buttons.Add(Layout.Builder.Button("Fleet chat", Layout.ButtonKind.Standard, () => SwitchTo(null), UiThemes.Current, hit: new HitResult.ButtonHit("chat:back")));
        }
        else if (OnRestart is not null && Load is not null && held.Down is null)
        {
            if (_confirmRestart)
            {
                buttons.Add(Presses.Button(RestartKey, "chat:restart-yes",
                    () => Layout.Builder.Button("Stop it and start fresh", Layout.ButtonKind.Standard, () =>
                    {
                        var restart = RestartAsync();
                        Track?.Invoke(() => restart, "restart the watchtower");
                    }, UiThemes.Current, hit: new HitResult.ButtonHit("chat:restart-yes")),
                    pressed => CardsView<TSurface>.Dead(pressed ? "Restarting…" : "Stop it and start fresh")));
                buttons.Add(Layout.Builder.Button("Keep it", Layout.ButtonKind.Standard, () =>
                {
                    _confirmRestart = false;
                    Changed?.Invoke();
                }, UiThemes.Current, hit: new HitResult.ButtonHit("chat:restart-no")));
            }
            else
            {
                buttons.Add(Layout.Builder.Button("New watchtower", Layout.ButtonKind.Standard, () =>
                {
                    _confirmRestart = true;
                    Changed?.Invoke();
                }, UiThemes.Current, hit: new HitResult.ButtonHit("chat:restart")));
            }
        }
        var top = Embedded ? null : TopBar.Build(new PageHeader(Title)
        {
            Buttons = buttons,
            Source = held.Problem ?? (CurrentLoad() is null ? "not live" : Node is { } at ? $"the conversation with {at.Name}'s watchtower" : $"held by {WatchtowerOwner}'s watchtower"),
        }, new TopBarParts(null, null, Autopilot, About, Night, NodeBar()));

        if (!ReferenceEquals(Interlocked.Exchange(ref _rowsEpoch, held.Epoch), held.Epoch))
        {
            _entries.Reset();
        }
        var derived = ShownOf(held);
        // The rows come kept, one node an entry, already stretched to the page's width. The time keeps clear of the feed's bar only where one is drawn.
        _entries.Runs = derived.Runs;
        _entries.JobRuns = derived.Jobs;
        _entries.JobFolded = derived.FoldedJobEntries;
        // The run the feed ends on is running for as long as the node works, whatever it has said so far.
        _entries.JobRunning = held.Working && derived.OpenJob >= 0 ? derived.OpenJob : null;
        var schedules = held.Schedules;
        _entries.JobEvery = id => schedules.FirstOrDefault(j => j.Id == id)?.Every;
        PruneStopping(held);
        _entries.StampGutter = _scroll.Mode == ScrollBarMode.None ? 0f : TranscriptEntryView.ScrollGutter;
        _entries.Time = Time;
        var rows = _entries.Rows(derived.Quoted, held.Working, held.Running);
        PlaceAnswered(rows, held);
        // What was said and the watchtower has not taken yet: last among the messages, dim, and saying so.
        // One send is one row, matched by its id and never by its words, so two sends of the same words are two rows: a queued
        // line whose id an entry carries is that entry's send already taken (a stale line), and shows no more.
        var entryIds = derived.SendIds;
        var queuedIds = held.Queued.Select((_, i) => i < held.QueuedIds.Length ? held.QueuedIds[i] : null).ToArray();
        // The watchtower's reply as it is written comes before what waits behind it, in the bubble a finished reply has.
        if (ShownPartial(held, derived.LastAssistant) is { } writing)
        {
            rows.Add(_entries.Streaming(writing).WStar());
        }
        rows.AddRange(held.Answered.Where(a => a.AfterEntry is null).Select(AnsweredLine));
        var answerNow = CurrentAnswerNow();
        var seenNow = Time.GetUtcNow();
        foreach (var gone in _firstSeen.Keys.Where(k => !queuedIds.Contains(k)).ToList())
        {
            _firstSeen.Remove(gone);
        }
        foreach (var id in queuedIds.OfType<string>())
        {
            _firstSeen.TryAdd(id, seenNow);
        }
        for (var i = 0; i < held.Queued.Length; i++)
        {
            if (queuedIds[i] is { } stale && entryIds.Contains(stale))
            {
                continue;
            }
            // "read at its next step" (written mid-turn) or "queued behind its start" is the node's word for it. Only the line the watchtower
            // reads next can be answered now (it reads in order), and only while a turn runs: elsewhere the pill could only be refused, so it is not drawn.
            var behind = i < held.QueuedBehind.Length ? held.QueuedBehind[i] : null;
            Layout.Node? pill = null;
            Layout.Node? refusal = null;
            if (queuedIds[i] is { Length: > 0 } sendId)
            {
                var key = AnswerNowKey(sendId);
                refusal = Presses.RefusalLine(key, 12f, Failed, 3);
                if (i == 0 && held.Working && behind is not null && answerNow is not null)
                {
                    var due = _firstSeen[sendId] + AnswerNowDelay;
                    if (seenNow >= due || Presses.PendingOf(key) is not null)
                    {
                        pill = Presses.Button(key, key,
                            () => Layout.Builder.Button("Answer now", Layout.ButtonKind.Standard, () => AnswerNow(sendId, answerNow), UiThemes.Current, hit: new HitResult.ButtonHit(key)),
                            pressed => CardsView<TSurface>.Dead(pressed ? "Answering…" : "Answer now"));
                    }
                    else
                    {
                        // Its room is kept from the start (a blank of the pill's size) so the row and the words' wrap do not move when it appears.
                        pill = Layout.Builder.Text(" ", 12f, Palette.Current.Dim, TextAlign.Center).Pad(10f, 0f).WAuto().HFixed(AboutCard.HeaderButton);
                        RedrawAt(due, seenNow);
                    }
                }
            }
            rows.Add(Waiting(WithoutPath(held.Queued[i]), behind, pill, refusal).WStar());
        }
        // What the person sent that the feed does not carry yet: once an entry or a queued line carries its id only the feed's copy
        // shows. The words are compared only with the feed's lines that have no id (an older node's).
        var queuedCarried = queuedIds.OfType<string>().ToHashSet(StringComparer.Ordinal);
        var unnamedQueued = held.Queued.Where((_, i) => queuedIds[i] is null).ToList();
        bool InFeed(Out m) => entryIds.Contains(m.SendId) || queuedCarried.Contains(m.SendId)
            || derived.UnnamedUserTexts.Any(t => t.Contains(m.Text, StringComparison.Ordinal)) || unnamedQueued.Any(t => t.Contains(m.Text, StringComparison.Ordinal));
        var here = Node?.Where;
        ImmutableInterlocked.Update(ref _outbox, o => o.RemoveAll(m => m.Where == here && m.State == OutState.Sent && InFeed(m)));
        var place = 0;
        foreach (var mine in Volatile.Read(ref _outbox).Where(m => m.Where == here && (m.State != OutState.Sent || !InFeed(m))))
        {
            var id = mine.Id;
            var row = mine.State switch
            {
                OutState.Sending => Sent(ShownOut(mine), "you · sending…", null),
                OutState.Queued => Sent(ShownOut(mine), $"you · queued {++place}", Layout.Builder.Button("Drop", Layout.ButtonKind.Standard, () => Drop(id), UiThemes.Current, hit: new HitResult.ButtonHit($"chat:drop:{id:N}"))),
                OutState.Failed => FailedLine(ShownOut(mine), mine.Reason ?? "", Layout.Builder.Button("Retry", Layout.ButtonKind.Standard, () => Retry(id), UiThemes.Current, hit: new HitResult.ButtonHit($"chat:retry:{id:N}")), Layout.Builder.Button("Edit", Layout.ButtonKind.Standard, () => Edit(id), UiThemes.Current, hit: new HitResult.ButtonHit($"chat:edit:{id:N}"))),
                _ => Sent(ShownOut(mine), "you", null),
            };
            rows.Add(row.WStar());
        }
        foreach (var notice in Notices)
        {
            rows.Add(Notice(notice));
        }
        // The question the watchtower waits on sits under the feed, above the box, not in it: in the scroll it was drawn over
        // the reply it ends, cutting its last lines, and scrolled away with the feed. Here it always shows, and the feed ends
        // above it.
        Layout.Node? asked = null;
        // A message from the person after the watchtower's last words answers the ask: the card closes, and only a newer ask
        // (the watchtower speaking again) reopens it.
        // Only the person's own line counts: a node note or a hand-back (Note, or From set) leaves the ask pending.
        var answeredAlready = derived.LastPersonAt >= 0 && derived.LastPersonAt > derived.LastAssistantAt;
        // What the stream watchtower waits on the person for (a permission prompt, a question) comes first: it is answered here or on its card.
        if (canSend && held.Asks.Length > 0)
        {
            asked = WaitingOnYou(held.Asks);
        }
        else if (canSend && !answeredAlready && held.Question is { Length: > 0 } question)
        {
            // The reply the question ends already says it in the feed: the card then holds only the choices.
            var said = derived.LastAssistant?.Text;
            if (_askedKey != question)
            {
                _askedKey = question;
                _askScroll = NewAskScroll();
            }
            // A card whose body fits its viewport still reads one atom of overflow when the body's height is fractional (the
            // list counts whole surface units, the content rounded up and the viewport down), which drew a full-height
            // thumb on every card. The bar waits until the body overflows by more than that, as of the last frame.
            _askScroll.Mode = _askScroll.MaxOffset > 1f ? ScrollBarMode.Interactive : ScrollBarMode.None;
            // An older node sent no choices: read them from the question text with the shared parser.
            var choices = held.Choices;
            var shown = question;
            if (choices.Length == 0)
            {
                var (head, parsed) = Pilot.Contracts.AskChoices.Split(question);
                if (parsed.Length > 0)
                {
                    choices = parsed;
                    shown = head.Length > 0 ? head : question;
                }
            }
            var saidAlready = said is not null
                && (said.Contains(question, StringComparison.Ordinal) || said.Contains(shown, StringComparison.Ordinal));
            asked = Question(shown, saidAlready, choices);
        }
        var sending = Presses.AnyPending || Volatile.Read(ref _outbox).Any(m => m.Where == here && m.State is OutState.Queued or OutState.Sending);
        if (held.Working || sending)
        {
            // What it is doing, in the node's words ("running pilot status"), else the plain "working…". A call the feed already marks as
            // running says it in its own line (PIL1856), so the foot does not repeat it.
            var doing = !_entries.WordsARunningCall(held.Doing) && held.Doing is { Length: > 0 } now ? now.ReplaceLineEndings(" ") : "working…";
            if (held.Stopping)
            {
                doing = "stopping… " + doing;
            }
            // Wrapped, never cut: a long tool command is in what it is doing.
            rows.Add((sending ? Layout.Builder.Text("● sending…", 13f, Running).Selectable() : WrappedProse.Of($"● {doing}", 13f, Running)).Pad(0f, 4f).WStar());
        }
        if (!held.Working && !sending && held.Stopped is { } stopped)
        {
            var by = stopped.By == StoppedBySelf ? "you" : stopped.By;
            rows.Add(WrappedProse.Of($"■ stopped by {by}", 13f, StoppedInk).Pad(0f, 4f).WStar());
        }
        var list = rows.Count == 0
            ? Layout.Builder.Text(held.Problem ?? (CurrentLoad() is null ? "The chat is read from a live node." : !held.Read ? "Loading the conversation…" : EmptyText ?? "Nothing said yet. Tell the watchtower what you want: “let's launch a flight for issue 12”."), 13f, Dim).Selectable().Stretch()
            : Layout.Builder.VStack([.. rows]).WithGap(ToolGap).WithScroll(_scroll).Stretch();

        // The box, and over it (outside the feed's scroll) how a watchtower that does not run stands.
        var downRow = DownRow(held);
        Layout.Node FootBlock() => downRow is null ? Foot() : Layout.Builder.VStack(downRow, Foot()).WStar().HAuto();

        var allowedPanel = AllowedPanel(held);
        var strip = Strip(schedules);
        var page = !canSend
            ? downRow is null
                ? (strip is null ? Layout.Builder.VStack(list.HStar()) : Layout.Builder.VStack(strip, list.HStar(FeedWeight)))
                : (strip is null ? Layout.Builder.VStack(list.HStar(), downRow) : Layout.Builder.VStack(strip, list.HStar(FeedWeight), downRow))
            : asked is null && allowedPanel is not null
                ? (strip is null
                    ? Layout.Builder.VStack(list.HStarUpToContent(FeedWeight), Layout.Builder.Spacer().HStar(), allowedPanel, FootBlock())
                    : Layout.Builder.VStack(strip, list.HStarUpToContent(FeedWeight), Layout.Builder.Spacer().HStar(), allowedPanel, FootBlock()))
            : asked is null
                ? (strip is null ? Layout.Builder.VStack(list.HStar(), FootBlock()) : Layout.Builder.VStack(strip, list.HStar(FeedWeight), FootBlock()))
                // The feed and the card take their content up to their shares; a short feed leaves the room to a spacer, so the
                // card and the box stay at the page's foot.
                : allowedPanel is not null
                    ? (strip is null
                        ? Layout.Builder.VStack(list.HStarUpToContent(FeedWeight), Layout.Builder.Spacer().HStar(), allowedPanel, asked, FootBlock())
                        : Layout.Builder.VStack(strip, list.HStarUpToContent(FeedWeight), Layout.Builder.Spacer().HStar(), allowedPanel, asked, FootBlock()))
                    : strip is null
                        ? Layout.Builder.VStack(list.HStarUpToContent(FeedWeight), Layout.Builder.Spacer().HStar(), asked, FootBlock())
                        : Layout.Builder.VStack(strip, list.HStarUpToContent(FeedWeight), Layout.Builder.Spacer().HStar(), asked, FootBlock());
        if (Embedded)
        {
            // A part of another page: the status in words over the feed and the box, no header, no ground and no ? card of its own.
            return Layout.Builder.VStack(StatusRow(held, buttons), page.WithGap(6f).HStar()).WithGap(4f).Stretch();
        }
        var body = page.WithGap(8f).Pad(Gutter, 8f).Stretch();
        var whole = Layout.Builder.VStack(ScrollingHead(top ?? throw new InvalidOperationException("the page's top bar was not built")), body.HStar(1f, BodyFloor)).Bg(PageBg).Stretch();
        whole = WithPageSelection(whole);
        return About?.Over(whole) ?? whole;
    }

    /// <summary>Stops a standing job on the node (<c>schedule-stop node &lt;id&gt;</c>, #1858) as the person; null when the node did it, else its refusal. Unset leaves the strip without Stop.</summary>
    public Func<string, Task<string?>>? OnStopSchedule { get; set; }

    /// <summary>Stops a standing job on another node; as <see cref="OnStopSchedule"/>.</summary>
    public Func<NodeMark, string, Task<string?>>? OnStopScheduleOn { get; set; }

    private Func<string, Task<string?>>? CurrentStopSchedule() => Node is { } node
        ? (OnStopScheduleOn is { } on ? id => on(node, id) : null)
        : OnStopSchedule;

    // The jobs whose stop the node took and whose row the node's page still carries: the button stays pending until a page drops the job, so
    // the state is the node's answer and never the click. Swapped whole from the pool.
    // Held by ScheduleKey, which names the node too: every node has an sj1.
    private ImmutableHashSet<string> _stopping = [];

    private static string ScheduleKey(NodeMark? node, string id) => $"chat:sched:{node?.Where}:{id}";

    // Drops the stops whose job the shown node's page no longer carries; another node's wait until its page is shown again.
    private void PruneStopping(Held held)
    {
        if (held.Read && !_stopping.IsEmpty)
        {
            var node = Node;
            var mine = ScheduleKey(node, "");
            var standing = held.Schedules.Select(j => ScheduleKey(node, j.Id)).ToHashSet(StringComparer.Ordinal);
            ImmutableInterlocked.Update(ref _stopping, set => set.Except(set.Where(key => key.StartsWith(mine, StringComparison.Ordinal) && !standing.Contains(key))));
        }
    }

    private void StopSchedule(NodeMark? node, string id, Func<string, Task<string?>> stop)
    {
        var key = ScheduleKey(node, id);
        if (Presses.PendingOf(key) is not null || _stopping.Contains(key))
        {
            return;
        }
        var run = StopScheduleAsync(node, id, stop);
        Track?.Invoke(() => run, "stop a standing job");
    }

    private async Task StopScheduleAsync(NodeMark? node, string id, Func<string, Task<string?>> stop)
    {
        var key = ScheduleKey(node, id);
        var refused = await Presses.PressAsync(key, $"chat:sched-stop:{id}", _ => stop(id));
        if (refused is null)
        {
            ImmutableInterlocked.Update(ref _stopping, set => set.Add(key));
        }
        else
        {
            // Said in the chat as a refused message is, in the node's words.
            ImmutableInterlocked.Update(ref _notices, notices => notices.Add($"{refused} · stop {id}{(node?.Where == Node?.Where ? "" : $" on {node?.Name ?? "this window's node"}")}") is var more && more.Count > NoticesKept ? more.RemoveAt(0) : more);
        }
        Refresh();
        Changed?.Invoke();
    }

    /// <summary>The height of a standing job's row and of its Stop: one height and one middle for what is on it.</summary>
    internal const float ScheduleRowHeight = 24f;

    // More than any window's line holds: what of a job's text is measured each frame, however long the text. The leaf itself ends in an ellipsis where its column does.
    private const int ScheduleTextChars = 400;

    /// <summary>What a job's text may take of its row before it ends in an ellipsis (the whole text is on hover): its share against the status's.</summary>
    private const float ScheduleTextWeight = 3f;

    // The status's share beside a long text (enough for "next 14 Nov 05:00" from 560 wide up), and the width under which it goes whole: a window
    // too narrow for "next 05:00" keeps the job and its Stop, with the times on the text's hover.
    private const float ScheduleStatusWeight = 2f;
    private const float ScheduleStatusMin = 64f;

    // A job's next or last run: the time of day today, with the day before it otherwise, in this machine's time.
    private string RunAt(DateTimeOffset at) =>
        PageTime.Text(at, PageTime.Local(at).Date == PageTime.Local(Time.GetUtcNow()).Date ? "HH:mm" : "d MMM HH:mm");

    /// <summary>The strip of standing jobs between the header and the feed, a row each with its Stop; null with none (nothing is drawn, nothing reserved).</summary>
    private Layout.Node? Strip(ChatSchedule[] jobs)
    {
        if (jobs.Length == 0)
        {
            return null;
        }
        var stop = CurrentStopSchedule();
        var node = Node;
        static Layout.Node StoppingButton() => Layout.Builder.Button("Stopping…", Layout.ButtonKind.Standard, static () => { }, UiThemes.Current, disabledReason: "The node is stopping this job", width: StopSlotWidth);
        static string Head(ChatSchedule job) => $"{job.Id} · every {job.Every}";
        // Every row's id takes the width of the longest (its unit measured as an m, the widest of them), so the texts start on one line down the strip.
        var widest = jobs.Select(j => Head(j with { Every = j.Every.Replace('h', 'm').Replace('d', 'm') })).MaxBy(h => h.Length);
        var rows = new List<Layout.Node>();
        foreach (var job in jobs)
        {
            var id = job.Id;
            var last = job.LastAt is { } at ? $" · last {RunAt(at)}{(job.LastOutcome is { Length: > 0 } outcome ? $": {outcome}" : "")}" : "";
            var status = $"next {RunAt(job.NextAt)}{last}";
            var hover = $"{job.Id} every {job.Every}: {job.Text}\nnext {PageTime.Hover(job.NextAt)}{(job.LastAt is { } l ? $"\nlast {PageTime.Hover(l)}{(job.LastOutcome is { Length: > 0 } o ? $": {o}" : "")}" : "")}";
            var head = Layout.Builder.Text(Head(job), 12f, TranscriptEntryView.WordsInk, widthSample: widest).Selectable();
            // One leaf, which the layout ends in an ellipsis where its column is narrower (its whole text is on hover).
            var oneLine = job.Text.ReplaceLineEndings(" ");
            oneLine = oneLine.Length > ScheduleTextChars ? oneLine[..(ScheduleTextChars - 1)].TrimEnd() + "…" : oneLine;
            var words = Layout.Builder.Text(oneLine, 12f, TranscriptEntryView.WordsInk).Selectable();
            Layout.Node Says(string text) => Layout.Builder.Text(text, 12f, TranscriptEntryView.StandingInk, TextAlign.Far).Selectable().WithTooltip(hover);
            var state = Says(status).OrWhenNarrow(Says($"next {RunAt(job.NextAt)}"));
            var parts = new List<Layout.Node>
            {
                // HFixed, never RowH, which would put its own width in the place of each column's. The text and the status share what they need by
                // their weights, so a short text is whole before the status says its last run, and a blank takes what neither needs.
                head.WAuto().HFixed(ScheduleRowHeight),
                words.WStarUpToContent(ScheduleTextWeight).HFixed(ScheduleRowHeight).Whole(hover),
                Layout.Builder.Spacer().WStar(),
                state.WStarUpToContent(ScheduleStatusWeight).HFixed(ScheduleRowHeight).CollapseBelow(ScheduleStatusMin),
            };
            if (stop is not null)
            {
                var key = ScheduleKey(node, id);
                parts.Add(Presses.Button(key, $"chat:sched-stop:{id}",
                        () => _stopping.Contains(key)
                            ? StoppingButton()
                            : Layout.Builder.Button("Stop", Layout.ButtonKind.Standard, () => StopSchedule(node, id, stop), UiThemes.Current, hit: new HitResult.ButtonHit($"chat:sched-stop:{id}"), width: StopSlotWidth),
                        _ => StoppingButton(), doneMark: false)
                    .WFixed(StopSlotWidth).HFixed(ScheduleRowHeight));
            }
            rows.Add(Layout.Builder.HStack([.. parts]).WithGap(8f).RowH(ScheduleRowHeight).WStar());
        }
        // Up to its content, and no more than its share of a short page: the rows past it scroll, so the box and the feed keep their room.
        _stripScroll.Mode = _stripScroll.MaxOffset > 1f ? ScrollBarMode.Interactive : ScrollBarMode.None;
        return Layout.Builder.VStack([.. rows]).WithGap(4f).WithScroll(_stripScroll).WStar().HStarUpToContent(StripWeight);
    }

    /// <summary>What a click on a divider of the feed does (<see cref="TranscriptEntryView.OpenDivider"/>); null leaves dividers as rules.</summary>
    public Func<TranscriptEntry, Action?>? OpenDivider { get; set; }

    private const float StatusRowHeight = 22f;

    /// <summary>The <c>Who</c> this client sends its commands as; a stop by it is said as "you". Set by the host (the GUI's and the TUI's own).</summary>
    public string StoppedBySelf { get; set; } = "";

    // The embedded chat's line above the feed: what the feed says is going on in its words, cut with an ellipsis where it is narrow and whole on hover,
    // and Jump to end beside it while the feed is scrolled up. One height and one middle for what is on the row.
    private Layout.Node StatusRow(Held held, List<Layout.Node> buttons)
    {
        var text = held.Problem ?? (CurrentLoad() is null ? "not live" : held.Status is { Length: > 0 } status ? $"{Who}: {status}" : Who);
        var color = held.Problem is not null ? Failed : Palette.Current.Bright;
        var parts = new List<Layout.Node> { WrappedProse.OneLine(text, 12f, color).WStar().RowH(StatusRowHeight).Whole(text) };
        parts.AddRange(buttons.Select(b => b.RowH(StatusRowHeight)));
        return Layout.Builder.HStack([.. parts]).WithGap(6f).RowH(StatusRowHeight);
    }

    /// <summary>
    /// A person's message about a card (<see cref="CardContext"/>'s block and then their words) as the chat shows it: the card's
    /// short quote, then the words. Any other entry as it is.
    /// </summary>
    internal static TranscriptEntry AsQuoted(TranscriptEntry entry)
    {
        // A tell's picture line follows the words: the card's block is read from the words alone, and the picture lines go back after the quote
        // (as the bare name, which the row reads the id and extension from), so the row draws the thumbnail and never the path (PIL1366).
        if (entry is { Kind: TranscriptKind.User, From: null, Note: false } && entry.Text.Contains(TellPictures.Lead, StringComparison.Ordinal)
            && CrossSessionMessage.Parse(entry.Text) is null)
        {
            var (words, pictures) = TellPictures.Split(entry.Text);
            if (pictures.Count > 0)
            {
                var quoted = AsQuoted(entry with { Text = words });
                return quoted with { Text = quoted.Text + string.Concat(pictures.Select(p => TellPictures.Line($"{p.Id}.{p.Ext}"))) };
            }
        }
        if (entry is { Kind: TranscriptKind.User, From: null, Note: true } && CardNotice.TryParse(entry.Text, out var notice))
        {
            return entry with { Text = QuotedNotice(notice) };
        }
        if (entry is { Kind: TranscriptKind.User, From: null } && TryParseScreen(entry.Text, out var screenTitle, out var screenWords))
        {
            return entry with { Text = $"> About: {screenTitle}\n{screenWords}" };
        }
        if (entry.Kind != TranscriptKind.User || entry.From is not null || !CardContext.TryParse(entry.Text, out var chat))
        {
            return entry;
        }
        var quote = chat.Quote.Length > 0 && chat.Quote != chat.Title ? $"\n> {chat.Quote}" : "";
        if (chat.Cut)
        {
            // The node kept the card's start only (its text limit): say so, so the quote is not read as the whole card.
            quote += quote.Length > 0 ? " (card cut)" : "\n> (card cut)";
        }
        return entry with { Text = $"> card {chat.CardId}: {chat.Title}{quote}\n{chat.Words}" };
    }

    private const int NoticeDetailLines = 3;
    private const int NoticeDetailChars = 100;

    // The node's message about opened cards as one quote per card (the id and title, a few lines of detail, the choices), then its
    // instruction dim; the header line stays so the row still says what it is.
    internal static string QuotedNotice(CardNoticeMessage notice)
    {
        var text = new System.Text.StringBuilder(notice.Header);
        foreach (var card in notice.Cards)
        {
            text.Append("\n> card ").Append(card.Id).Append(": ").Append(card.Title);
            if (card.Detail is { Length: > 0 } detail)
            {
                foreach (var line in DetailLines(detail))
                {
                    text.Append("\n> ").Append(line);
                }
            }
            if (card.Choices.Length > 0)
            {
                text.Append("\n> ").Append(string.Join(", ", card.Choices.Select((c, i) => $"{i + 1} {c}")));
            }
        }
        return notice.Instruction is { Length: > 0 } instruction ? text.Append('\n').Append(instruction).ToString() : text.ToString();
    }

    // The detail in at most a few lines cut at word breaks, the last ending in an ellipsis when it was cut.
    private static IEnumerable<string> DetailLines(string detail)
    {
        var rest = detail.Trim();
        for (var n = 1; n <= NoticeDetailLines && rest.Length > 0; n++)
        {
            if (rest.Length <= NoticeDetailChars)
            {
                yield return rest;
                yield break;
            }
            var at = rest.LastIndexOf(' ', NoticeDetailChars);
            at = at <= 0 ? NoticeDetailChars : at;
            if (n == NoticeDetailLines)
            {
                yield return rest[..Math.Min(at, NoticeDetailChars - 3)].TrimEnd() + "...";
                yield break;
            }
            yield return rest[..at];
            rest = rest[at..].TrimStart();
        }
    }

    // A typed message that did not go: its words, the node's reason, and Retry and Edit.
    private static Layout.Node Sent(string text, string label, Layout.Node? aside)
    {
        var parts = new List<Layout.Node>
        {
            Layout.Builder.Text(label, 12f, Dim).Selectable().WFixed(96f),
            Layout.Builder.VStack([.. text.ReplaceLineEndings("\n").Split('\n').Take(6).Select(l => (l.Length == 0 ? Layout.Builder.Text(" ", 13f, Dim).Selectable() : WrappedProse.OneLine(l, 13f, Dim)))]).WStar(),
        };
        if (aside is not null)
        {
            parts.Add(aside);
        }
        return Layout.Builder.HStack([.. parts]).WithGap(10f);
    }

    // A typed message the node did not take: its words, the node's reason under them, and the ways to go on.
    private static Layout.Node FailedLine(string text, string reason, Layout.Node retry, Layout.Node edit)
    {
        var body = Layout.Builder.VStack(
            [.. text.ReplaceLineEndings("\n").Split('\n').Take(6).Select(l => (l.Length == 0 ? Layout.Builder.Text(" ", 13f, Dim).Selectable() : WrappedProse.OneLine(l, 13f, Dim))),
                WrappedProse.Of(reason, 12f, Failed, 3)]).WStar();
        return Layout.Builder.HStack(
                Layout.Builder.Text("you · failed", 12f, Failed).Selectable().WFixed(96f),
                body,
                Layout.Builder.HStack(retry, edit).WithGap(6f))
            .WithGap(10f);
    }

    private static Layout.Node Notice(string text) =>
        Layout.Builder.HStack(
                Layout.Builder.Text("pilot", 12f, Failed).Selectable().WFixed(96f),
                WrappedProse.Of(text, 13f, Failed, 3))
            .WithGap(10f)
            .WStar();

    // The question the watchtower waits on, with its choices as buttons: a click says the choice to it, as typing it would.
    private Layout.Node Question(string question, bool saidAlready, string[] choices)
    {
        var body = new List<Layout.Node>();
        if (saidAlready)
        {
            body.Add(Layout.Builder.Text(choices.Length > 0 ? "Pick one, or answer in your own words" : "Answer in your own words", 11f, Dim).Selectable());
        }
        else
        {
            body.Add(Layout.Builder.Text("The watchtower asks", 11f, Dim).Selectable());
            // Whole, never cut: a long question scrolls inside the capped card instead.
            body.Add(WrappedProse.Of(question, 14f, Bright));
        }
        // The text alone scrolls, in what the card's share leaves it above the choices; the bar beside it and the card's padding
        // stay put. A gutter keeps the text clear of the scrollbar drawn over its right edge.
        var text = Layout.Builder.VStack(
                Layout.Builder.HStack(
                        Layout.Builder.VStack([.. body]).WithGap(4f).WStar(),
                        Layout.Builder.Spacer().WFixed(TranscriptEntryView.ScrollGutter))
                    .WStar()
                    .HAuto())
            .WithScroll(_askScroll)
            .WStar()
            .HStarUpToContent(1f, AskTextMinHeight);
        var parts = new List<Layout.Node> { text };
        if (choices.Length > 0)
        {
            // The choices stay under the text, outside its scroll, so they are always in view and reachable.
            parts.Add(Layout.Builder.WrapH([.. choices.Select((choice, i) => Presses.Button(ChoiceKey, $"chat:choice:{i + 1}",
                    () => Layout.Builder.Button(choice, Layout.ButtonKind.Standard, () => Choose(question, choice, $"chat:choice:{i + 1}"), UiThemes.Current, hit: new HitResult.ButtonHit($"chat:choice:{i + 1}")),
                    pressed => CardsView<TSurface>.Dead(pressed ? $"{choice} …" : choice)))])
                .WithGap(ChoiceGap).WithLineGap(ChoiceLineGap).WStar());
        }
        var scrolling = Layout.Builder.VStack([.. parts]).WithGap(ChoiceGap).WStar().HStar();
        return Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(Prompt).WFixed(3f).HStar(),
                scrolling)
            .WithGap(8f)
            .Pad(8f, AskPadY)
            .Bg(Marked)
            .WStar()
            .HStarUpToContent(AskWeight, AskMinHeight);
    }

    // The press of one queued line's Answer now: a key (and hit) of its own, so its working state and its refusal belong to that line
    // and go with it once the node has taken it.
    private static string AnswerNowKey(string sendId) => $"chat:now:{sendId}";

    // Asks the node to cancel the turn it is on so this queued line is answered next. The node's answer sets the state: the pill reads
    // "Answering…" while it has it, a refusal is said under the line, and the line goes when the feed no longer carries it.
    private void AnswerNow(string sendId, Func<string, Task<string?>> ask)
    {
        var key = AnswerNowKey(sendId);
        if (Presses.PendingOf(key) is not null)
        {
            return;
        }
        var run = AnswerNowAsync(key, sendId, ask);
        Track?.Invoke(() => run, "chat answer now");
    }

    private async Task AnswerNowAsync(string key, string sendId, Func<string, Task<string?>> ask)
    {
        await Presses.PressAsync(key, key, _ => ask(sendId));
        // Read the feed at once: the line has gone from the queue if the node did it.
        Refresh();
        Changed?.Invoke();
    }

    // The words held while the pointer is over the list: the reply in progress as it stood when the pointer came, until it leaves, so
    // the rows under the pointer do not move as the words stream in. Null while the pointer is elsewhere.
    private string? _frozenPartial;

    // The reply in progress as the list shows it, or null when there is none. A turn that has ended carries its words as an entry and no
    // Partial; a reply already held as the last entry is not drawn a second time.
    private string? ShownPartial(Held held, TranscriptEntry? lastAssistant)
    {
        if (held.Partial is not { Length: > 0 } now
            || lastAssistant is { } last && last.Text.Trim() == now.Trim())
        {
            _frozenPartial = null;
            return null;
        }
        var view = _scroll.Viewport;
        var over = Pointer is { } p && p.X >= view.X && p.X < view.X + view.Width && p.Y >= view.Y && p.Y < view.Y + view.Height;
        if (!over)
        {
            _frozenPartial = null;
            return now;
        }
        return _frozenPartial ??= now;
    }

    // A choice answers the question: said to the watchtower as the person's message, through the same send as a typed one.
    private void Choose(string question, string choice, string hit)
    {
        // A choice already queued or with the node takes no second press.
        if (CurrentSend() is not { } send || Presses.PendingOf(ChoiceKey) is not null
            || Volatile.Read(ref _outbox).Any(m => m.Key == ChoiceKey && m.State != OutState.Sent))
        {
            return;
        }
        Enqueue(Answer(question, choice), send, ChoiceKey, hit, $"chat choice {choice}");
    }

    /// <summary>
    /// What a choice says: its words, and the question they answer. Said alone, "Leave it" left the watchtower guessing which
    /// of the things it had listed "it" was (SE1, 2026-10-27).
    /// </summary>
    internal static string Answer(string question, string choice)
    {
        var asked = question.ReplaceLineEndings(" ").Trim();
        return $"{choice} (my answer to: {(asked.Length > 300 ? asked[..299] + "…" : asked)})";
    }

    // The card the next message is about, quoted above the box: its id and title in one or two lines, and a way to drop it.
    private Layout.Node Quote(CardRow card, NodeMark? node) =>
        Layout.Builder.HStack(
                Layout.Builder.Spacer().Bg(Prompt).WFixed(3f).HStar(),
                WrappedProse.Of($"about card {card.Id}{(node is null ? "" : $" · {node.Name}")}: {card.Title}", 12f, Body, QuoteLines).WStar(),
                Layout.Builder.Button("Drop", Layout.ButtonKind.Standard, Detach, UiThemes.Current, hit: new HitResult.ButtonHit("chat:drop-card")))
            .WithGap(8f)
            .Pad(0f, 3f)
            .WStar()
            .HAuto();

    // The design screen the next message is about, above the box: an About chip, the screen's title and a way to drop it.
    private Layout.Node ScreenChip(string title) =>
        Layout.Builder.HStack(
                Layout.Builder.Text("About", 12f, Bright, TextAlign.Center, TextAlign.Center).Pad(8f, 0f).WAuto().HFixed(22f).Bg(Palette.Current.SelectionBg),
                WrappedProse.OneLine(title, 12f, Body, vAlign: TextAlign.Center).WStar().HFixed(22f).Whole(title),
                Layout.Builder.Button("Drop", Layout.ButtonKind.Standard, () => AttachScreen(null), UiThemes.Current, hit: new HitResult.ButtonHit("chat:drop-screen")))
            .WithGap(8f)
            .Pad(0f, 3f)
            .WStar()
            .HAuto();

    /// <summary>How many lines the quoted card takes above the box.</summary>
    internal const int QuoteLines = 2;

    /// <summary>
    /// Set by pilot-tui (PIL1043): Console.Lib's CellLayout paints no <c>Content.TextEditor</c> (the box was a blank row there, and
    /// no field), so in cells the composer is drawn here from the editor's own lines, as a ruled box. The GUI keeps the editor.
    /// </summary>
    public bool Cells { get; set; }

    /// <summary>The columns the cell page has, so a long line is windowed to the caret rather than wrapped past its row.</summary>
    public int CellColumns { get; set; } = 80;

    /// <summary>
    /// The cells the Chat page's own body takes in padding (its gutter each side), which <see cref="CellColumns"/> counts with the page. An
    /// <see cref="Embedded"/> chat has no such padding, so its host adds these to the columns the chat itself has.
    /// </summary>
    internal const int PagePadColumns = (int)(2 * Gutter / 8f);

    private const string ComposerPrompt = "❯ ";
    private Layout.Node? _composerNode;
    private int _composerFirst, _composerStart;

    // The composer in cells: a rule, one row per line the editor holds (up to its cap, windowed around the caret line) after a prompt,
    // and a rule. The editor state still takes the keys; the host puts the terminal's caret where CaretCell says.
    private Layout.Node CellComposer()
    {
        var input = _composer.Input;
        var lines = input.Text.Split('\n');
        var shown = Math.Min(lines.Length, ChatComposer.MaxLines);
        var line = Math.Clamp(input.Line, 0, lines.Length - 1);
        _composerFirst = Math.Clamp(line - shown + 1, 0, lines.Length - shown);
        var width = Math.Max(8, CellColumns - 12 - ComposerPrompt.Length);
        _composerStart = Math.Max(0, input.Column - (width - 1));
        var click = new HitResult.ButtonHit("chat:composer");
        Layout.Node Rule() => Layout.Builder.Text(new string('─', Math.Max(8, CellColumns - 12)), 14f, Palette.Current.Faint)
            .WStar().RowH(16f).Follows(click, _ => FocusComposer());
        var rows = new List<Layout.Node> { Rule() };
        for (var i = 0; i < shown; i++)
        {
            var n = _composerFirst + i;
            var prefix = n == 0 ? ComposerPrompt : new string(' ', ComposerPrompt.Length);
            string text;
            RGBAColor32 color;
            if (lines.Length == 1 && lines[0].Length == 0)
            {
                text = input.Placeholder ?? "";
                color = Dim;
            }
            else
            {
                var from = n == line ? Math.Min(_composerStart, lines[n].Length) : 0;
                text = lines[n][from..];
                text = text.Length > width ? text[..width] : text;
                color = Palette.Current.Bright;
            }
            rows.Add(Layout.Builder.Text(prefix + text, 14f, color).WStar().RowH(16f).Follows(click, _ => FocusComposer()));
        }
        rows.Add(Rule());
        return _composerNode = Layout.Builder.VStack([.. rows]).WStar().HAuto();
    }

    /// <summary>
    /// Where the terminal's caret goes while the box has the keyboard: a cell inside the composer's arranged rows, or null when the
    /// page shows no composer in cells (the GUI, or the box clipped away).
    /// </summary>
    public (int Column, int Row)? CaretCell(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> arranged)
    {
        if (_composerNode is null)
        {
            return null;
        }
        foreach (var a in arranged)
        {
            if (!ReferenceEquals(a.Node, _composerNode))
            {
                continue;
            }
            var input = _composer.Input;
            var row = 1 + Math.Clamp(input.Line - _composerFirst, 0, ChatComposer.MaxLines - 1);
            var column = ComposerPrompt.Length + Math.Max(0, input.Column - _composerStart);
            var b = a.Bounds;
            return b.Height > row + 1 && b.Width > column ? (b.X + column, b.Y + row) : null;
        }
        return null;
    }

    /// <summary>
    /// Where the terminal's caret is parked this frame: the page is Chat, the box has the keyboard and the arranged frame gives
    /// it a cell; null otherwise. Program.cs's draw loop and the tests ask this one method.
    /// </summary>
    public (int Column, int Row)? ParkedCaret(PilotPage page, TextInputFocus focus, System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> arranged)
        => page == PilotPage.Chat && ReferenceEquals(focus.Current, Input) ? CaretCell(arranged) : null;

    /// <summary>Where the terminal's caret is parked while the box of an embedded chat has the keyboard (PIL1151); null otherwise.</summary>
    public (int Column, int Row)? ParkedCaretEmbedded(TextInputFocus focus, System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> arranged)
        => Embedded && ReferenceEquals(focus.Current, Input) ? CaretCell(arranged) : null;

    private void FocusComposer() => Ui.Focus.Focus(_composer.Input);

    /// <summary>
    /// A click on the composer's cell (column, row): the box has the keyboard, and when the cell is on a prompt row the caret goes
    /// to the clicked line and column, undoing the prompt's width and the window the box shows (clamped to the line's end).
    /// </summary>
    public void PlaceComposerCaret(System.Collections.Immutable.ImmutableArray<Layout.ArrangedNode<int>> arranged, int column, int row)
    {
        FocusComposer();
        foreach (var a in arranged)
        {
            if (!ReferenceEquals(a.Node, _composerNode))
            {
                continue;
            }
            var input = _composer.Input;
            var lines = input.Text.Split('\n');
            var shown = Math.Min(lines.Length, ChatComposer.MaxLines);
            var y = row - a.Bounds.Y - 1;
            if (y < 0 || y >= shown)
            {
                return;
            }
            var n = _composerFirst + y;
            var col = Math.Max(0, column - a.Bounds.X - ComposerPrompt.Length) + (n == Math.Clamp(input.Line, 0, lines.Length - 1) ? _composerStart : 0);
            col = Math.Min(col, lines[n].Length);
            var offset = 0;
            for (var i = 0; i < n; i++)
            {
                offset += lines[i].Length + 1;
            }
            input.MoveCaretTo(offset + col, false);
            return;
        }
    }

    /// <summary>
    /// The ink of the stopped-by line: Bright by day; at night the palette's brightest red, Failed (f00000, 4.6:1 on the foot's RowAltBg),
    /// since night's Bright (c80000) is 3.4:1 there and the line is body text, which needs 4.5:1.
    /// </summary>
    internal static RGBAColor32 StoppedInk => ReferenceEquals(Palette.Current, Palette.Night) ? Palette.Night.Failed : Palette.Current.Bright;

    // Stop beside the box: its place is kept at all times, the button drawn only while the page says a turn runs. It reads as pressed only
    // while the press is with the node (dimmed, not clickable, still labelled Stop); Stopping is said only once the page says Stopping.
    private Layout.Node StopSlot()
    {
        var held = Volatile.Read(ref _held);
        Layout.Node content;
        if (held.Working)
        {
            content = Presses.Button(StopKey, StopKey,
                () => held.Stopping
                    ? CardsView<TSurface>.Dead("Stopping…")
                    : Layout.Builder.Button("Stop", Layout.ButtonKind.Standard, () => Stop(), UiThemes.Current, hit: new HitResult.ButtonHit(StopKey)),
                _ => CardsView<TSurface>.Dead("Stop"));
        }
        else
        {
            content = Layout.Builder.Text(" ", 12f, Dim, TextAlign.Center);
        }
        return content.WFixed(StopSlotWidth).HFixed(AboutCard.HeaderButton);
    }

    // How a watchtower that does not run stands, in the node's words and wrapped whole, and Start it now beside them (#2301). Null while it
    // runs. Another node's chat shows the words alone, since a message there starts it. The button is there only where a start can be had
    // (a message would start it too: none while one is under way, with a reboot asked for or on a node that keeps none), and it reads
    // Starting while this page's own press is with the node.
    private Layout.Node? DownRow(Held held)
    {
        if (held.Down is not { } down)
        {
            return null;
        }
        var words = WrappedProse.Of(Pilot.Commands.WatchtowerWords.Sentence(down, Time.GetUtcNow(), PageTime.Zone), DownSize, Palette.Current.Bright);
        var parts = new List<Layout.Node> { words };
        Layout.Node? refusal = null;
        if (Node is null && OnStart is { } start)
        {
            if (down.MessageStarts == true || Presses.PendingOf(StartKey) is not null)
            {
                parts.Add(Presses.Button(StartKey, StartKey,
                        () => Layout.Builder.Button("Start it now", Layout.ButtonKind.Standard, () => StartTower(start), UiThemes.Current, hit: new HitResult.ButtonHit(StartKey), width: StartSlotWidth),
                        _ => CardsView<TSurface>.Dead("Starting…"), doneMark: false)
                    .WFixed(StartSlotWidth).HFixed(AboutCard.HeaderButton));
            }
            refusal = Presses.RefusalLine(StartKey, 12f, Failed, 3);
        }
        var row = Layout.Builder.HStack([.. parts]).WithGap(8f).Align(Layout.CrossAlign.Center).WStar().HAuto();
        return (refusal is null ? row : Layout.Builder.VStack(row, refusal).WithGap(4f).WStar().HAuto()).Pad(12f, 6f).Bg(Marked).WStar().HAuto();
    }

    /// <summary>The width of Start it now, so the words do not move when it reads Starting.</summary>
    internal const float StartSlotWidth = 104f;

    private void StartTower(Func<Task<string?>> start)
    {
        if (Presses.PendingOf(StartKey) is not null)
        {
            return;
        }
        var run = StartTowerAsync(start);
        Track?.Invoke(() => run, "start the watchtower");
    }

    private async Task StartTowerAsync(Func<Task<string?>> start)
    {
        await Presses.PressAsync(StartKey, StartKey, _ => start());
        // The page says how it stands now: read it at once.
        Refresh();
        Changed?.Invoke();
    }

    // The box: DIR.Lib's multi-line editor, and a line saying how it sends.
    private Layout.Node Foot()
    {
        var lines = _composer.Input.LineCount;
        var rows = new List<Layout.Node>();
        if (OnSendAboutCard is not null && Volatile.Read(ref _about) is { } quoted)
        {
            rows.Add(Quote(quoted.Card, quoted.Node));
        }
        if (Volatile.Read(ref _screen) is { } aboutTitle)
        {
            rows.Add(ScreenChip(aboutTitle));
        }
        var box = Cells ? CellComposer() : Layout.Builder.TextEditor(_composer.Input, 14f, colors: Palette.Input, focusOnOpen: true).WStar();
        if (CurrentStop() is not null)
        {
            rows.Add(Layout.Builder.HStack(box.WStar(), StopSlot()).WithGap(8f).WStar().HAuto());
            if (Presses.RefusalLine(StopKey, 12f, Failed, 3) is { } stopRefusal)
            {
                rows.Add(stopRefusal);
            }
        }
        else
        {
            rows.Add(box);
        }
        if (ChatStatus.Line(Volatile.Read(ref _held).Timings) is { } status)
        {
            // How fast it answers, on one line under the box: cut with an ellipsis where the window is narrow, the whole of it on hover.
            var words = status.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Select(w => (Layout.Node)Layout.Builder.Text(w + " ", StatusSize, Dim).WAuto().Selectable())
                .ToArray();
            rows.Add(Layout.Builder.WrapH(words).WithMaxLines(1, ellipsis: true).WStar().RowH(StatusHeight).WithTooltip(status, Layout.DockSide.Top));
        }
        // The model and effort switch and the meter (PIL1859), from the held page only: none with no session on it, and none in a design's chat.
        var heldNow = Volatile.Read(ref _held);
        var under = SwitchRows(heldNow).ToList();
        if (MeterRow(heldNow) is { } meter)
        {
            under.Add(meter);
        }
        if (under.Count > 0 && !Cells)
        {
            // In a terminal the box has a rule under it, and a gap would cost a whole row.
            rows.Add(Layout.Builder.Spacer().RowH(UnderBoxGap));
        }
        rows.AddRange(under);
        if (PendingPicture is { } picture)
        {
            // The picture waits for the next message; one row, the name cut with an ellipsis (whole on hover), Drop beside it.
            var named = $"picture: {picture.Name} ({picture.Bytes.Length / 1024 + 1} KB), sent with the next message";
            rows.Add(Layout.Builder.HStack(
                WrappedProse.OneLine(named, 12f, Body, vAlign: TextAlign.Center).WStar().RowH(24f).Whole(named),
                Layout.Builder.Button("Drop", Layout.ButtonKind.Standard, DropPicture, UiThemes.Current, hit: new HitResult.ButtonHit("chat:drop-picture")).RowH(AboutCard.HeaderButton).WAuto()).WithGap(6f).RowH(AboutCard.HeaderButton));
        }
        var can = !Cells && GetClipboardImage is not null && ResolvePictureTarget().Send is not null ? " · Ctrl+V pastes a picture" : "";
        var hint = (lines > 1 ? $"{lines} lines · Enter sends · Shift+Enter a new line" : "Enter sends · Shift+Enter a new line") + can;
        rows.Add(WrappedProse.OneLine(hint, 10f, Dim).RowH(16f).Whole(hint));
        return Layout.Builder.VStack([.. rows]).Pad(12f, 6f).Bg(FootBg).WStar().HAuto();
    }

    public override bool HandleInput(InputEvent evt) => false;
}
