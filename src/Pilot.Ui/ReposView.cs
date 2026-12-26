using DIR.Lib;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The Repos page: every tracked repo as a row (All repos adds the untracked), with its main checkout and open PRs; Right or a
/// click on its worktree count lists its worktrees under it, as the Sessions page lists a session's subagents, each with
/// its branch, diff stat, flight, session and what waits on the controller. Links open a flight on the Flights page, a
/// session's transcript, and a PR in the browser. Generic over the surface, as the other pages are.
/// </summary>
internal sealed class ReposView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    public const string ListId = "repos";

    // Three lines of 18 (two PRs and their count) and the table's 6 above and below.
    private const float RowHeight = 66f;
    private const float WorktreeRowHeight = 46f;
    // A clone sub-row with nothing for a second line (no New flight, no read error) is this one line and the row's 4 above and below, so no
    // empty line is left inside its fill (the terminal's docked sweep found one, PIL1849).
    private const float CloneLine = 22f;
    private const float Gutter = 16f;
    private const float IndentWidth = 16f;
    // The Repo column keeps 190 units while the page has the room; on a page too narrow for the table (ListTable.Fit) it keeps what
    // is left, by its weight most of it, and its words end in an ellipsis; the Checkout and Node columns have their floors too.
    private const float NameMin = 190f;
    private const float NameSqueezedMin = 80f;
    private const float NameSqueezedWeight = 6f;
    private const float MainMin = 70f;
    private const float NodeMin = 40f;

    // Column widths, as they are before a reader drags a divider.
    private const float NodeWidth = 64f;
    private const float MainWidth = 220f;
    private const float PullsWidth = 280f;
    private const float WorkWidth = 170f;
    private const float LinkWidth = 130f;

    private static RGBAColor32 Ground => Palette.Current.Ground;
    private static RGBAColor32 HeaderBg => Palette.Current.HeaderBg;
    private static RGBAColor32 RowAltBg => Palette.Current.RowAltBg;
    private static RGBAColor32 RowHoverBg => Palette.Current.RowHoverBg;
    private static RGBAColor32 RowFocusBg => Palette.Current.RowFocusBg;
    private static RGBAColor32 RowFocusHoverBg => Palette.Current.RowFocusHoverBg;
    private static RGBAColor32 WorktreeBg => Palette.Current.PanelBg;
    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Body => Palette.Current.Body;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Faint => Palette.Current.Faint;
    private static RGBAColor32 Working => Palette.Current.Flying;
    private static RGBAColor32 Waiting => Palette.Current.Held;
    private static RGBAColor32 Failing => Palette.Current.Failed;
    private static RGBAColor32 Link => Palette.Current.Link;

    /// <summary>
    /// The plane link's colour: the palette's link where it reads 4.5:1 on a worktree row and on its hover fill, else its brightest ink, else (the night
    /// palette is red only: its link and ink reach 3.4:1) its pure red; the mark after the text still says it opens elsewhere.
    /// </summary>
    internal static RGBAColor32 PlaneInk(Palette palette)
    {
        bool Reads(RGBAColor32 c) => Contrast.Ratio(c, palette.PanelBg) >= 4.5 && Contrast.Ratio(c, palette.RowHoverBg) >= 4.5;
        return Reads(palette.Link) ? palette.Link : Reads(palette.Bright) ? palette.Bright : palette.FailedText;
    }
    private static (RGBAColor32 Bg, RGBAColor32 Hover) Lit => UiThemes.LitNow;

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll];

    /// <summary>The page's table: its columns' widths, which a drag on a title's divider changes and the GUI keeps.</summary>
    public ListTable Table { get; } = new("repos");
    private readonly HashSet<string> _open = new(StringComparer.Ordinal);
    private IReadOnlyList<RepoLine> _lines = [];
    private bool _marked;
    private int _count;

    /// <summary>Whether the untracked repos are listed too: All repos.</summary>
    public bool ShowAll { get; set; }

    /// <summary>Opens a flight's page on the Flights page, by code; the host switches the page.</summary>
    public Action<WorktreeLine>? OnFlight { get; set; }

    /// <summary>Opens a session's transcript on the Sessions page; the host switches the page.</summary>
    public Action<SessionLine>? OnSession { get; set; }

    /// <summary>Opens the Pull requests page listing only a repo's PRs (<c>owner/name</c>): the repo's open-PRs line. Null where the host has no such page.</summary>
    public Action<string>? OnPullRequests { get; set; }

    /// <summary>Opens a web page: a PR.</summary>
    public Action<string>? OnOpen { get; set; }

    /// <summary>Opens a worktree's folder. Null in a window on a node of another machine.</summary>
    public Action<OwnPath>? OnOpenPath { get; set; }

    /// <summary>Opens a flight's page on the Flights page, by code: where a PR of a flight goes. Null where the host has no such page.</summary>
    public Action<string>? OnFlightCode { get; set; }

    /// <summary>Opens the Pull requests page on a PR's row (<c>owner/name</c>, number). Null where the host has no such page.</summary>
    public Action<string, int>? OnPullRequest { get; set; }

    /// <summary>The node's open PRs, which the Pull requests page has rows for: a PR it does not list goes to the browser.</summary>
    public PullRequestsRow? PullRequests { get; set; }

    // The right-click menu of the PR links, which leave the app: Copy URL.
    private readonly LinkMenu _links = new();

    /// <summary>Puts text on the clipboard: the PR links' Copy URL. Null where the host has no clipboard, and the links have no menu.</summary>
    public Action<string>? CopyText
    {
        get => _links.CopyText;
        set => _links.CopyText = value;
    }

    /// <summary>The links' menu: its open items and its notice.</summary>
    internal LinkMenu Links => _links;

    /// <summary>
    /// Runs the node's <c>sync-repos</c>; null leaves the page without a Sync button (a snapshot file has no node to ask). Throws
    /// <see cref="InvalidOperationException"/> with the node's words when it is refused.
    /// </summary>
    public Func<CancellationToken, Task<RepoSyncOutcome[]>>? SyncRepos { get; set; }

    /// <summary>Opens the new-flight wizard on the repo's issues; the host switches to the Flights page.</summary>
    public Action<RepoLine>? OnNewFlight { get; set; }

    /// <summary>Called when a sync finishes, or the links' "Copied" notice fades, from whichever thread: the host redraws.</summary>
    public Action? Changed
    {
        get => _links.Changed;
        set
        {
            _links.Changed = value;
            Presses.Changed = value;
        }
    }

    /// <summary>What a press of the page's Sync is doing: working with the node (the button reads "Syncing…" with no hit), or refused in the node's words.</summary>
    internal Presses Presses { get; } = new();

    private const string SyncKey = "repos:sync";

    /// <summary>The host's tracker; a sync now runs under <see cref="Presses"/>, so the page no longer needs it and keeps the property only so hosts can still set it.</summary>
    public BackgroundTaskTracker? Tracker { get; set; }

    /// <summary>Whether a sync is running now.</summary>
    public bool Syncing => Presses.PendingOf(SyncKey) is not null;

    /// <summary>What the last sync did to each repo; empty before one has run.</summary>
    public IReadOnlyList<RepoSyncOutcome> SyncOutcomes { get; private set; } = [];

    /// <summary>Why the last sync could not run (the node refused it); null when it ran.</summary>
    public string? SyncError => Presses.RefusedOf(SyncKey);

    /// <summary>
    /// Starts a sync through <see cref="SyncRepos"/> as <see cref="SyncKey"/> of the <see cref="Tracker"/>: a press while one runs
    /// does nothing, the button shows it running, and the outcome of each repo stays under the header until the next sync or until
    /// it is put away. The repos' new state is not read here: the node sends it as a reposChanged event.
    /// </summary>
    public Task SyncAsync()
    {
        if (SyncRepos is not { } sync)
        {
            return Task.CompletedTask;
        }
        return Presses.PressAsync(SyncKey, SyncKey, async ct =>
        {
            try
            {
                SyncOutcomes = await sync(ct);
                return null;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or System.Text.Json.JsonException)
            {
                SyncOutcomes = [];
                throw;
            }
        });
    }

    /// <summary>Puts away the outcome list.</summary>
    public void ClearSync()
    {
        SyncOutcomes = [];
        Presses.NoteRefused(SyncKey, null);
    }

    /// <summary>
    /// Runs the node's <c>setup-repo</c> on the repo at the path; null leaves the page without Set up (a snapshot file has no node to ask). Throws
    /// <see cref="InvalidOperationException"/> with the node's words when it is refused.
    /// </summary>
    public Func<string, CancellationToken, Task<RepoSetupOutcome[]>>? SetupRepo { get; set; }

    private const string SetupKeyPrefix = "repos:setup:";

    // The repo whose setup the band under the header shows, as owner/name or its folder's name, and its press key. The band shows the last press:
    // two Set ups pressed on two rows at once share it, and the first one's outcome lines are replaced by the second's.
    private string _setupRepo = "";
    private string? _setupKey;

    /// <summary>What the last Set up did to each item of its repo; empty before one has run.</summary>
    public IReadOnlyList<RepoSetupOutcome> SetupOutcomes { get; private set; } = [];

    /// <summary>Why the last Set up could not run (the node refused it, in its words); null when it ran.</summary>
    public string? SetupError => _setupKey is { } key ? Presses.RefusedOf(key) : null;

    /// <summary>Whether a Set up is running now, on any repo.</summary>
    public bool SettingUp => Presses.AnyPendingWith(SetupKeyPrefix);

    // The clone a Set up acts on: this window's own node's (setup-repo is for this machine only), so a peer's clone offers none.
    private static RepoLine? SetupTarget(RepoLine line) =>
        line.Joined ? line.Clones.FirstOrDefault(c => c.Node is { Here: true }) : line.Node is { Here: false } ? null : line;

    /// <summary>Whether <paramref name="line"/> is offered Set up: a GitHub repo of this node that the node read with no PILOT.md; an older node's status (null) offers nothing.</summary>
    internal bool Offers(RepoLine line) =>
        SetupRepo is not null && SetupTarget(line) is { Status: { GitHub: not null, Unread: false, HasPilotMd: false } };

    // The press key of a repo's Set up: its path, so a joined line and its clone share one.
    private static string SetupKeyOf(RepoLine target) => SetupKeyPrefix + target.Status.Path;

    // What the Set up of a line reads as, for the row's key: nothing offered, ready, running, or the brief done or refused mark.
    private string SetupState(RepoLine line)
    {
        if (!Offers(line) || SetupTarget(line) is not { } target)
        {
            return "";
        }
        var key = SetupKeyOf(target);
        return Presses.PendingOf(key) is not null ? "running" : Presses.MarkOf(key) is { } mark ? (mark.Refused ? "refused" : "done") : "ready";
    }

    /// <summary>
    /// Runs <see cref="SetupRepo"/> on <paramref name="line"/>'s clone of this node, under <see cref="Presses"/> as its own key: a press while that
    /// one runs does nothing, the button shows it running, and each item's outcome stays under the header until the next press or until it is put
    /// away. The repo's new state is not read here: the node sends it as a reposChanged event, and the button goes with it.
    /// </summary>
    public Task SetupAsync(RepoLine line)
    {
        if (SetupRepo is not { } setup || SetupTarget(line) is not { } target)
        {
            return Task.CompletedTask;
        }
        var key = SetupKeyOf(target);
        var repo = target.Status.GitHub ?? target.Name;
        _setupKey = key;
        _setupRepo = repo;
        return Presses.PressAsync(key, SetupHit(target), async ct =>
        {
            SetupOutcomes = [];
            SetupOutcomes = await setup(target.Status.Path, ct);
            return null;
        });
    }

    private static string SetupHit(RepoLine target) => $"repo:{target.Key}:setup";

    /// <summary>Puts away the setup's outcome list.</summary>
    public void ClearSetup()
    {
        SetupOutcomes = [];
        if (_setupKey is { } key)
        {
            Presses.NoteRefused(key, null);
        }
    }

    /// <summary>The header's ? card: which pilot this is and where its things are.</summary>
    public AboutCard? About { get; set; }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The window's node selection, whose pills the header shows while there is more than one node.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The selected repo's index among those shown, or -1.</summary>
    public int Selected => ListCursor.ListId == ListId && ListCursor.IsOpen ? ListCursor.Index : -1;

    /// <summary>The repos shown: the tracked ones, or every one with All repos.</summary>
    public IReadOnlyList<RepoLine> Lines => _lines;

    /// <summary>Whether <paramref name="line"/>'s worktrees are listed under it.</summary>
    public bool IsOpen(RepoLine line) => _open.Contains(line.Key);

    /// <summary>Lists the worktrees under every repo of <paramref name="screen"/>: what a capture shows, which has no keys to press.</summary>
    public void ExpandAll(ReposScreen screen)
    {
        foreach (var line in screen.Lines)
        {
            _open.Add(line.Key);
        }
    }

    internal override Action<string>? SelectionCopy => CopyText;

    internal override LinkMenu? SelectionLinks => _links;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    public void Render(ReposScreen screen, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        Table.PageWidth = Scale.ToDesignX(bounds.Width);
        RenderLayout(Tree(screen), bounds);
    }

    /// <summary>The page as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells.</summary>
    internal Layout.Node Tree(ReposScreen screen)
    {
        UsePalette(Night);
        var shown = ShowAll ? screen.Lines : [.. screen.Lines.Where(l => l.Status.Tracked)];
        // A clicked title's order (the screen's own order breaks ties); the repo selected before it is found again by its key,
        // wherever the sort puts it. Its worktree sub-rows are drawn under it, so they follow.
        var kept = Table.Sort is not null && Selected >= 0 && Selected < _lines.Count ? _lines[Selected].Key : null;
        shown = Table.Order(shown, _ => "", SortKeys);
        _lines = shown;
        _marked = shown.Any(l => l.Node is not null);
        if (kept is not null && shown.ToList().FindIndex(l => l.Key == kept) is >= 0 and var moved)
        {
            ListCursor.Open(ListId, moved, shown.Count);
        }
        if (shown.Count == 0)
        {
            ListCursor.Close();
        }
        else if (!ListCursor.IsOpen || _count != shown.Count)
        {
            ListCursor.Open(ListId, Math.Clamp(ListCursor.Index, 0, shown.Count - 1), shown.Count);
        }
        _count = shown.Count;
        var page = Layout.Builder.VStack(Header(screen), Main(shown, screen).HStar()).Bg(Ground).Stretch();
        page = WithPageSelection(page);
        return _links.Over(About?.Over(page) ?? page);
    }

    public override bool HandleInput(InputEvent evt)
    {
        // A link's menu, and the keys that reach it, ahead of the list's.
        if (evt is InputEvent.KeyDown linkKey && _links.HandleKey(linkKey, this))
        {
            return true;
        }
        // Right lists the selected repo's worktrees under it, Left puts them away.
        if (evt is InputEvent.KeyDown { Key: InputKey.Right or InputKey.Left } arrow && Selected >= 0 && Selected < _lines.Count && Opens(_lines[Selected]))
        {
            var key = _lines[Selected].Key;
            return arrow.Key == InputKey.Right ? _open.Add(key) : _open.Remove(key);
        }
        return evt is InputEvent.KeyDown key2 && HandleListKey(key2.Key, key2.Modifiers);
    }

    // A sub-row's step in from the repo row: one for a worktree of a one-clone repo, two for one of a clone.
    private static float Indent(int depth) => depth * IndentWidth;

    // A line has something to list under it: its worktrees, or the clones it joins (PIL1849).
    private static bool Opens(RepoLine line) => line.Joined || line.Worktrees.Count > 0;

    // The clone a New flight starts on: this window's own node's (the wizard flies this node), so a repo that has no clone here offers none.
    private static RepoLine? NewFlightTarget(RepoLine line) =>
        line.Joined ? line.Clones.FirstOrDefault(c => c.Node is { Here: true }) : line.Node is { Here: false } ? null : line;

    // The worst clone as a sort key: a read error, then dirty, then how far behind, then the words.
    private static string WorstKey(RepoLine line)
    {
        var all = line.Joined ? line.Clones : [line];
        var rank = all.Any(c => c.Status.Errors.Length > 0) ? 3 : all.Any(c => c.Status.Dirty) ? 2 : 1;
        return $"{rank}{all.Max(c => c.Status.Behind ?? 0):D6} {line.Main}";
    }

    private void Toggle(RepoLine line)
    {
        if (!_open.Remove(line.Key))
        {
            _open.Add(line.Key);
        }
    }

    private Layout.Node Header(ReposScreen screen)
    {
        var lines = new List<Layout.Node>();
        if (SyncError is { } error)
        {
            lines.Add(OutcomeBand.Refused($"sync refused: {error}", "repos:sync-clear", "Put the sync's refusal away", ClearSync));
        }
        else if (SyncOutcomes.Count > 0)
        {
            lines.AddRange(OutcomeBand.Of(SyncSummary(SyncOutcomes),
                [.. SyncOutcomes.Select(o => new OutcomeLine(o.Name, o.Status, o.Detail, o.Status switch
                {
                    RepoSyncStatus.Updated => Working,
                    RepoSyncStatus.Failed => Failing,
                    RepoSyncStatus.Skipped => Waiting,
                    _ => Dim,
                }))],
                "repos:sync-clear", "Put the sync's outcome away", ClearSync));
        }
        if (SettingUp)
        {
            lines.Add(Layout.Builder.Text($"setting up {_setupRepo}…", 12f, Dim).Whole($"setting up {_setupRepo}…").RowH(20f));
        }
        else if (SetupError is { } refused)
        {
            lines.Add(OutcomeBand.Refused($"set up {_setupRepo} refused: {refused}", "repos:setup-clear", "Put the setup's refusal away", ClearSetup));
        }
        else if (SetupOutcomes.Count > 0)
        {
            lines.AddRange(OutcomeBand.Of(OutcomeBand.SetupSummary(_setupRepo, SetupOutcomes),
                [.. SetupOutcomes.Select(o => new OutcomeLine(o.Item, o.Status, o.Detail, OutcomeBand.SetupColor(o.Status)))],
                "repos:setup-clear", "Put the setup's outcome away", ClearSetup));
        }
        return TopBar.Build(new PageHeader("Repos")
        {
            Counts = screen.Summary,
            Source = PageHeader.SourceLine(screen.Source, screen.AsOf),
            // Sync stays a word for want of a glyph (a refresh mark): SharpAstro/DIR.Lib#151.
            Buttons =
            [
                .. (SyncRepos is null ? (IEnumerable<Layout.Node>)[] : [Presses.Button(SyncKey, SyncKey, () => Layout.Builder.Button("Sync", Layout.ButtonKind.Standard, () => _ = SyncAsync(), UiThemes.Current, hit: new HitResult.ButtonHit(SyncKey)), _ => CardsView<TSurface>.Dead("Syncing…"))]),
                Layout.Builder.Switch(ShowAll, on => ShowAll = on, UiThemes.Current, "All repos", hit: new HitResult.ButtonHit("repos:all")),
            ],
            Lines = lines,
        }, new TopBarParts(Nodes, null, Autopilot, About, Night));
    }

    /// <summary><c>sync: 2 updated, 1 skipped</c>: what the outcome list adds up to.</summary>
    internal static string SyncSummary(IReadOnlyList<RepoSyncOutcome> outcomes)
    {
        var counts = outcomes.GroupBy(o => o.Status).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Count()} {g.Key}");
        return $"sync: {string.Join(", ", counts)}";
    }

    /// <summary>Why the page has no repo to show: the node has not read them yet (and since when), or it read them and found none.</summary>
    internal string EmptyText(ReposScreen screen) =>
        screen.Unread
            ? $"Not read yet: the node has been reading its repos since {(screen.Since ?? screen.AsOf).ToLocalTime():HH:mm}"
            : ShowAll ? "No repos under the node's roots" : "No tracked repos yet: a repo with a flight, a worktree or a flight's PR shows here; All repos lists the rest, and Set up on one gets it ready for pilot";

    // Each row's node, kept across frames while what its build reads stands (DIR.Lib KeptRows, as SessionsView): a repeat frame builds and measures only the
    // rows whose key changed. A row that is not one the arrows step through (a clone, a worktree) has index -1.
    private readonly KeptRows<string, RowKey> _kept = new();
    private readonly ColumnsShape _shape = new();

    /// <summary>How many rows (repo, clone and worktree rows) were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _kept.Builds;

    private sealed record RowKey(object Line, object? Sub, int Index, bool Selected, int Depth, bool Open, bool Marked, int Handlers, long Listed, string Columns, Same Palette, Same Theme, string Setup, LegTip? Leg, LegTip? Worker);

    // One bit per PR (the first 62) that the Pull requests page lists, for the key: what RowRoute reads from PullRequests.
    private long PullBits(string? github, IEnumerable<int> numbers)
    {
        if (github is null || OnPullRequest is null)
        {
            return 0;
        }
        long bits = 0;
        var at = 0;
        foreach (var number in numbers)
        {
            if (at < 62 && PullRequestLinks.Lists(PullRequests, github, number))
            {
                bits |= 1L << at;
            }
            at++;
        }
        return bits;
    }

    private Layout.Node Main(IReadOnlyList<RepoLine> lines, ReposScreen screen)
    {
        if (lines.Count == 0)
        {
            return Layout.Builder.Text(EmptyText(screen), 16f, Dim, TextAlign.Center).Stretch();
        }
        var columns = Table.Fit(Columns());
        var rows = new List<Layout.Node>(lines.Count);
        var shape = _shape.Of(columns, Table.Saved);
        var palette = new Same(Palette.Current);
        var theme = new Same(UiThemes.Current);
        // The handlers the row builds from (a link's menu needs CopyText, a PR's route OnPullRequest, OnFlightCode and OnOpen, a worktree's link OnOpenPath), as presence bits.
        var handlers = (OnPullRequests is not null ? 1 : 0) | (OnNewFlight is not null ? 2 : 0) | (CopyText is not null ? 4 : 0) | (OnOpen is not null ? 8 : 0)
            | (OnFlightCode is not null ? 16 : 0) | (OnPullRequest is not null ? 32 : 0) | (OnOpenPath is not null ? 64 : 0);
        // Which of a line's PRs the Pull requests page lists: a PR that enters or leaves that list changes its route (in-app row or the browser).
        long ListedOf(RepoLine repo) => PullBits(repo.Status.GitHub, repo.Pulls.Select(p => p.Pr.Number));
        long WorktreeListed(RepoLine repo, WorktreeLine w) => w.Pull is { } p ? PullBits(repo.Status.GitHub, [p.Pr.Number]) : 0;
        // Each row is kept by what it reads (see _kept); a worktree or clone row is kept under its repo's key and its own.
        RowKey KeyOf(object line, object? sub, int index, int depth, bool open, long listed) =>
            new(line, sub, index, index == Selected, depth, open, _marked, handlers, listed, shape, palette, theme, sub is null && depth == 0 && line is RepoLine owner ? SetupState(owner) : "",
                sub is WorktreeLine actioned ? ActionTip(actioned) : null, sub is WorktreeLine worked ? WorkerTip(worked) : null);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var at = i;
            var open = IsOpen(line);
            rows.Add(_kept.Row(line.Key + "|row", KeyOf(line, null, i, 0, open, ListedOf(line)), _ => Row(line, at, columns)));
            if (!open)
            {
                continue;
            }
            if (line.Joined)
            {
                // This node's clone first, the others in their order.
                foreach (var clone in line.Clones.OrderByDescending(c => c.Node is { Here: true }))
                {
                    rows.Add(_kept.Row(line.Key + "|clone|" + clone.Key, KeyOf(clone, null, -1, 1, true, 0), _ => CloneRow(clone, columns)));
                    rows.AddRange(clone.Worktrees.Select(w => _kept.Row(line.Key + "|" + clone.Key + "|" + w.Name, KeyOf(clone, w, -1, 2, true, WorktreeListed(clone, w)), _ => WorktreeRow(clone, w, columns, 2))));
                }
            }
            else
            {
                rows.AddRange(line.Worktrees.Select(w => _kept.Row(line.Key + "|" + w.Name, KeyOf(line, w, -1, 1, true, WorktreeListed(line, w)), _ => WorktreeRow(line, w, columns, 1))));
            }
        }
        _kept.EndFrame();
        return Layout.Builder.VStack(
                Table.Header(columns, Scale),
                Layout.Builder.VStack([.. rows]).WithScroll(_scroll).Stretch().ListOf(ListCursor, ListId))
            .Pad(Gutter, 8f)
            .Stretch();
    }

    /// <summary>
    /// The page's columns, which the repos' rows and the worktree sub-rows under them are both laid over, so a sub-row's
    /// cells sit under the same resized columns: Node only while the page merges several nodes.
    /// </summary>
    private IReadOnlyList<ListColumn> Columns()
    {
        var columns = new List<ListColumn>
        {
            Sorted(ListColumn.Star("Repo · worktree", NameMin, NameSqueezedMin, NameSqueezedWeight)),
            Sorted(ListColumn.Fixed("Checkout · diff", MainWidth, MainMin)),
            Sorted(ListColumn.Optional("Open PRs · session", PullsWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Worktrees · action", WorkWidth), descendingFirst: true),
            Sorted(ListColumn.Optional("Flight · PR", LinkWidth), descendingFirst: true),
        };
        if (_marked)
        {
            columns.Insert(1, Sorted(ListColumn.Fixed("Node", NodeWidth, NodeMin)));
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

    // What each column sorts by: the counts as numbers, not as the words they are drawn in.
    private static readonly IReadOnlyDictionary<string, Func<RepoLine, object?>> SortKeys = new Dictionary<string, Func<RepoLine, object?>>(StringComparer.Ordinal)
    {
        ["Repo · worktree"] = l => l.Name.ToUpperInvariant(),
        ["Node"] = l => l.Joined ? string.Join(", ", l.Nodes.Select(n => n.Name)) : l.Node?.Name ?? "",
        ["Checkout · diff"] = WorstKey,
        ["Open PRs · session"] = l => l.Pulls.Count,
        ["Worktrees · action"] = l => l.Worktrees.Count,
        ["Flight · PR"] = l => l.Status.Flights,
    };

    private static RGBAColor32 ChecksColor(string checks) => checks switch
    {
        ChoiceStatus.Passing => Working,
        ChoiceStatus.Pending => Waiting,
        ChoiceStatus.Failing => Failing,
        _ => Dim,
    };

    private Layout.Node Row(RepoLine line, int index, IReadOnlyList<ListColumn> columns)
    {
        var tracked = line.Status.Tracked;
        var shownName = line.Status.Unread ? $"{line.Name} (not read)" : line.Name;
        var toggle = !Opens(line)
            ? Layout.Builder.Text(shownName, 15f, tracked ? Bright : Dim).Whole(line.Name)
            : Layout.Builder.HStack(
                    Layout.Builder.Button("", Layout.ButtonKind.Subtle, () => Toggle(line), UiThemes.Current, icon: IsOpen(line) ? Layout.IconKind.CaretDown : Layout.IconKind.CaretRight, tooltip: IsOpen(line) ? (line.Joined ? "Hide the clones" : "Hide worktrees") : (line.Joined ? "Show the clones" : "Show worktrees"), hit: new HitResult.ButtonHit($"repo:{line.Key}:worktrees")),
                    Layout.Builder.Text(shownName, 15f, tracked ? Bright : Dim).WStar().Whole(line.Name))
                .WithGap(6f);
        var pulls = line.Pulls.Take(2).Select(p => PullText(line, p)).ToList();
        if (line.Pulls.Count > 0 && line.Status.GitHub is { } github && OnPullRequests is { } show)
        {
            // The count is a link to the Pull requests page, filtered to this repo: it says the "+N more" this line used to, and where to see them.
            var count = line.Pulls.Count;
            pulls.Add(Layout.Builder.Text($"{count} open {(count == 1 ? "PR" : "PRs")}", 11f, Link).BgHover(RowHoverBg)
                .Follows(new HitResult.ButtonHit($"repo:{line.Key}:prs"), _ => show(github))
                .WithTooltip($"List {github}'s open PRs on the Pull requests page")
                .RowH(18f));
        }
        else if (line.Pulls.Count > 2)
        {
            pulls.Add(Layout.Builder.Text($"+{line.Pulls.Count - 2} more", 11f, Dim).RowH(18f));
        }
        if (pulls.Count == 0)
        {
            pulls.Add(Layout.Builder.Text("no open PRs", 12f, Dim).RowH(18f));
        }
        // Set up beside the name, which keeps the room the button leaves (its star width, an ellipsis and the whole name on hover).
        var setup = SetupButton(line);
        var head = setup is null ? toggle : Layout.Builder.HStack(toggle.WStar(), setup.WAuto()).WithGap(6f);
        var cells = new List<Layout.Node>
        {
            Layout.Builder.VStack(
                head.RowH(setup is not null || Opens(line) ? AboutCard.HeaderButton : 22f),
                // The wizard flies this window's own node, so a row of another node offers no New flight; with none, no spacer and gap follow the
                // text, whose one cell would show as a cut with room left.
                OnNewFlight is null || NewFlightTarget(line) is not { } target
                    ? Layout.Builder.Text(line.Status.GitHub ?? line.Status.Path, 11f, Dim).Whole(line.Status.GitHub ?? line.Status.Path).RowH(18f)
                    : Layout.Builder.HStack(
                            Layout.Builder.Text(line.Status.GitHub ?? line.Status.Path, 11f, Dim).WStar().Whole(line.Status.GitHub ?? line.Status.Path),
                            Layout.Builder.Text("New flight", 11f, Link, TextAlign.Center).Pad(6f, 0f).WAuto().BgHover(RowHoverBg)
                                .Follows(new HitResult.ButtonHit($"repo:{line.Key}:new-flight"), _ => OnNewFlight?.Invoke(target))
                                .WithTooltip("Start a flight on one of this repo's issues"))
                        .WithGap(6f).RowH(18f)),
            CheckoutCell(line),
            Layout.Builder.VStack([.. pulls]),
            ListTable.Top(Layout.Builder.Text(line.WorktreesText, 13f, Body)),
            ListTable.Top(FlightsText(line)),
        };
        if (_marked)
        {
            var nodes = line.Joined ? string.Join(", ", line.Nodes.Select(n => n.Name)) : line.Node?.Name ?? "";
            cells.Insert(1, ListTable.Top(Layout.Builder.Text(nodes, 13f, Body).Whole(nodes)));
        }
        var row = Table.Row(columns, Layout.Builder.Spacer().Bg(line.Status.Dirty ? Waiting : tracked ? Link : Faint), cells)
            .RowH(RowHeight)
            .BgHover(RowHoverBg)
            .BgFocus(RowFocusBg)
            .BgFocusHover(RowFocusHoverBg)
            .Clickable(new HitResult.ListItemHit(ListId, index), _ =>
            {
                ListCursor.MoveTo(index);
                // The row's own click does what its triangle does, when it has one: the row has no other action of its own,
                // and the triangle is a small target (SE1, 2026-10-25). Its New flight and triangle keep their clicks.
                if (Opens(line))
                {
                    Toggle(line);
                }
            });
        // The selection stated as a background too: a terminal paints no focus of its own, and on pixels it is the focus colour.
        return index == Selected ? row.Bg(RowFocusBg) : (index & 1) == 1 ? row.Bg(RowAltBg) : row;
    }

    // Set up: a button of the Presses helper, keyed per repo; null where the line is not offered it. What it reads is in the row's key (SetupState).
    private Layout.Node? SetupButton(RepoLine line)
    {
        if (!Offers(line) || SetupTarget(line) is not { } target)
        {
            return null;
        }
        const string tip = "Get this repo ready for pilot: a starter PILOT.md in its checkout, pilot's labels and Ideas milestone on GitHub, and Claude Code's hooks and permissions on this machine";
        var key = SetupKeyOf(target);
        var hit = SetupHit(target);
        return Presses.Button(key, hit,
            () => Layout.Builder.Button("Set up", Layout.ButtonKind.Standard, () => _ = SetupAsync(line), UiThemes.Current, tooltip: tip, hit: new HitResult.ButtonHit(hit)),
            _ => CardsView<TSurface>.Dead("Setting up…"));
    }

    // The checkout cell: the main checkout in words, or for a joined repo its worst clone; a read error under it, in the colour of today's.
    // A clone sub-row asks for the words alone (errorLine false): its read error is under its folder, in the column that always shows.
    private static Layout.Node CheckoutCell(RepoLine line, bool errorLine = true)
    {
        var errors = line.Joined ? line.Clones.SelectMany(c => c.Status.Errors) : line.Status.Errors;
        var error = errors.FirstOrDefault();
        var text = line.Joined ? line.ClonesText : line.Main;
        var color = line.Joined
            ? line.Clones.Any(c => c.Status.Errors.Length > 0) ? Failing : line.Clones.Any(c => c.Status.Dirty) ? Waiting : Body
            : line.Status.Dirty ? Waiting : Body;
        var words = Layout.Builder.Text(text, 13f, color).Whole(text).RowH(22f);
        return !errorLine
            ? Layout.Builder.VStack(words)
            : Layout.Builder.VStack(words, Layout.Builder.Text(error ?? "", 11f, Failing).Whole(error).RowH(18f));
    }

    // The flights in a count; a joined repo's is the sum, with the split by node as its tooltip.
    private static Layout.Node FlightsText(RepoLine line)
    {
        var text = Layout.Builder.Text(line.Status.Flights == 0 ? "" : $"{line.Status.Flights} {(line.Status.Flights == 1 ? "flight" : "flights")}", 12f, Dim);
        return line.Joined && line.FlightSplit.Length > 0 ? text.WithTooltip(line.FlightSplit) : text;
    }

    // One clone of a joined repo under its row: its node, folder, checkout words, worktree count, its own flights and a New flight where this
    // node is. Over the same columns as the repo row, one step in; its worktrees follow it one step further.
    private Layout.Node CloneRow(RepoLine clone, IReadOnlyList<ListColumn> columns)
    {
        var node = clone.Node?.Name ?? "";
        var path = clone.Status.Path;
        var target = OnNewFlight is not null && clone.Node is { Here: true };
        var error = clone.Status.Errors.FirstOrDefault();
        // With no New flight and no read error the row is one line: an empty second line would only be a gap inside its fill.
        var oneLine = !target && error is null;
        var cells = new List<Layout.Node>
        {
            Layout.Builder.HStack(
                Layout.Builder.Spacer().WFixed(IndentWidth),
                // The Node column carries the name; this cell is the arrow and the folder.
                oneLine
                    ? Layout.Builder.VStack(Layout.Builder.Text($"↳ {path}", 13f, Bright).Whole(path).RowH(CloneLine)).WStar()
                    : Layout.Builder.VStack(
                            Layout.Builder.Text($"↳ {path}", 13f, Bright).Whole(path).RowH(22f),
                            // The second line: the clone's read error and its New flight. With no button the error is the line's one cell, so
                            // a cut error ends at the cell with no gap beside it; its whole text is on hover either way.
                            !target
                                ? Layout.Builder.Text(error ?? "", 11f, Failing).Whole(error).RowH(18f)
                                : Layout.Builder.HStack(
                                        error is null ? Layout.Builder.Spacer().WStar() : Layout.Builder.Text(error, 11f, Failing).WStar().Whole(error),
                                        Layout.Builder.Text("New flight", 11f, Link, TextAlign.Center).Pad(6f, 0f).WAuto().BgHover(RowHoverBg)
                                            .Follows(new HitResult.ButtonHit($"repo:{clone.Key}:new-flight"), _ => OnNewFlight?.Invoke(clone))
                                            .WithTooltip($"Start a flight on one of this repo's issues, in {node}'s clone"))
                                    .WithGap(6f).RowH(18f))
                        .WStar()),
            CheckoutCell(clone, errorLine: false),
            Layout.Builder.Spacer(),
            ListTable.Top(Layout.Builder.Text(clone.WorktreesText, 13f, Body)),
            ListTable.Top(FlightsText(clone)),
        };
        cells.Insert(1, ListTable.Top(Layout.Builder.Text(node, 13f, Body).Whole(node)));
        // A one-line row is declared as its line and padding, not a fixed height: a terminal gives a pixel height a cell per 16 units, so 30
        // fixed took two cells with the second empty, and a line with its padding takes one (pilot #1077). The window draws 30 either way.
        var row = oneLine
            ? Table.Row(columns, Layout.Builder.Spacer(), cells, padY: 4f, line: CloneLine).WStar()
            : Table.Row(columns, Layout.Builder.Spacer(), cells, padY: 4f).RowH(WorktreeRowHeight);
        return row
            .Bg(WorktreeBg)
            .BgHover(RowHoverBg);
    }

    // An open PR: its number and title (a click opens its flight's page, else its row on the Pull requests page, else GitHub), then draft or ready and where its checks stand.
    private Layout.Node PullText(RepoLine repo, PullLine pull)
    {
        var github = repo.Status.GitHub;
        var route = pull.Pr.Flight is { } code && OnFlightCode is { } flight
            ? (Action?)(() => flight(code))
            : RowRoute(github, pull);
        var cells = new List<Layout.Node>
        {
            PullRequestLink.Of(_links, $"pr:{pull.Pr.Number}", pull.Text, $"{github}#{pull.Pr.Number}", pull.Pr.Url, OnOpen, route,
                pull.Pr.Flight is { } c ? $"flight {c}'s page" : "the Pull requests page", Link, RowHoverBg, pull.Text.Length > TextFits, fill: true),
        };
        // Labels as the wizard shows an issue's: dim, after the title; a fixed share so a long list cannot push the checks off.
        if (pull.Pr.Labels.Length > 0)
        {
            cells.Add(Layout.Builder.Text(pull.Labels, 11f, Dim, TextAlign.Far).WFixed(110f).WithTooltip(pull.Labels));
        }
        cells.Add(Layout.Builder.Text(pull.Readiness, 11f, Dim).WAuto());
        cells.Add(Layout.Builder.Text(pull.Checks, 11f, ChecksColor(pull.Checks)).WAuto());
        return Layout.Builder.HStack([.. cells]).WithGap(8f).RowH(18f);
    }

    // The PR's row on the Pull requests page, when the host has that page and the node lists the PR; else null: the browser's.
    private Action? RowRoute(string? github, PullLine pull) =>
        github is not null && OnPullRequest is { } open && PullRequestLinks.Lists(PullRequests, github, pull.Pr.Number)
            ? () => open(github, pull.Pr.Number)
            : null;

    // Chars of a PR line's text that fit its column without a cut at the usual width: longer ones carry the whole text as a tooltip.
    private const int TextFits = 28;

    /// <summary>The legs the window knows (#954), set by the chrome: a worktree's flying leg and its session's leg say what they are for.</summary>
    public LegBook Legs { get; set; } = LegBook.Empty;

    private LegTip? ActionTip(WorktreeLine worktree) =>
        worktree.ActionLeg is { } leg && worktree.FlightCode is { } code ? Legs.Find(worktree.Node, code, leg) : null;

    private LegTip? WorkerTip(WorktreeLine worktree) => worktree.Session is { } session ? Legs.Find(session) : null;

    // One worktree of a repo, under it: its branch with its flight, the diff against the default branch, its session and what
    // it last said, what waits on the controller, and its PR. Not a row the arrows step through, but every link is a click.
    private Layout.Node WorktreeRow(RepoLine repo, WorktreeLine worktree, IReadOnlyList<ListColumn> columns, int depth)
    {
        var activityColor = worktree.Activity switch { "working" => Working, "waiting" => Waiting, "idle" => Body, _ => Dim };
        var session = worktree.Session is { } line
            ? Layout.Builder.VStack(
                Layout.Builder.HStack(
                    Layout.Builder.Text(worktree.Activity, 12f, activityColor).WAuto().Selectable(),
                    Layout.Builder.Text(line.Name, 12f, Link).WStar().BgHover(RowHoverBg)
                        .Follows(new HitResult.ButtonHit($"repo:{repo.Key}:session:{line.Key}"), _ => OnSession?.Invoke(line)).WithLegTip(line.Name, WorkerTip(worktree))).WithGap(8f).RowH(20f),
                Layout.Builder.Text(worktree.LastMessage, 11f, Dim).Selectable().RowH(18f))
            : Layout.Builder.VStack(Layout.Builder.Text(worktree.Activity, 12f, activityColor).Selectable().RowH(20f), Layout.Builder.Spacer().RowH(18f));
        var flight = worktree.FlightCode is { } code
            ? Layout.Builder.Text($"✈ {code}", 12f, Link).BgHover(RowHoverBg)
                .Follows(new HitResult.ButtonHit($"repo:{repo.Key}:flight:{code}"), _ => OnFlight?.Invoke(worktree))
            : Layout.Builder.Text("no flight", 12f, Dim).Selectable();
        var pull = worktree.Pull is { } pr
            ? PullRequestLink.Of(_links, $"repo:{repo.Key}:pr:{pr.Pr.Number}", $"PR #{pr.Pr.Number}", $"{repo.Status.GitHub}#{pr.Pr.Number}", pr.Pr.Url, OnOpen,
                RowRoute(repo.Status.GitHub, pr), "the Pull requests page", Link, RowHoverBg, mayBeCut: false, fill: false)
            : Layout.Builder.Text("no PR", 12f, Dim).Selectable();
        var cells = new List<Layout.Node>
        {
            Layout.Builder.HStack(
                Layout.Builder.Spacer().WFixed(Indent(depth)),
                Layout.Builder.VStack(
                        Layout.Builder.Text($"↳ {worktree.Branch}", 13f, Body).Selectable().RowH(22f),
                        PlaneLink.Of(_links, $"repo:{repo.Key}:plane:{worktree.Name}", worktree.Name, worktree.Status.Path, worktree.Node ?? repo.Node, OnOpenPath, PlaneInk(Palette.Current), Dim, RowHoverBg).RowH(18f))
                    .WStar()),
            ListTable.Top(Layout.Builder.Text(worktree.DiffStat, 13f, worktree.Status.Dirty ? Waiting : Body).Selectable()),
            session,
            // What waits on the controller, and under it on the row's second line what the flight is doing (#1854): one line ending in an ellipsis with the whole text on hover.
            worktree.Doing is { } doing
                ? Layout.Builder.VStack(
                    Layout.Builder.Text(worktree.Action, 12f, worktree.CardWaiting ? Waiting : Dim).Selectable().WithLegTip(worktree.Action, ActionTip(worktree)).RowH(20f),
                    Layout.Builder.Text(doing, 11f, Body).RowH(18f).WithTooltip(worktree.DoingTip ?? doing))
                : ListTable.Top(Layout.Builder.Text(worktree.Action, 12f, worktree.CardWaiting ? Waiting : Dim).Selectable().WithLegTip(worktree.Action, ActionTip(worktree))),
            Layout.Builder.VStack(flight.RowH(20f), pull.RowH(18f)),
        };
        if (_marked)
        {
            cells.Insert(1, ListTable.Top(Layout.Builder.Text("", 12f, Dim)));
        }
        // The row carries the doing line whole too: a narrow page drops the action column, and the line with it.
        return Table.Row(columns, Layout.Builder.Spacer(), cells, padY: 4f)
            .RowH(WorktreeRowHeight)
            .Bg(WorktreeBg)
            .BgHover(RowHoverBg)
            .Whole(worktree.DoingTip);
    }
}

/// <summary>What the Repos page and the wizard ask of the node besides reading: <c>sync-repos</c> and <c>create-issue</c>.</summary>
internal static class RepoActions
{
    /// <returns>What the sync did to each tracked repo.</returns>
    /// <exception cref="InvalidOperationException">The node refused it, with its words.</exception>
    public static async Task<RepoSyncOutcome[]> SyncAsync(NodeClient client, string who, CancellationToken cancellationToken)
    {
        var result = (await client.SendAsync(new CommandRequest { Verb = Verbs.SyncRepos, Target = Verbs.NodeTarget, Who = who }, cancellationToken)).Response;
        return result is { Ok: true } ? RepoSyncOutcome.Parse(result.Made) : throw new InvalidOperationException(result?.Error ?? "the node did not answer");
    }

    /// <returns>What the setup did to each of the repo's items.</returns>
    /// <exception cref="InvalidOperationException">The node refused it, with its words.</exception>
    public static async Task<RepoSetupOutcome[]> SetupAsync(NodeClient client, string repoPath, string who, CancellationToken cancellationToken)
    {
        var result = (await client.SendAsync(new CommandRequest { Verb = Verbs.SetupRepo, Target = Verbs.RepoTarget(repoPath), Who = who }, cancellationToken)).Response;
        return result is { Ok: true } ? RepoSetupOutcome.Parse(result.Made) : throw new InvalidOperationException(result?.Error ?? "the node did not answer");
    }

    /// <returns>The issue made, as the wizard lists issues.</returns>
    /// <exception cref="InvalidOperationException">The node refused it, with its words.</exception>
    public static async Task<IssueInfo> CreateIssueAsync(NodeClient client, string repoPath, string title, string? body, string who, CancellationToken cancellationToken)
    {
        var result = (await client.SendAsync(new CommandRequest
        {
            Verb = Verbs.CreateIssue, Target = Verbs.RepoTarget(repoPath), Args = body is { Length: > 0 } ? [title, body] : [title], Who = who,
        }, cancellationToken)).Response;
        return result is { Ok: true, Made: { } made } && int.TryParse(made, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? new IssueInfo { Number = number, Title = title }
            : throw new InvalidOperationException(result?.Error ?? "the node did not answer");
    }
}
