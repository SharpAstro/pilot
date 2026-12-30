using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>One job as the Background tasks page shows it, every field already in words, as <see cref="FlightLine"/> is.</summary>
internal sealed record JobLine
{
    public required JobRow Row { get; init; }

    /// <summary>Its id, <c>j12</c>.</summary>
    public required string Id { get; init; }

    /// <summary>What it runs: <c>dotnet test src/TianWen.Lib.Tests</c>.</summary>
    public required string Command { get; init; }

    /// <summary>The side a check was put on and why (<see cref="CheckSides"/>), in the words the node wrote; null for a job that is no check and under a fixed max-jobs.</summary>
    public string? Side { get; init; }

    /// <summary>Whom it wakes: the flight and leg its worker flies (<c>TIA1611/parser</c>), the session's name, or a terminal.</summary>
    public required string For { get; init; }

    /// <summary>running, queued, succeeded, failed, cancelled.</summary>
    public required string State { get; init; }

    /// <summary>What it is doing or waits on, or what it came to: its step, its exit, its error; null with none.</summary>
    public string? StateDetail { get; init; }

    /// <summary>When it started, or was handed over for one queued: <c>5m ago</c>.</summary>
    public required string Started { get; init; }

    /// <summary>How long it ran, or has run so far: <c>12m 4s</c>; empty for one still queued.</summary>
    public required string Took { get; init; }

    /// <summary>Whether it ended and its owner was not told yet: a wake that failed shows.</summary>
    public bool Untold { get; init; }

    /// <summary>The node it runs on, when the page merges several; null on a page of one node, this window's.</summary>
    public NodeMark? Node { get; init; }

    /// <summary>What the selection follows: its id, which another node's job may share, so with that node's key before it.</summary>
    public string Key => KeyOf(Node, Id);

    /// <summary>The <see cref="Key"/> of job <paramref name="id"/> on <paramref name="node"/> (null: this window's).</summary>
    public static string KeyOf(NodeMark? node, string id) => node is null or { Here: true } ? id : $"{node.Key}/{id}";

    /// <summary>For the row of a job another node handed over: the key that node's own row of it had, which a card of that node names. Null otherwise.</summary>
    public string? MirrorKey { get; init; }

    /// <summary>Whether this row is the job a jump to <paramref name="key"/> asks for.</summary>
    public bool Is(string key) => Key == key || MirrorKey == key;

    /// <summary>Whether it is running with its process tree frozen.</summary>
    public bool Paused => Row.State == JobState.Running && Row.PausedAt is not null;

    /// <summary>The failures the node read in a still running job's output (<c>1 failed so far (X)</c>); null when it has none or ended.</summary>
    public string? Failing => Row.State == JobState.Running ? Row.FailuresSoFar() : null;

    /// <summary>Whether it may still be cancelled: running or queued.</summary>
    public bool Live => Row.State is JobState.Running or JobState.Queued;

    /// <summary>The line as a dump writes it.</summary>
    public string ToDumpLine() => ToDumpLine(true);

    /// <summary>Whether the detail beside the state is a time ("since 3m ago" on a paused job).</summary>
    private bool DetailIsClock => Row.State == JobState.Running && Row.PausedAt is not null;

    /// <summary>The words of the line the clock counts: when it started, how long it has run, and how long it has been paused.</summary>
    public string ClockWords => $"{Started} | {Took} | {(DetailIsClock ? StateDetail : null)}";

    /// <summary><see cref="ToDumpLine()"/>, or with <paramref name="clock"/> false the line without <see cref="ClockWords"/> (pilot #1443).</summary>
    public string ToDumpLine(bool clock)
    {
        var shown = Failing is { } failing ? $"{State} · {failing}" : State;
        if (StateDetail is { } detail && (clock || !DetailIsClock))
        {
            shown = $"{shown} ({detail})";
        }
        else if (DetailIsClock && Row.PausedByWords() is { Length: > 0 } byWhom)
        {
            // Who and why are not the clock: they stay in the line without it.
            shown = $"{shown} ({byWhom.TrimStart(':', ' ')})";
        }
        return (Node is { } node ? $"{node.Name} | " : "") + string.Join(" | ", new[] { Id, Command, Row.RunsOn is { } runsOn ? $"{For} ({runsOn})" : For, shown }.Concat(clock ? [Started, Took.Length == 0 ? "-" : Took] : [])) + (Side is { } side ? $" | {side}" : "") + (Untold ? " | owner not told" : "");
    }

    /// <summary>The jobs in drawing order: running, then queued in the order they wait, then the ended, last ended first.</summary>
    public static IReadOnlyList<JobLine> Build(IEnumerable<JobRow> jobs, DateTimeOffset now, IEnumerable<LegRow>? legs = null)
    {
        var known = legs as IReadOnlyCollection<LegRow> ?? [.. legs ?? []];
        return Order(jobs.Select(j => From(j, now) with { Side = known.Count == 0 && j.Side is null ? null : CheckSides.Words(j, known) }));
    }

    /// <summary>Lines in drawing order (<see cref="Build"/>'s), several nodes' merged.</summary>
    public static IReadOnlyList<JobLine> Order(IEnumerable<JobLine> lines) =>
        lines.OrderBy(l => l.Row.State switch { JobState.Running => 0, JobState.Queued => 1, _ => 2 })
            .ThenBy(l => l.Row.State == JobState.Queued ? l.Row.QueuedAt ?? l.Row.StartedAt : DateTimeOffset.MinValue)
            .ThenByDescending(l => l.Row.EndedAt ?? l.Row.StartedAt)
            .ToList();

    /// <summary>
    /// <see cref="Order"/>'s comparison, key by key: lists already in that order merge into it (<see cref="Ordered.Merge"/>)
    /// without sorting them again.
    /// </summary>
    internal static readonly IComparer<JobLine> Ordering = Comparer<JobLine>.Create((a, b) =>
    {
        static int Bucket(JobRow j) => j.State switch { JobState.Running => 0, JobState.Queued => 1, _ => 2 };
        static DateTimeOffset Queued(JobRow j) => j.State == JobState.Queued ? j.QueuedAt ?? j.StartedAt : DateTimeOffset.MinValue;
        var c = Bucket(a.Row).CompareTo(Bucket(b.Row));
        if (c == 0) c = Queued(a.Row).CompareTo(Queued(b.Row));
        if (c == 0) c = (b.Row.EndedAt ?? b.Row.StartedAt).CompareTo(a.Row.EndedAt ?? a.Row.StartedAt);
        return c;
    });

    public static JobLine From(JobRow job, DateTimeOffset now) => new()
    {
        Row = job,
        Id = job.Id,
        // A blob stands as its kind and size wherever the command is shown, and the hover keeps the rest whole; a drawn line is cut where it is
        // drawn. "Copy its command" reads the row.
        Command = ScriptText.Collapse(job.Command),
        For = job.Kind == JobKind.Check && job.Flight is { } checkOf ? job.Leg is { } checked_ ? $"{checkOf}/{checked_}'s check" : $"{checkOf}'s check"
            : job.Flight is { } flight ? job.Leg is { } leg ? $"{flight}/{leg}" : flight : job.OwnerName ?? (job.Owner is null ? "a terminal" : job.Owner),
        State = job.State == JobState.Running && job.PausedAt is not null ? "paused" : job.State.ToString().ToLowerInvariant(),
        StateDetail = job.State switch
        {
            JobState.Running when job.PausedAt is { } pausedAt => $"since {SessionLine.Ago(now - pausedAt)}{job.PausedByWords()}",
            JobState.Succeeded => "exit 0",
            JobState.Failed => job.Error ?? (job.ExitCode is { } code ? $"exit {code}" : null),
            JobState.Cancelled => job.Error,
            // A running test job says how far it is before its last line (#263).
            _ => job.ProgressSoFar() is { } done ? job.Step is { } step ? $"{done} · {step}" : done : job.Step,
        },
        Started = SessionLine.Ago(now - (job.State == JobState.Queued ? job.QueuedAt ?? job.StartedAt : job.StartedAt)),
        Took = job.State == JobState.Queued ? "" : job.RanWords(now),
        Untold = job.EndedAt is not null && job.Owner is not null && !job.Told,
    };

    /// <summary>A run's length as the node's wake says it: <c>45s</c>, <c>12m 4s</c>, <c>2h 5m</c>.</summary>
    internal static string Duration(TimeSpan span) => JobQueue.Duration(span);
}

/// <summary>What the Background tasks page shows: the node's jobs, and where they come from.</summary>
internal sealed record JobsScreen(IReadOnlyList<JobLine> Lines, string Source, DateTimeOffset AsOf)
{
    /// <summary>Whether the node's snapshot has come (#518): before it, an empty list is not yet read, and the page says it is loading, not "No …".</summary>
    public bool Read { get; init; } = true;

    /// <summary>The finished jobs In play left out, as the header counts them; null while nothing is hidden.</summary>
    public CountMark? HiddenMark { get; init; }

    /// <summary>What In play left out, named (<c>12 finished hidden</c>); null while nothing is hidden.</summary>
    public string? Hidden => HiddenMark?.Text;

    /// <summary>True while the node is sending the history an in-play snapshot left out, so the page says so in words (no spinner).</summary>
    public bool HistoryComing { get; init; }

    /// <summary>The job a jump opened that In play would have left out, named; null while there is none.</summary>
    public string? Outside { get; init; }

    /// <summary>
    /// The page's counts without what is hidden, each with its icon: the total, then the running (a paused job is not counted running), the paused
    /// and the queued, zero counts left out, as the Flights header leaves them out.
    /// </summary>
    public IReadOnlyList<CountMark> CountMarks
    {
        get
        {
            var paused = Lines.Count(l => l.Paused);
            var running = Lines.Count(l => l.Row.State == JobState.Running) - paused;
            var queued = Lines.Count(l => l.Row.State == JobState.Queued);
            List<CountMark> marks = [new(Lines.Count, Lines.Count == 1 ? "job" : "jobs")];
            marks.AddRange(new[] { CountMark.Of(running, CountIcon.Running), CountMark.Of(paused, CountIcon.Paused), CountMark.Of(queued, CountIcon.Queued) }.Where(m => m.Count > 0));
            return marks;
        }
    }

    /// <summary>The counts in words, without what is hidden: <c>3 jobs · 1 running · 1 queued</c>.</summary>
    public string Counts => string.Join(" · ", CountMarks.Select(m => m.Text));

    /// <summary>
    /// Who holds the queue and for how long, one line per node with a queue (<see cref="JobQueue.HolderLine"/>, the node's name
    /// first when the page merges several); null while no job waits.
    /// </summary>
    public string? Holder
    {
        get
        {
            var lines = Lines.GroupBy(l => l.Node?.Key)
                .Select(g => JobQueue.HolderLine(g.Select(l => l.Row), AsOf) is { } line ? (g.First().Node is { } node ? $"{node.Name}: {line}" : line) : null)
                .OfType<string>()
                .ToList();
            return lines.Count == 0 ? null : string.Join(" · ", lines);
        }
    }

    /// <summary>The header's count, naming what is hidden: <c>3 jobs · 1 running · 12 finished hidden</c>.</summary>
    public string Summary => (Hidden is null ? Counts : $"{Counts} · {Hidden}") + (HistoryComing ? " · finished jobs are coming" : "");

    // While the history is coming the finished rows held are only those the in-play snapshot carried: the hidden count is a count so far (PIL1723 R1.12).
    private string SoFar => HistoryComing ? " so far" : "";

    /// <summary>How many jobs are planned: the queued ones, which the bar's Planned segment counts.</summary>
    public int PlannedCount => PlannedTotal ?? Lines.Count(l => l.Row.State == JobState.Queued);

    /// <summary>The queued count of the whole page a filter took this one from; null on a page nothing filtered.</summary>
    public int? PlannedTotal { get; init; }

    /// <summary>The count of jobs in play on the whole page a filter took this one from; null on a page nothing filtered.</summary>
    public int? InPlayTotal { get; init; }

    /// <summary>The page for <paramref name="choice"/>: In play, Planned (the queued jobs) or all of it (#1894).</summary>
    public JobsScreen For(PlayChoice choice, string? keep = null) => choice switch
    {
        PlayChoice.InPlay => InPlay(keep),
        PlayChoice.Planned => Planned(keep),
        _ => this,
    };

    private bool Recent(JobLine l) => (l.Row.EndedAt ?? l.Row.StartedAt) >= AsOf - PlayFilter.JobsFinished;

    private static bool Queued(JobLine l) => l.Row.State == JobState.Queued;

    /// <summary>
    /// The jobs in play: the running ones, and what finished in the last <see cref="PlayFilter.JobsFinished"/> before
    /// <see cref="AsOf"/>, so a result just in is still seen. A queued job is planned (#1894), not in play.
    /// </summary>
    /// <param name="keep">The key of a row to show whatever its state (a jump to it), which the page says is outside In play.</param>
    public JobsScreen InPlay(string? keep = null)
    {
        bool Moves(JobLine l) => !Queued(l) && (l.Live || Recent(l));
        var kept = Lines.Where(l => Moves(l) || l.Key == keep).ToList();
        var hidden = Lines.Count(l => !Queued(l) && !Moves(l) && l.Key != keep);
        var outside = keep is null ? null : Lines.FirstOrDefault(l => l.Key == keep && !Moves(l));
        return this with
        {
            Lines = kept, HiddenMark = hidden > 0 ? new CountMark(hidden, CountMark.WordsOf(CountIcon.Finished, hidden) + SoFar, CountIcon.Finished) : null,
            PlannedTotal = PlannedCount, InPlayTotal = Lines.Count(Moves),
            Outside = outside is null ? null : $"{outside.Id} is outside In play",
        };
    }

    /// <summary>The planned jobs: the queued ones, in the queue's order.</summary>
    /// <param name="keep">The key of a row to show whatever its state (a jump to it), which the page says is outside Planned.</param>
    public JobsScreen Planned(string? keep = null)
    {
        var kept = Lines.Where(l => Queued(l) || l.Key == keep).ToList();
        var outside = keep is null ? null : Lines.FirstOrDefault(l => l.Key == keep && !Queued(l));
        return this with
        {
            Lines = kept, HiddenMark = null, PlannedTotal = PlannedCount, InPlayTotal = Lines.Count(l => !Queued(l) && (l.Live || Recent(l))),
            Outside = outside is null ? null : $"{outside.Id} is outside Planned",
        };
    }
}

/// <summary>
/// The Background tasks page: every job the node holds (the long runs workers hand it with <c>pilot run</c>), its command,
/// whom it wakes, how it stands and how long it took; the selected job's folder, log and the end of its output beneath,
/// followed while it runs; and Cancel, its session and its log. Generic over the surface, as the flights view is.
/// </summary>
internal sealed class JobsView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    public const string ListId = "jobs";

    private const float RowHeight = 54f;
    private const float Gutter = 16f;

    // Column widths, as they are before a reader drags a divider.
    private const float IdWidth = 70f;
    private const float ForWidth = 170f;
    private const float StateWidth = 220f;
    private const float StartedWidth = 110f;
    private const float TookWidth = 90f;
    private const float NodeWidth = 64f;
    // What a page too narrow for the table leaves the columns that cannot be dropped: their words end in an ellipsis; and the command, which
    // then takes most of the room, by its weight.
    private const float CommandSqueezedWeight = 3f;
    // The least the Command column keeps: its title (about 62 wide at 12 pt) and a cell that is more than an ellipsis. With less, the
    // title ran under the divider that stands on its edge and a cell shrank to a bare "…" under the row's own hit area (PIL1053).
    private const float CommandMin = 70f;
    private const float IdMin = 44f;
    private const float StateMin = 70f;
    private const float NodeMin = 40f;
    // The least the panel is given: the facts of a queued or ended job and the buttons. A running job's panel grows to what its facts
    // need (pid, tree, failures), up to DetailMaxHeight, so they do not scroll by half a line under a page that has the room (owner's
    // screenshot of LE1's j45, 2026-11-11: 300 px for facts that needed some 320, beside an empty table).
    private const float DetailHeight = 300f;
    private const float DetailMaxHeight = 560f;
    private const float FactRowHeight = 20f;
    // The panel's padding, the gap above the buttons and one line of them.
    private const float PanelChrome = 2 * 8f + 8f + 28f;
    // The panel keeps its height while the window has the room; with less to give it, it is not shown, and the table keeps
    // BodyMinHeight before the panel has any, so a header that wrapped onto many lines leaves the table, not a panel past the foot.
    private const float DetailMinHeight = DetailHeight;
    // The table keeps this much; the panel and the table share what is left 3 to 1, so the table's share is clamped up to this where the window is
    // short (a header that wrapped onto many lines) and the panel then stood past the window's foot by what the clamp added. At 3 to 1 the clamp
    // starts below a panel of 3 x this, so a panel at its 300 least is never pushed out of a 600 high window by more than a header's own overflow.
    private const float BodyMinHeight = 110f;
    private const float DetailWeight = 3f;
    private const float FactsColumn = 420f;
    private const float FactLabel = 70f;
    private const float LogLineHeight = 16f;
    private const float TreeRowHeight = 18f;
    private const int TreeRows = 4;

    /// <summary>The selected job's facts, scrolled within the details panel when they are taller than it.</summary>
    private readonly ListScrollController _factsScroll = new() { Mode = ScrollBarMode.Interactive };

    private static RGBAColor32 Ground => Palette.Current.Ground;
    private static RGBAColor32 HeaderBg => Palette.Current.HeaderBg;
    private static RGBAColor32 RowAltBg => Palette.Current.RowAltBg;
    private static RGBAColor32 RowHoverBg => Palette.Current.RowHoverBg;
    private static RGBAColor32 RowFocusBg => Palette.Current.RowFocusBg;
    private static RGBAColor32 RowFocusHoverBg => Palette.Current.RowFocusHoverBg;
    private static RGBAColor32 PanelBg => Palette.Current.PanelBg;
    private static RGBAColor32 LogBg => Palette.Current.LogBg;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Body => Palette.Current.Body;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Faint => Palette.Current.Faint;
    private static RGBAColor32 Running => Palette.Current.Flying;
    private static RGBAColor32 Queued => Palette.Current.Held;
    private static RGBAColor32 Succeeded => Palette.Current.Landed;
    private static RGBAColor32 Failed => Palette.Current.Failed;

    /// <summary>
    /// A button that ends something. Its label is Bright: 5.3:1 on it and 4.8:1 on its hover, both AA (4.5:1) for 12 px text.
    /// The hover only lightens it a little: a lighter red took the label below AA.
    /// </summary>
    internal static RGBAColor32 Danger => Palette.Current.Danger;
    internal static RGBAColor32 DangerHover => Palette.Current.DangerHover;
    internal static RGBAColor32 DangerLabel => Bright;
    private static RGBAColor32 MenuBg => Palette.Current.MenuBg;

    /// <summary>How often the selected job's log is read again.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(2);

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll, _factsScroll, _logScroll];

    /// <summary>The page's table: its columns' widths, which a drag on a title's divider changes and the GUI keeps.</summary>
    public ListTable Table { get; } = new("jobs");
    private readonly ListScrollController _logScroll = new() { Mode = ScrollBarMode.Interactive, Anchor = ScrollAnchor.Bottom };
    private int _count;

    // The selected job's log as last read, and the loop following it.
    // The followed job's log, as one immutable record swapped whole: the follow writes it on the pool, the render thread
    // reads what it finds, and neither waits on the other. A read for a job no longer followed is dropped.
    private sealed record Followed(string? For, JobLog? Log, string? Problem);

    private Followed _followed = new(null, null, null);
    private CancellationTokenSource? _following;

    // A row's right-click menu, hung where the press was.
    private readonly DropdownMenuState<string> _menu = new();
    private RectF32 _menuAt;

    /// <summary>Whether there is a node to command: a snapshot file has none, and shows no Cancel.</summary>
    public bool CanCommand { get; set; }

    /// <summary>Whether this user may command a node's rows (its own, or one it holds a grant for); null: every row.</summary>
    public Func<NodeMark?, bool>? CanSteer { get; set; }

    /// <summary>Pairs this machine with a node, as the Fleet page's Pair does: the pill that stands where Cancel would on a watch-only row.</summary>
    public Func<NodeMark, Task<string?>>? OnConnect { get; set; }

    // Asks for a grant through the press helper: the Pair button reads "asking…" until the grant answers; a refusal is said beside the job's buttons.
    private void AskGrant(JobLine line, NodeMark node) =>
        _ = OnConnect is { } connect ? Presses.PressAsync(line.Key, $"job:{line.Row.Id}:connect", _ => connect(node), say: why => $"pairing with {node.Name} refused: {why}") : Task.CompletedTask;

    /// <summary>Whether <paramref name="line"/>'s job is on this window's node, the one whose files a path on it names.</summary>
    private static bool IsHere(JobLine line) => line.Node is null or { Here: true };

    private NodeMark? WatchOnly(JobLine line) => line.Node is { Here: false } node && CanSteer?.Invoke(node) == false ? node : null;

    // What a press of a job's button is doing, by the line's key (node and id): working with the node, taken, or refused in its words.
    internal Presses Presses { get; } = new();

    // The word the row says for the press the node took (cancelling, pausing, resuming) and the state it was pressed in, by the line's key:
    // it stands until a read shows the job in another state, or the taken mark lapses.
    private System.Collections.Immutable.ImmutableDictionary<string, (string Word, string Was)> _doing =
        System.Collections.Immutable.ImmutableDictionary.Create<string, (string, string)>(StringComparer.Ordinal);

    /// <summary>
    /// Cancels a job: the node's <c>cancel-job</c>. Each of the four callbacks answers with the node's refusal in its words, or null
    /// when the node took it; the view says working at once, the row's new state when it was taken, and the refusal beside the buttons.
    /// </summary>
    public Func<JobRow, Task<string?>>? OnCancel { get; set; }

    /// <summary>Freezes a running job: the node's <c>pause-job</c>.</summary>
    public Func<JobRow, Task<string?>>? OnPause { get; set; }

    /// <summary>Thaws a paused job: the node's <c>resume-job</c>.</summary>
    public Func<JobRow, Task<string?>>? OnResume { get; set; }

    /// <summary>
    /// The job whose Cancel was pressed and waits on its confirm: a cancel ends a run that may have taken hours, so one press
    /// only asks, and the detail's buttons become the question until it is answered or another job is picked.
    /// </summary>
    private string? _confirmCancel;

    /// <summary>Kills a running job's whole process tree at once: the node's <c>cancel-job</c> with its <c>force</c> arg.</summary>
    public Func<JobRow, Task<string?>>? OnForceCancel { get; set; }

    /// <summary>The job whose Force cancel… was pressed and waits on its own question, as <see cref="_confirmCancel"/>. Both hold the line's
    /// Key (node and id), not the job id: two nodes' lists share one page, and each can have a j14 (review of #357).</summary>
    private string? _confirmForce;

    /// <summary>Opens the session a job wakes (its transcript, on the Sessions page); null where there is none to open.</summary>
    public Action<JobRow>? OnSession { get; set; }

    /// <summary>Opens a web page: a job's CI run.</summary>
    public Action<string>? OnOpen { get; set; }

    /// <summary>Opens a file or a folder of this node: a job's log, its folder. Null in a window on a node of another machine.</summary>
    public Action<OwnPath>? OnOpenPath { get; set; }

    /// <summary>Puts text on the clipboard; the row menu's Copy entries. Null where the host has no clipboard.</summary>
    public Action<string>? CopyText { get; set; }

    /// <summary>
    /// Reads the end of a job's log: the node's job log route, given the node the job is on (null is this window's) and its id.
    /// The node is the one the follow started on, so a later selection cannot redirect a read in flight.
    /// </summary>
    public Func<NodeMark?, string, CancellationToken, Task<JobLog>>? LoadLog { get; set; }

    /// <summary>Called when the log shown changed, from whichever thread: the host redraws.</summary>
    public Action? Changed { get => Presses.Changed; set => Presses.Changed = value; }

    /// <summary>The header's ? card: which pilot this is and where its things are.</summary>
    public AboutCard? About { get; set; }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The window's node selection, whose pills the header shows while there is more than one node.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The window's In play / Everything choice, whose pills sit beside the node pills; null shows everything, as a capture does.</summary>
    public PlayFilter? Play { get; set; }

    /// <summary>The node of the selected job, the one a command on it (Cancel) goes to; null is this window's.</summary>
    public NodeMark? FollowingNode { get; private set; }

    // The job a jump selected, shown whatever In play says until the selection moves off it; and the keys the last frame showed, in order.
    private string? _pinned;
    private IReadOnlyList<string> _shown = [];

    /// <summary>The keys of the jobs the last frame showed, in the order it showed them (the clicked sort's).</summary>
    internal IReadOnlyList<string> Shown => _shown;

    /// <summary>The selected job's index, or -1.</summary>
    public int Selected => ListCursor.ListId == ListId && ListCursor.IsOpen ? ListCursor.Index : -1;

    /// <summary>Puts the selection on <paramref name="job"/>'s row of <paramref name="screen"/>, as a click on it does.</summary>
    public void Select(JobsScreen screen, JobLine job)
    {
        // A job that is done is shown too, whatever In play says, until the selection moves off it.
        _pinned = job.Key;
        // The index is into the rows the page shows, so into the jobs in play while it shows only those.
        if (Play is { Choice: not PlayChoice.Everything } play)
        {
            screen = screen.For(play.Choice, _pinned);
        }
        screen = screen with { Lines = Table.Order(screen.Lines, l => l.Node?.Name ?? "", SortKeys) };
        _shown = [.. screen.Lines.Select(l => l.Key)];
        var index = screen.Lines.ToList().FindIndex(l => l.Key == job.Key);
        if (index >= 0)
        {
            ListCursor.Open(ListId, index, screen.Lines.Count);
            _count = screen.Lines.Count;
            _reveal = job.Key;
            _revealLaidOut = false;
        }
    }

    // The job a jump selected, to scroll to once the list it is in has been laid out; and the rows of the last tree built.
    private string? _reveal;
    private bool _revealLaidOut;
    private int _laidOutRows;

    /// <summary>A step of the person's own ends a jump's pending scroll.</summary>
    protected override void CursorMoved(int index) => _reveal = null;

    /// <summary>The list's own viewport, as last laid out: what a jump's row is brought into.</summary>
    internal RectF32 ListViewport => _scroll.Viewport;

    // The rows are all one height (RowHeight), so the list's extent says where each one stands, in pixels or in cells. The frame that
    // applied a jump has not been laid out yet, so the scroll asks for one more frame, once: a list that is still not laid out then, or
    // that no longer holds the row, ends the jump, since a frame that asks for the next one without end is a busy redraw.
    private void Reveal(JobsScreen screen)
    {
        if (_reveal is not { } want)
        {
            return;
        }
        var index = screen.Lines.ToList().FindIndex(l => l.Key == want);
        if (index >= 0 && !_revealLaidOut)
        {
            _revealLaidOut = true;
            Changed?.Invoke();
            return;
        }
        _reveal = null;
        if (index >= 0 && _scroll.TotalAtoms > 0 && _laidOutRows > 0)
        {
            var row = (float)_scroll.TotalAtoms / _laidOutRows;
            _scroll.RevealExtent(index * row, (index + 1) * row);
        }
    }

    /// <summary>The open row menu's entries, in order; empty while it is shut.</summary>
    public IReadOnlyList<DropdownItem<string>> MenuItems => _menu.IsOpen ? _menu.Items : [];

    /// <summary>The selected job's log as last read, or null before the first read.</summary>
    public JobLog? Log => Volatile.Read(ref _followed).Log;

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true } || _menu.IsOpen;

    public void Render(JobsScreen screen, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        Table.PageWidth = Scale.ToDesignX(bounds.Width);
        NoteHeight(bounds);
        RenderLayout(Tree(screen), bounds);
    }

    /// <summary>
    /// The page as a tree: what <see cref="Render"/> paints on pixels, and what pilot-tui arranges in terminal cells (the
    /// selection, the buttons and their callbacks the same).
    /// </summary>
    internal Layout.Node Tree(JobsScreen screen, float? width = null)
    {
        // pilot-tui gives the page's width in design units (Render sets it from its bounds), so the table is fitted to the page and not run past its edge, where the State column fell off the page when the For you bar was docked beside it (PIL1262).
        if (width is { } room)
        {
            Table.PageWidth = room;
        }
        UsePalette(Night);
        if (_pinned is not null && !(Selected >= 0 && Selected < _shown.Count && _shown[Selected] == _pinned))
        {
            _pinned = null;
        }
        if (Play is { Choice: not PlayChoice.Everything } play)
        {
            screen = screen.For(play.Choice, _pinned);
        }
        // The job selected before, found again by its key: it keeps the selection wherever a sort puts it, and a job a jump opened keeps it
        // when another starts above, so what is read and cancelled stays the job that was asked for.
        var kept = (Table.Sort is not null || _pinned is not null) && Selected >= 0 && Selected < _shown.Count ? _shown[Selected] : null;
        screen = screen with { Lines = Table.Order(screen.Lines, l => l.Node?.Name ?? "", SortKeys) };
        if (kept is not null && screen.Lines.Count > 0 && screen.Lines.ToList().FindIndex(l => l.Key == kept) is >= 0 and var moved)
        {
            ListCursor.Open(ListId, moved, screen.Lines.Count);
        }
        if (screen.Lines.Count == 0)
        {
            ListCursor.Close();
        }
        else if (!ListCursor.IsOpen || _count != screen.Lines.Count)
        {
            ListCursor.Open(ListId, Math.Clamp(ListCursor.Index, 0, screen.Lines.Count - 1), screen.Lines.Count);
        }
        _count = screen.Lines.Count;
        var selected = Selected >= 0 && Selected < screen.Lines.Count ? screen.Lines[Selected] : null;
        _shown = [.. screen.Lines.Select(l => l.Key)];
        Reveal(screen);
        _laidOutRows = screen.Lines.Count;
        Follow(selected);
        return Build(screen, selected);
    }

    /// <summary>Follows <paramref name="line"/>'s log, reading it every <see cref="Every"/>; another, or none, stops the last.</summary>
    private void Follow(JobLine? line)
    {
        // Followed by its key, as two nodes' jobs may share an id; read by its id, from its node.
        var key = line?.Key;
        if (key == Volatile.Read(ref _followed).For)
        {
            return;
        }
        FollowingNode = line?.Node;
        _following?.Cancel();
        _following?.Dispose();
        _following = null;
        Volatile.Write(ref _followed, new Followed(key, null, null));
        _logScroll.ScrollToEnd();
        // A mirror row's log is on its peer, and a check on CI has none (PIL987): nothing here to read or follow.
        if (line is { Row.IsMirror: false, Row.IsOnCi: false } && LoadLog is { } load)
        {
            var following = _following = new CancellationTokenSource();
            // Started on the pool: Follow runs from Tree, on the render thread, and the first read found the node's client there.
            _ = Task.Run(() => FollowAsync(line.Key, line.Node, line.Id, load, following.Token));
        }
    }

    /// <summary>Whether two reads of a job's log say the same of its processes: a tree that grew or a job that got stuck redraws the page too.</summary>
    private static bool SameProcesses(JobLog was, JobLog now) =>
        was.Pid == now.Pid && was.Stuck == now.Stuck && (was.Tree ?? []).AsSpan().SequenceEqual(now.Tree ?? []);

    private async Task FollowAsync(string key, NodeMark? node, string jobId, Func<NodeMark?, string, CancellationToken, Task<JobLog>> load, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var log = await load(node, jobId, cancellationToken).ConfigureAwait(false);
                var was = Volatile.Read(ref _followed);
                var changed = was.For == key && (was.Log is null || was.Log.Length != log.Length || was.Problem is not null || !SameProcesses(was.Log, log));
                // Kept only while this job is still the one followed: a swap that lost to a newer follow is dropped.
                if (was.For == key)
                {
                    Interlocked.CompareExchange(ref _followed, new Followed(key, log, null), was);
                }
                if (changed)
                {
                    Changed?.Invoke();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Any failure, whatever its type, is shown and retried: an HttpClient timeout is a TaskCanceledException that is not
                // this follow's own cancellation, and a read that ends the follow silently leaves the box at "reading…" for good.
                var was = Volatile.Read(ref _followed);
                var changed = was.For == key && was.Problem != ex.Message;
                if (was.For == key)
                {
                    Interlocked.CompareExchange(ref _followed, was with { Problem = ex.Message }, was);
                }
                if (changed)
                {
                    Changed?.Invoke();
                }
            }
            try
            {
                await Task.Delay(Every, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Opens <paramref name="line"/>'s menu where it was right-clicked, the row selected: Cancel while it may be, its session,
    /// its log and folder, and its id, command and log path to copy.
    /// </summary>
    public void OpenMenu(JobLine line, int index, PointerPress at)
    {
        ListCursor.MoveTo(index);
        var job = line.Row;
        var items = new List<DropdownItem<string>>();
        if (CanCommand && line.Live && WatchOnly(line) is { } watchedItem)
        {
            items.Add(new DropdownItem<string>(SessionsView<TSurface>.SteerHint(watchedItem), "connect") { OnChoose = () => AskGrant(line, watchedItem) });
        }
        else if (CanCommand && line.Live && OnCancel is { } cancel)
        {
            if (line.Paused && OnResume is { } resume)
            {
                items.Add(new DropdownItem<string>("Resume", "resume") { OnChoose = () => Press(line, "resume", resume) });
            }
            else if (!line.Paused && job.State == JobState.Running && OnPause is { } pause)
            {
                items.Add(new DropdownItem<string>("Pause", "pause") { OnChoose = () => Press(line, "pause", pause) });
            }
            items.Add(new DropdownItem<string>("Cancel…", "cancel") { OnChoose = () => { _confirmForce = null; _confirmCancel = line.Key; } });
            if (job.State == JobState.Running && OnForceCancel is not null)
            {
                items.Add(new DropdownItem<string>("Force cancel…", "force-cancel") { OnChoose = () => { _confirmCancel = null; _confirmForce = line.Key; } });
            }
        }
        if (job.Owner is not null && OnSession is { } session)
        {
            items.Add(new DropdownItem<string>("Its session", "session") { OnChoose = () => session(job) });
        }
        // A mirror's log and folder are on the machine the job runs on.
        if (OnOpenPath is { } open && IsHere(line) && !job.IsMirror)
        {
            items.Add(PlaneLink.MenuItem("Open its log", "log", job.LogPath, line.Node, open));
            items.Add(PlaneLink.MenuItem("Open its folder", "folder", job.Cwd, line.Node, open));
        }
        if (CopyText is { } copy)
        {
            items.Add(new DropdownItem<string>($"Copy {job.Id}", "copy-id") { OnChoose = () => copy(job.Id) });
            items.Add(new DropdownItem<string>("Copy its command", "copy-command") { OnChoose = () => copy(job.Command) });
            if (!job.IsMirror)
            {
                items.Add(new DropdownItem<string>("Copy its log's path", "copy-log") { OnChoose = () => copy(PlainText.Row(job.LogPath)) });
            }
        }
        if (items.Count == 0)
        {
            return;
        }
        _menu.Items = [.. items];
        // Hung where the press was, a point: the menu is as wide as its widest entry, measured, and kept on screen.
        _menuAt = new RectF32(at.X, at.Y, 0f, 0f);
        _menu.IsOpen = true;
    }

    public override bool HandleInput(InputEvent evt) => evt is InputEvent.KeyDown key && HandleListKey(key.Key, key.Modifiers);

    internal Layout.Node Build(JobsScreen screen, JobLine? selected)
    {
        var parts = new List<Layout.Node> { Header(screen), Main(screen).HStar(1f, BodyMinHeight) };
        // A question asked about one job does not follow the selection to another, nor outlive the job's run.
        if (_confirmCancel is { } asked && (selected is not { Live: true } || selected.Key != asked))
        {
            _confirmCancel = null;
        }
        if (_confirmForce is { } forceAsked && (selected is not { Row.State: JobState.Running } || selected.Key != forceAsked))
        {
            _confirmForce = null;
        }
        if (selected is not null)
        {
            parts.Add(Details(selected));
        }
        var page = WhenShort(Layout.Builder.VStack([.. parts]).Bg(Ground).Stretch());
        page = WithPageSelection(page);
        page = About?.Over(page) ?? page;
        return _menu.IsOpen ? Layout.Builder.Overlay(page, Layout.Builder.Dropdown(_menuAt, _menu, 13f, Bright, MenuBg, RowFocusBg)) : page;
    }

    // Each job row's node, kept across frames while what its build reads stands (DIR.Lib KeptRows, as SessionsView): a repeat frame builds and measures only the
    // rows whose key changed.
    private readonly KeptRows<string, RowKey> _kept = new();
    private readonly ColumnsShape _shape = new();

    /// <summary>The legs the window knows (<see cref="PilotChrome{TSurface}.Legs"/>): the leg a job is for says what it is for, its state and its flight.</summary>
    public LegBook Legs { get; set; } = LegBook.Empty;

    /// <summary>How many job rows were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _kept.Builds;

    private sealed record RowKey(JobLine Line, int Index, bool Selected, bool Marked, string Columns, Same Palette, Same Theme, string? Doing, string? Stuck, LegTip? Leg);

    // The counts are icons as the Flights header's are (#1922); that the finished jobs are still coming is said in words on the source line, which
    // an icon cannot say.
    private Layout.Node Header(JobsScreen screen) =>
        TopBar.Build(new PageHeader("Background tasks")
        {
            Counts = screen.Counts,
            CountMarks = screen.CountMarks,
            Hidden = screen.Hidden,
            HiddenMark = screen.HiddenMark,
            HiddenAction = "jobs:play-all",
            Planned = new PlannedSegment(screen.PlannedCount),
            Source = PageHeader.SourceLine(screen.Source, screen.AsOf, Joined(screen.Outside, screen.HistoryComing ? "finished jobs are coming" : null)),
        }, new TopBarParts(Nodes, Play, Autopilot, About, Night));

    private static string? Joined(params string?[] parts) => parts.OfType<string>().ToList() is { Count: > 0 } said ? string.Join(" · ", said) : null;

    private Layout.Node Main(JobsScreen screen)
    {
        if (screen.Lines.Count == 0)
        {
            if (screen.Read && !screen.HistoryComing && Play is { } play && play.Choice == PlayChoice.InPlay && screen.PlannedCount > 0)
            {
                var queued = screen.PlannedCount;
                return EmptyState.Choice($"Nothing is in play; {queued} {(queued == 1 ? "job is" : "jobs are")} planned", "Show Planned", "jobs:show-planned", play.ShowPlanned, Palette.Current);
            }
            if (screen.Read && Play is { } planning && planning.Choice == PlayChoice.Planned)
            {
                return screen.InPlayTotal is > 0 and var running
                    ? EmptyState.Choice($"Nothing is planned; {running} {(running == 1 ? "job is" : "jobs are")} in play", "Show In play", "jobs:show-in-play", planning.ShowInPlay, Palette.Current)
                    : Layout.Builder.Text("Nothing is planned: no job waits in the queue. Everything, above, shows all", 16f, Dim, TextAlign.Center).Selectable().Stretch();
            }
            return Layout.Builder.Text(EmptyState.Line(screen.Read, screen.Source, screen.HistoryComing ? "No job in play yet: the finished ones are coming from the node" : screen.Hidden is null ? "No jobs yet: a worker hands one over with pilot run -- <command>" : "No job in play: Everything, above, shows the finished"), 16f, Dim, TextAlign.Center).Selectable().Stretch();
        }

        var marked = screen.Lines.Any(l => l.Node is not null);
        var columns = Table.Fit(Columns(marked));
        var rows = new Layout.Node[screen.Lines.Count];
        var shape = _shape.Of(columns, Table.Saved);
        var palette = new Same(Palette.Current);
        var theme = new Same(UiThemes.Current);
        for (var i = 0; i < rows.Length; i++)
        {
            var line = screen.Lines[i];
            var selected = i == Selected;
            // Everything Row reads: the line, its place (parity, selection), the columns, the palette, and the words the view adds to it (what it is
            // doing, the stuck word of the followed log). The handlers read state when they run.
            var key = new RowKey(line, i, selected, marked, shape, palette, theme, DoingOf(line), line.Row.State == JobState.Running ? StuckOf(line) : null, Legs.Find(line));
            var at = i;
            rows[i] = _kept.Row(line.Key, key, _ => Row(line, at, marked, columns, key.Leg));
        }
        _kept.EndFrame();

        var table = new List<Layout.Node>();
        if (screen.Holder is { } holder)
        {
            table.Add(WrappedProse.OneLine(holder, 13f, Queued).RowH(24f));
        }
        table.Add(Table.Header(columns, Scale));
        table.Add(Layout.Builder.VStack(rows).WithScroll(_scroll).Stretch().ListOf(ListCursor, ListId));
        return Layout.Builder.VStack([.. table])
            .Pad(Gutter, 8f)
            .Stretch();
    }

    /// <summary>The page's columns, header and rows both over them: Node only while the page merges several nodes.</summary>
    private static IReadOnlyList<ListColumn> Columns(bool marked)
    {
        var columns = new List<ListColumn>
        {
            Sorted(ListColumn.Fixed("Job", IdWidth, IdMin)),
            Sorted(ListColumn.Star("Command", CommandMin, CommandMin, CommandSqueezedWeight)),
            Sorted(ListColumn.Fixed("For", ForWidth)),
            Sorted(ListColumn.Fixed("State", StateWidth, StateMin)),
            Sorted(ListColumn.Optional("Started", StartedWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Took", TookWidth), descendingFirst: true),
        };
        if (marked)
        {
            columns.Insert(0, Sorted(ListColumn.Fixed("Node", NodeWidth, NodeMin)));
        }
        return columns;
    }

    // A column that sorts by a click on its title, as its squeezed form does.
    private static ListColumn Sorted(ListColumn column, bool descendingFirst = false) =>
        column with
        {
            Sortable = true,
            DescendingFirst = descendingFirst,
            Squeezed = column.Squeezed is { } squeezed ? Sorted(squeezed, descendingFirst) : null,
        };

    // What each column sorts by: the id as its number, the state in the page's own order, the times as times.
    private static readonly IReadOnlyDictionary<string, Func<JobLine, object?>> SortKeys = new Dictionary<string, Func<JobLine, object?>>(StringComparer.Ordinal)
    {
        ["Node"] = l => l.Node?.Name ?? "",
        ["Job"] = l => (int.TryParse(l.Id.AsSpan().TrimStart('j'), out var n) ? n : int.MaxValue, l.Id),
        ["Command"] = l => l.Command,
        ["For"] = l => l.For,
        ["State"] = l => (l.Row.State switch { JobState.Running => 0, JobState.Queued => 1, _ => 2 }, l.State),
        ["Started"] = l => l.Row.State == JobState.Queued ? l.Row.QueuedAt ?? l.Row.StartedAt : l.Row.StartedAt,
        ["Took"] = l => l.Row.State == JobState.Queued ? TimeSpan.Zero : l.Row.RanAwake(DateTimeOffset.UtcNow),
    };

    private static Layout.Node Top(Layout.Node content) => ListTable.Top(content);

    private static RGBAColor32 ColorOf(JobState state) =>
        state switch { JobState.Running => Running, JobState.Queued => Queued, JobState.Succeeded => Succeeded, JobState.Failed => Failed, _ => Dim };

    private Layout.Node Row(JobLine line, int index, bool marked, IReadOnlyList<ListColumn> columns, LegTip? leg)
    {
        var ended = !line.Live;
        var color = line.Paused ? Queued : ColorOf(line.Row.State);
        // Only the followed job's log is read, so only it can say it is stuck; the word, in amber, is what the person acts on.
        var stuck = line.Row.State == JobState.Running ? StuckOf(line) : null;
        var cells = new List<Layout.Node>
        {
            Top(Layout.Builder.Text(line.Id, 15f, ended ? Dim : Bright).Selectable()),
            // A mirror row says where its job runs and its id there under the command (JobRow.RunsOn, the one wording): the Command column is the one a
            // narrow page never drops, so the mark is seen at every width; the whole of it, and how to read it there, on hover.
            line.Row.RunsOn is { } runsOn
                ? Top(Layout.Builder.VStack(
                    Layout.Builder.Text(ScriptText.CutLine(line.Command), 14f, ended ? Dim : Body).Selectable().Whole(line.Command).RowH(22f),
                    Layout.Builder.Text(runsOn, 11f, Dim).Selectable().WithTooltip($"{runsOn}: pilot job {line.Row.RemoteId} --node {line.Row.Node}").RowH(18f)))
                : ScriptReviewWords.MarkOf(line.Row.Review) is { } reviewed
                    // The review's mark under the command (#224): a glyph and a word in ink that reads on every row background, then the line and reason;
                    // it ends in an ellipsis in a narrow column and the whole of it is on hover.
                    ? Top(Layout.Builder.VStack(
                        Layout.Builder.Text(ScriptText.CutLine(line.Command), 14f, ended ? Dim : Body).Selectable().Whole(line.Command).RowH(22f),
                        ReviewMarkLine(reviewed).RowH(18f)))
                    : Top(Layout.Builder.Text(ScriptText.CutLine(line.Command), 14f, ended ? Dim : Body).Selectable().Whole(line.Command)),
            Top(Layout.Builder.Text(line.For, 13f, Dim).Selectable().WithLegTip(line.For, leg)),
            Layout.Builder.VStack(
                DoingOf(line) is { } doing
                    ? Layout.Builder.Text(doing, 14f, Queued).Selectable().RowH(22f)
                    : line.Failing is { } failing
                        ? Layout.Builder.Text($"{line.State} · {failing}", 14f, Failed).Selectable().RowH(22f)
                        : Layout.Builder.Text(line.Untold ? $"{line.State} · owner not told" : line.State, 14f, line.Untold ? Queued : color).Selectable().RowH(22f),
                // The state column can be narrower than the stuck line: it ends in an ellipsis and says the whole of it on hover.
                (stuck is null ? Layout.Builder.Text(line.StateDetail ?? "", 11f, Dim).Selectable().Whole(line.StateDetail) : Layout.Builder.Text(stuck, 11f, Queued).Selectable().WithTooltip(stuck)).RowH(18f)),
            Top(Layout.Builder.Text(line.Started, 13f, Dim).Selectable()),
            Top(Layout.Builder.Text(line.Took, 13f, ended ? Dim : Body).Selectable().Whole(line.Took)),
        };
        if (marked)
        {
            cells.Insert(0, Top(Layout.Builder.Text(line.Node?.Name ?? "", 13f, ended ? Dim : Body).Selectable().Whole(line.Node?.Name)));
        }
        var row = Table.Row(columns, Layout.Builder.Spacer().Bg(color), cells)
            .RowH(RowHeight)
            .BgHover(RowHoverBg)
            .BgFocus(RowFocusBg)
            .BgFocusHover(RowFocusHoverBg)
            .Clickable(new HitResult.ListItemHit(ListId, index), _ => ListCursor.MoveTo(index))
            .WithContextMenu(at => OpenMenu(line, index, at))
            // The same brief as the Home chip (#258), which names the pid of a running job (the row's hover said only that before).
            .WithTooltip(ChipBrief.Text(ChipBrief.Job(line)));
        // The selection stated as a background too: a terminal paints no focus of its own, and on pixels it is the focus colour.
        return index == Selected ? row.Bg(RowFocusBg) : (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    /// <summary>The colour a review's mark is drawn in: its state's colour, mixed toward the page's ink until it reads at 4.5:1 on every background a row is drawn on.</summary>
    internal static RGBAColor32 ReviewInk(ReviewKind kind)
    {
        var ink = kind switch { ReviewKind.Run => Succeeded, ReviewKind.Refused => Failed, _ => Queued };
        foreach (var ground in new[] { Ground, RowAltBg, RowHoverBg, RowFocusBg, RowFocusHoverBg })
        {
            ink = Contrast.Readable(ink, ground, Bright);
        }
        return ink;
    }

    /// <summary>The review's one line on a job row: <c>✕ refused · line 3: why</c>; a run says only <c>✓ reviewed</c>. The whole text is on hover.</summary>
    internal static Layout.Node ReviewMarkLine(ReviewMark mark)
    {
        var text = mark.Kind == ReviewKind.Run ? $"{mark.Glyph} {mark.Word}" : $"{mark.Glyph} {mark.Word} · {mark.Brief}";
        return Layout.Builder.Text(text, 11f, ReviewInk(mark.Kind)).Selectable().WithTooltip($"{mark.Glyph} {mark.Word}: {mark.Brief}");
    }

    /// <summary>The facts a job's review adds to its detail: the verdict, the line, the reason, the evidence it relied on and the tokens (wrapped, never cut).</summary>
    private static IEnumerable<Layout.Node> ReviewFacts(ScriptReviewRow review, ReviewMark mark)
    {
        yield return Fact("review", $"{mark.Glyph} {ScriptReviewWords.Verdict(review, mark)}", ReviewInk(mark.Kind), whole: true);
        if (review.OverruledBy is { } by)
        {
            yield return Fact("overruled", $"by {by}{(review.OverruledAt is { } at ? $" at {at.ToLocalTime():yyyy-MM-dd HH:mm}" : "")}", Queued, whole: true);
        }
        if (ScriptReviewWords.ReadFiles(review).ToArray() is { Length: > 0 } read)
        {
            // The script file the review read (#2128), wrapped so a long path is all there.
            // Beside its label, as the other facts are: a grid, so the paths are measured at the width their column has (as PullRequestLink.Wrapped).
            // The label in a stack of its own, at the top: a text stretched to the height of a wrapped value is centred in it, a line below the path's first.
            yield return Layout.Builder.Grid(2, Layout.Builder.VStack(Label("read").Selectable().WStar()), WrappedProse.Lines(read, 12f, Body).HAuto())
                .WithColumns(Layout.Sizing.Fixed(FactLabel), Layout.Sizing.Star())
                .WithAutoRows()
                .WStar()
                .HAuto().HClamp(FactRowHeight);
        }
        var refused = ScriptReviewWords.RefusedOf(review);
        foreach (var one in refused.Take(ScriptReviewWords.MaxRefused))
        {
            yield return WrappedFact("line", $"{one.Line}: {ScriptText.CutLine(one.LineText)}", Body);
            if (one.Reason is { Length: > 0 } why)
            {
                yield return WrappedFact("reason", ScriptText.Collapse(why), Body);
            }
        }
        if (refused.Count > ScriptReviewWords.MaxRefused)
        {
            yield return WrappedFact("lines", ScriptReviewWords.MoreRefused(refused.Count - ScriptReviewWords.MaxRefused), Body);
        }
        if (refused.Count == 0 && review.Reason is { Length: > 0 } reason)
        {
            yield return WrappedFact("reason", ScriptText.Collapse(reason), Body);
        }
        if (review.EvidenceLines is { Length: > 0 } evidence)
        {
            // One paragraph a line, each wrapped: an evidence line is a line of the script, whose own breaks are kept.
            yield return Layout.Builder.VStack(Label("evidence").Selectable().RowH(20f), WrappedProse.Lines(evidence.Select(ScriptText.Collapse).ToArray(), 12f, Dim).HAuto()).HAuto();
        }
        if (ScriptReviewWords.Bounded(review.Decoded, ScriptReviewWords.MaxRowFiles, "decoded files").ToArray() is { Length: > 0 } decoded)
        {
            yield return Layout.Builder.VStack(Label("decoded").Selectable().RowH(20f), WrappedProse.Lines(decoded, 12f, Body).HAuto()).HAuto();
        }
        if (ScriptReviewWords.Bounded(review.NotRead, ScriptReviewWords.MaxNotRead, "things not read").ToArray() is { Length: > 0 } notRead)
        {
            yield return Layout.Builder.VStack(Label("not read").Selectable().RowH(20f), WrappedProse.Lines(notRead, 12f, Body).HAuto()).HAuto();
        }
        if (review.Tokens is { } tokens)
        {
            yield return Fact("tokens", tokens.ToString(System.Globalization.CultureInfo.InvariantCulture), Dim);
        }
    }

    /// <summary>The followed log of <paramref name="line"/>'s job, or null while another job is followed or none was read yet.</summary>
    private JobLog? LogOf(JobLine line) => Volatile.Read(ref _followed) is { } held && held.For == line.Key ? held.Log : null;

    private string? StuckOf(JobLine line) => LogOf(line)?.Stuck;

    /// <summary>The selected job: its command whole, its folder and log, what it came to, the end of its output, and its buttons.</summary>
    private Layout.Node Details(JobLine line)
    {
        var job = line.Row;
        var facts = new List<Layout.Node>
        {
            Label($"{job.Id} · {line.State}").RowH(20f),
            Fact("runs", ScriptText.CutLine(job.Command), Body),
            Fact("in", job.Cwd, Dim),
            Fact("wakes", job.Kind == JobKind.Check ? $"nobody: the node's check of {line.For.Replace("'s check", "")}" : job.Owner is null && !line.For.StartsWith("for ", StringComparison.Ordinal) ? "nobody: handed over from a terminal" : $"{line.For}{(job.Told ? ", told" : job.EndedAt is null ? "" : ", not told yet")}", Dim, leg: Legs.Find(line)),
            // The terminal's detail line (#954): what the job's leg is for, its state and its flight; nothing in the window, which has the hover.
            LegName.DetailLine(Legs.Find(line), Dim),
            Fact("timeout", JobLine.Duration(job.Timeout), Dim),
        };
        if (!job.IsMirror && !job.IsOnCi)
        {
            // After the detail line, which stays under the "wakes" line it explains. A check on CI has no log here (PIL987).
            facts.Insert(5, Fact("log", job.LogPath, Dim));
        }
        // Since when, who paused it and why, wrapped: the reason is what the person came to read (#2015).
        if (line.Paused && job.PausedAt is { } pausedAt)
        {
            facts.Insert(1, WrappedFact("paused", $"since {PageTime.Text(pausedAt, "ddd d MMM HH:mm")}{job.PausedByWords(whole: true)}", Queued));
        }
        // A mirror row's job runs on another node: say where and how to read it there.
        if (job.RunsOn is { } runsOn)
        {
            facts.Insert(2, Fact("on", $"{runsOn}: pilot job {job.RemoteId} --node {job.Node}", Dim, whole: true));
        }
        // Which shell ran it (a bash line on Windows is Git Bash, not WSL): the node says so on the row, and the log opens with the same line.
        if (job.Shell is { Length: > 0 } shell)
        {
            facts.Insert(2, Fact("shell", shell, Dim, whole: true));
        }
        // PIL987: the side the check was put on and why, wrapped (never cut: the reason is what the person came to read), from the words the node chose.
        if (line.Side is { } side)
        {
            facts.Add(WrappedFact("side", side, Body));
        }
        if (job.Review is { } review && ScriptReviewWords.MarkOf(review) is { } reviewMark)
        {
            facts.AddRange(ReviewFacts(review, reviewMark));
        }
        if (job.State == JobState.Queued && job.Step is { } waits)
        {
            facts.Add(Fact("waits", waits, Queued));
        }
        if (job.State == JobState.Running)
        {
            facts.AddRange(Processes(line));
        }
        if (job.Error is { } error)
        {
            facts.Add(Fact("why", error, Failed));
        }
        if (job.FailuresSoFar() is { } failures)
        {
            facts.Add(Fact("failures", job.State == JobState.Running ? failures : failures.Replace(" so far", ""), Failed));
        }

        var buttons = new List<Layout.Node>();
        if (CanCommand && line.Live && WatchOnly(line) is { } watched)
        {
            // Cancel is disabled on a node this user cannot steer; the pill asks for the grant, and says why.
            // Pair stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            var connectHit = $"job:{job.Id}:connect";
            buttons.Add(Presses.Button(line.Key, connectHit, () => Layout.Builder.Button("Pair", Layout.ButtonKind.Standard, () => AskGrant(line, watched), UiThemes.Current, hit: new HitResult.ButtonHit(connectHit)), _ => CardsView<TSurface>.Dead("asking…")));
        }
        else if (CanCommand && line.Live && OnCancel is { } cancel)
        {
            if (_confirmCancel == line.Key)
            {
                // The question replaces the row's buttons, so nothing else can be pressed by a slip while it stands.
                buttons.Add(Question($"Cancel {job.Id}? It stops now; its output so far stays in its log."));
                buttons.Add(NodeButton(line, "Cancel job", "cancel-yes", () => { _confirmCancel = null; Press(line, "cancel-yes", cancel); }, Layout.ButtonKind.Destructive));
                buttons.Add(Layout.Builder.Button("Keep running", Layout.ButtonKind.Standard, () => _confirmCancel = null, UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:cancel-no")));
                return Panel(facts, line, buttons);
            }
            if (_confirmForce == line.Key && OnForceCancel is { } forceYes)
            {
                // Its own question, as Cancel's: a force kills the wrapper and everything under it with no grace.
                buttons.Add(Question($"Force cancel {job.Id}? It and every process under it are killed at once; its output so far stays in its log."));
                buttons.Add(NodeButton(line, "Force cancel job", "force-yes", () => { _confirmForce = null; Press(line, "force-yes", forceYes); }, Layout.ButtonKind.Destructive));
                buttons.Add(Layout.Builder.Button("Keep running", Layout.ButtonKind.Standard, () => _confirmForce = null, UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:force-no")));
                return Panel(facts, line, buttons);
            }
            if (line.Paused && OnResume is { } resume)
            {
                buttons.Add(NodeButton(line, "Resume", "resume", () => Press(line, "resume", resume)));
            }
            else if (!line.Paused && job.State == JobState.Running && OnPause is { } pause)
            {
                buttons.Add(NodeButton(line, "Pause", "pause", () => Press(line, "pause", pause)));
            }
            // Cancel (a close x) stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            buttons.Add(Layout.Builder.Button("Cancel…", Layout.ButtonKind.Standard, () => { _confirmForce = null; _confirmCancel = line.Key; }, UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:cancel")));
            if (job.State == JobState.Running && OnForceCancel is not null)
            {
                buttons.Add(Layout.Builder.Button("Force cancel…", Layout.ButtonKind.Standard, () => { _confirmCancel = null; _confirmForce = line.Key; }, UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:force")));
            }
        }
        // The CI run is a link that leaves the app, as a PR's is.
        if (CheckSides.RunUrl(job) is { } runUrl && OnOpen is { } openRun)
        {
            buttons.Add(Layout.Builder.Button($"CI run{Followable.Away}", Layout.ButtonKind.Standard, () => openRun(runUrl), UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:ci-run")));
        }
        if (job.Owner is not null && OnSession is { } session)
        {
            buttons.Add(Layout.Builder.Button("Its session", Layout.ButtonKind.Standard, () => session(job), UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:session")));
        }
        // The log's path is on the job's own machine, so there is nothing to open for a job on another node.
        if (OnOpenPath is { } open && !job.IsMirror && !job.IsOnCi && OwnPath.Of(line.Node, job.LogPath) is { } log)
        {
            // Open log stays a word for want of a glyph: SharpAstro/DIR.Lib#151.
            buttons.Add(Layout.Builder.Button("Open log", Layout.ButtonKind.Standard, () => open(log), UiThemes.Current, hit: new HitResult.ButtonHit($"job:{job.Id}:log")));
        }

        return Panel(facts, line, buttons);
    }

    /// <summary>
    /// A running job's process id and the live tree under it, from the followed log: <c>pid</c>, then each process below the
    /// wrapper (name and pid, indented by depth), at most <see cref="TreeRows"/> and a count of the rest. Nothing before the first read.
    /// </summary>
    private IEnumerable<Layout.Node> Processes(JobLine line)
    {
        var log = LogOf(line);
        var pid = log?.Pid ?? line.Row.Pid;
        if (pid is null)
        {
            yield break;
        }
        yield return Fact("pid", pid.Value.ToString(), Dim);
        var below = (log?.Tree ?? []).Where(p => p.Pid != pid).ToList();
        for (var i = 0; i < below.Count && i < TreeRows; i++)
        {
            var process = below[i];
            yield return Layout.Builder.HStack(
                    Layout.Builder.Text(i == 0 ? "tree" : "", 12f, Faint).Selectable().WFixed(FactLabel),
                    Layout.Builder.Text($"{Branch(process.Depth)}{process.Name} {process.Pid}", 12f, Body).Selectable().WStar())
                .RowH(TreeRowHeight);
        }
        if (below.Count > TreeRows)
        {
            yield return Layout.Builder.HStack(
                    Layout.Builder.Spacer().WFixed(FactLabel),
                    Layout.Builder.Text($"and {below.Count - TreeRows} more", 12f, Dim).Selectable().WStar())
                .RowH(TreeRowHeight);
        }
    }

    /// <summary>
    /// A process's place in the tree, drawn in its text as pstree does (two spaces a level, then └): an indent computed as a width was a
    /// size laid out by hand, which LayoutDrivenTests refuses (review of #357).
    /// </summary>
    internal static string Branch(int depth) => depth <= 1 ? "" : string.Concat(Enumerable.Repeat("  ", depth - 2)) + "└ ";

    /// <summary>A confirm question beside its pills: padded as a pill is, so its text shares their middle.</summary>
    private static Layout.Node Question(string text) => WrappedProse.Of(text, 12f, Bright).Pad(0f, 4f).WAuto();

    /// <summary>
    /// The most the panel takes: what its facts need at a fact row each (a tree row is a little shorter, so it errs roomy) and its
    /// chrome, never below <see cref="DetailHeight"/> nor above <see cref="DetailMaxHeight"/>. The star still gives the table the rest,
    /// and past the cap the facts scroll inside the panel. <paramref name="more"/> is what stands among them and is no fact row.
    /// </summary>
    internal static float PanelHeight(int facts, float more = 0f) => Math.Clamp(facts * FactRowHeight + more + PanelChrome, DetailHeight, DetailMaxHeight);

    private Layout.Node Panel(List<Layout.Node> facts, JobLine line, List<Layout.Node> buttons)
    {
        // The leg's detail line is one of the nodes and no fact row: no height in the window, its own in the terminal.
        var rows = facts.Count - 1;
        return Sized(PanelHeight(rows)).OrInCells(Sized(PanelHeight(rows, LegName.DetailHeight)));

        Layout.Node Sized(float most) => Layout.Builder.VStack(
                Layout.Builder.HStack(
                        // The facts scroll inside the panel's height: a running job's pid, tree and failures are taller than the
                        // panel, and ran under its button bar (owner's screenshot of j4448, 2026-11-10).
                        Layout.Builder.VStack([.. facts]).WithScroll(_factsScroll).WStar(2f, 0f, FactsColumn).Stretch(),
                        LogTail(line).WStar())
                    .WithGap(24f)
                    .Stretch(),
                // What the node said to the last press here, when it refused: beside the job's buttons, never only in a log.
                Presses.RefusalLine(line.Key, 11f, Failed, 3) ?? Layout.Builder.Spacer().RowH(0f),
                // The buttons flow onto lines of their own where the page is narrower than they are.
                Layout.Builder.WrapH([.. buttons.Select(b => Layout.Builder.HStack(b).WAuto().HFixed(28f))]).WithGap(8f).WithLineGap(6f).WStar().HAuto())
            .Pad(Gutter, 8f)
            .Bg(PanelBg)
            .W(Layout.Sizing.Star())
            .H(Layout.Sizing.Star(DetailWeight, 0f, most))
            .CollapseBelow(DetailMinHeight);
    }

    /// <summary>The end of the job's output, read from the node and followed while it is selected; its last line at the bottom.</summary>
    private Layout.Node LogTail(JobLine line)
    {
        var job = line.Row;
        // The followed log is the line's key's (two nodes' jobs may share an id), as Follow stored it.
        var held = Volatile.Read(ref _followed);
        var log = held.For == line.Key ? held.Log : null;
        var problem = held.For == line.Key ? held.Problem : null;
        var head = log is null ? "output" : log.Clipped ? $"output · its end, of {Size(log.Length)}" : $"output · {Size(log.Length)}";
        var lines = new List<Layout.Node>();
        if (problem is not null)
        {
            // Wrapped, never cut: what the node said it could not read is what the person came to find out.
            lines.Add(WrappedProse.Of($"could not read the log: {problem}", 11f, Failed).HAuto());
        }
        else if (job.IsMirror)
        {
            var where = $"runs {job.RunsOn}: read its output there with pilot job {job.RemoteId} log --node {job.Node}";
            lines.Add(WrappedProse.Of(where, 11f, Dim).WithTooltip(where).HAuto());
        }
        else if (job.Ci is { } ci)
        {
            // PIL987: a check on CI has no log here; its output is on the run's page, which the CI run button opens.
            var where = ci.Url is { } url ? $"runs on CI: its output is on the CI run, {url}" : "runs on CI: its output will be on the CI run, once GitHub lists it";
            lines.Add(WrappedProse.Of(where, 11f, Dim).WithTooltip(where).HAuto());
        }
        else if (log is null)
        {
            var hint = LoadLog is null ? "its output is in its log, on the node's machine" : "reading…";
            lines.Add(WrappedProse.Of(hint, 11f, Dim, maxLines: 1).WithTooltip(hint).RowH(LogLineHeight));
        }
        else if (log.Lines.Length == 0)
        {
            lines.Add(Layout.Builder.Text(job.State == JobState.Queued ? "nothing yet: it has not started" : "nothing written yet", 11f, Dim).Selectable().RowH(LogLineHeight));
        }
        else
        {
            foreach (var text in log.Lines)
            {
                lines.Add(Layout.Builder.Text(text, 11f, Body).Selectable().RowH(LogLineHeight));
            }
        }
        return Layout.Builder.VStack(
                Label(head).RowH(20f),
                Layout.Builder.VStack([.. lines]).WithScroll(_logScroll).Pad(8f, 4f).Bg(LogBg).Stretch())
            .Stretch();
    }

    private static string Size(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024.0):0.0} MB" : bytes >= 1024 ? $"{bytes / 1024} KB" : $"{bytes} bytes";

    private static Layout.Node Fact(string label, string text, RGBAColor32 color, bool whole = false, LegTip? leg = null) =>
        Layout.Builder.HStack(
                Layout.Builder.Text(label, 12f, Faint).Selectable().WFixed(FactLabel),
                (leg is not null ? Layout.Builder.Text(text, 12f, color).Selectable().WithLegTip(text, leg).WStar()
                    : whole ? Layout.Builder.Text(text, 12f, color).Selectable().Whole(text).WStar() : Layout.Builder.Text(text, 12f, color).Selectable().WStar()))
            .RowH(20f);

    /// <summary>
    /// A fact whose text wraps onto as many lines as it needs: its label on a line of its own, as <see cref="Fact"/> labels it, and the text under it across
    /// the panel's width (a wrapped text beside the label column is measured before it has a width, and breaks at every word).
    /// </summary>
    private static Layout.Node WrappedFact(string label, string text, RGBAColor32 color) =>
        Layout.Builder.VStack(
                Layout.Builder.Text(label, 12f, Faint).Selectable().RowH(20f),
                WrappedProse.Of(text, 12f, color).HAuto())
            .HAuto();

    private static Layout.Node Label(string text) => Layout.Builder.Text(text, 12f, Faint);

    /// <summary>
    /// A column the page drops on a narrow window: its whole <paramref name="width"/> while there is room, gone once the
    /// engine could give it less. Header and rows both say it, so they drop together.
    /// </summary>
    private static Layout.Node Optional(Layout.Node cell, float width) => cell.WStar(1f, 0f, width).CollapseBelow(width);

    /// <summary>The word the row and the dimmed button say for a press of <paramref name="kind"/> (the hit's last part): working, then taken.</summary>
    private static string Doing(string kind) => kind switch
    {
        "cancel-yes" => "cancelling",
        "force-yes" => "force cancelling",
        "pause" => "pausing",
        _ => "resuming",
    };

    /// <summary>What the row says of a press of its job: "cancelling…" from the press until a read shows the job in another state; null when none stands.</summary>
    private string? DoingOf(JobLine line)
    {
        if (Presses.PendingOf(line.Key) is { } hit)
        {
            return $"{Doing(hit[(hit.LastIndexOf(':') + 1)..])}…";
        }
        if (!System.Collections.Immutable.ImmutableInterlocked.TryRemove(ref _doing, line.Key, out var done))
        {
            return null;
        }
        if (Presses.IsTaken(line.Key) && done.Was == $"{line.State}|{line.Paused}")
        {
            System.Collections.Immutable.ImmutableInterlocked.TryAdd(ref _doing, line.Key, done);
            return $"{done.Word}…";
        }
        Presses.ClearTaken(line.Key);
        return null;
    }

    /// <summary>Sends <paramref name="send"/> for <paramref name="line"/>'s job through the press helper: working at once, the row changing when the node takes it, the refusal said beside the buttons.</summary>
    private void Press(JobLine line, string kind, Func<JobRow, Task<string?>> send)
    {
        var word = Doing(kind);
        var was = $"{line.State}|{line.Paused}";
        _ = PressAndNoteAsync();

        async Task PressAndNoteAsync()
        {
            var refused = await Presses.PressAsync(line.Key, $"job:{line.Row.Id}:{kind}", _ => send(line.Row), say: why => $"{word} {line.Row.Id} refused: {why}");
            System.Collections.Immutable.ImmutableInterlocked.Update(ref _doing, d => refused is null ? d.SetItem(line.Key, (word, was)) : d.Remove(line.Key));
            Changed?.Invoke();
        }
    }

    /// <summary>A button of a job's detail that asks the node: its working word, dimmed and with no hit, while any press of the job is with the node.</summary>
    private Layout.Node NodeButton(JobLine line, string label, string kind, Action onClick, Layout.ButtonKind look = Layout.ButtonKind.Standard)
    {
        var hit = $"job:{line.Row.Id}:{kind}";
        return Presses.Button(line.Key, hit, () => Layout.Builder.Button(label, look, onClick, UiThemes.Current, hit: new HitResult.ButtonHit(hit)), pressed => CardsView<TSurface>.Dead(pressed ? $"{Doing(kind)}…" : label));
    }
}
