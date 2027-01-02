using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The node a row came from, as a merged page marks it: where it is reached, and its name in a word (<c>SE1</c>, its
/// machine prefix, else its machine's name). One node heard at two addresses is already one by then
/// (<see cref="FleetWatch.Feeds"/> drops the second by its stream).
/// </summary>
/// <param name="Key">
/// What the node selection keeps and a row's key is prefixed with: where it is reached, which a feed keeps until its node was proved somewhere else.
/// Not its stream, which a feed knows only once its snapshot is in, so a key taken a moment earlier would not hold.
/// </param>
/// <param name="Where">This window's socket, or <c>host:port</c> on the LAN: where a command for its rows goes.</param>
/// <param name="Name">What the Node column and the header's pills say.</param>
/// <param name="Here">Whether it is the node this window flies.</param>
internal sealed record NodeMark(string Key, string Where, string Name, bool Here)
{
    /// <summary>The node's machine name (<c>SE1</c>) when known: what is held for it is found by that, so a node heard at a new address keeps its pairing.</summary>
    public string? HeldName { get; init; }

    /// <summary>Whether it is connected through the relay (<see cref="NodeSummary.ThroughRelay"/>): its rows are of what is in play alone, and much of the rest is not shown or done.</summary>
    public bool Remote { get; init; }

    /// <summary>The mark for a node as its feed knows it: its prefix, else its machine, else the name it announced, else where it is.</summary>
    public static NodeMark For(string where, bool here, NodeSummary summary, string? calledHere = null) =>
        new(where, where,
            summary.Node is { } node ? (node.MachinePrefix.Length > 0 ? node.MachinePrefix : node.MachineName) : calledHere ?? where, here)
        {
            Remote = summary is { Connected: true, ThroughRelay: true },
        };
}

/// <summary>
/// Which nodes the pages show: all (none picked, the default), one, or several. One per window, shared by every page and
/// the cards panel, so it holds across a page switch; kept in memory, as a window's selection is.
/// </summary>
internal sealed class NodeFilter
{
    internal static (RGBAColor32 Bg, RGBAColor32 Hover) Lit => UiThemes.LitNow;

    // Swapped whole, never changed in place: the render thread picks, and the pages are merged off it (pilot-gui builds
    // them on a background task), so a reader always sees one whole set.
    private System.Collections.Immutable.ImmutableHashSet<string> _picked = System.Collections.Immutable.ImmutableHashSet.Create<string>(StringComparer.Ordinal);

    /// <summary>The nodes there are to pick from, this window's first; set by each merge.</summary>
    public IReadOnlyList<NodeMark> Choices { get; set; } = [];

    /// <summary>The keys picked; empty is All nodes.</summary>
    public IReadOnlySet<string> Picked => Volatile.Read(ref _picked);

    /// <summary>Goes up on every pick, so whoever builds the pages knows to build them again now.</summary>
    public int Revision => Volatile.Read(ref _revision);

    private int _revision;

    /// <summary>Whether every node is shown: none picked, or none picked is among the nodes there are now.</summary>
    public bool All => Volatile.Read(ref _picked) is var picked && !Choices.Any(c => picked.Contains(c.Key));

    /// <summary>Whether rows of <paramref name="node"/> are shown; an unmarked row is this window's node's.</summary>
    public bool Shows(NodeMark? node) => All || (Volatile.Read(ref _picked) is var picked && (node is null ? Choices.FirstOrDefault(c => c.Here) is { } here && picked.Contains(here.Key) : picked.Contains(node.Key)));

    /// <summary>Picks exactly <paramref name="keys"/>: what a place the window goes back to had picked.</summary>
    public void Restore(IEnumerable<string> keys)
    {
        Volatile.Write(ref _picked, _picked.Clear().Union(keys));
    }

    /// <summary>Shows every node again.</summary>
    public void ShowAll()
    {
        Volatile.Write(ref _picked, _picked.Clear());
        Interlocked.Increment(ref _revision);
    }

    /// <summary>Adds <paramref name="key"/> to the nodes shown, or takes it out again: one pick is one node, two are several.</summary>
    public void Toggle(string key)
    {
        Volatile.Write(ref _picked, _picked.Contains(key) ? _picked.Remove(key) : _picked.Add(key));
        Interlocked.Increment(ref _revision);
    }

    /// <summary>
    /// A click on a node's pill: that node alone, as a pick of one; with Shift held, it is added to the pick or taken out of
    /// it, so several are shown (SE1, 2026-10-25: a plain click added to the pick, so narrowing to one took two clicks).
    /// </summary>
    public void Pick(string key, InputModifier modifiers)
    {
        if ((modifiers & InputModifier.Shift) != 0)
        {
            Toggle(key);
            return;
        }
        Volatile.Write(ref _picked, _picked.Clear().Add(key));
        Interlocked.Increment(ref _revision);
    }

    /// <summary>The value of the All nodes segment: no node's key (a key is where a node is reached).</summary>
    internal const string AllValue = "\u0001all";

    /// <summary>
    /// The list id and cursor the library's Segmented takes. Every segment carries its own hit (<c>nodes:*</c>), which the library
    /// keeps over its list-item one, so no painted row is an item of this list. Since 11.129 (DIR.Lib#389) the library declares no
    /// list for a bar whose every segment has its own hit, so the bar never wins the arrow keys from the page's own list (11.128
    /// declared it, and on a terminal frame Up/Down stopped moving the page's row:
    /// <c>HeaderBarTests.TheBarsSegmentsStayOffTheArrowWalkSoAPagesListKeepsItsKeys</c>,
    /// <c>TerminalHeaderTests.ThePagesListKeepsUpAndDownWithTheBarsOnTheFrame</c>).
    /// </summary>
    internal const string BarListId = "header:nodes";

    // One cursor per window (the filter is per window), so the bar can never move a page's own row cursor. No row is its item,
    // since every segment has its own hit (see BarListId).
    private readonly ListCursor _cursor = new();

    /// <summary>
    /// The header's node bar (PIL1713): one joined accent bar, All nodes first, then each node, the shown ones chosen; nothing while
    /// there is one node. A down node keeps its "last heard" wording (the library has no per-segment ink to dim it, see the DIR.Lib follow-up).
    /// It wraps (DIR.Lib#389): a fleet whose bar is wider than the page breaks onto rows, each a joined bar inside the page, every word kept,
    /// where the unwrapped bar ran past a narrow page (PageTextOverlapTests' many-nodes sweep).
    /// </summary>
    public IEnumerable<Layout.Node> Pills(Palette? night = null)
    {
        if (Choices.Count < 2)
        {
            yield break;
        }
        var all = All;
        var options = new List<Layout.ButtonGroupOption<string>> { new(AllValue, "All nodes") { Hit = new HitResult.ButtonHit("nodes:all") } };
        foreach (var choice in Choices)
        {
            var down = Down.TryGetValue(choice.Key, out var since);
            options.Add(new(choice.Key, Label(choice, since, down)) { Hit = new HitResult.ButtonHit($"nodes:{choice.Key}") });
        }
        IReadOnlySet<string> chosen = all ? new HashSet<string> { AllValue } : new HashSet<string>(Choices.Select(c => c.Key).Where(Picked.Contains), StringComparer.Ordinal);
        yield return Bar(options, chosen, (value, modifiers) =>
        {
            if (value == AllValue)
            {
                ShowAll();
            }
            else
            {
                Pick(value, modifiers);
            }
        }, _cursor, BarListId, night);
    }

    /// <summary>
    /// The one node bar both headers draw (PIL1728): a joined, fully round accent bar of <paramref name="options"/> (each with its own
    /// hit and its words), <paramref name="chosen"/> lit, wrapping onto rows on a narrow page. The header's multi-pick bar and the
    /// chat's single-choice bar differ only in their options, what is chosen and what a press does; the Segmented call is here once.
    /// </summary>
    internal static Layout.Node Bar(IReadOnlyList<Layout.ButtonGroupOption<string>> options, IReadOnlySet<string> chosen,
        Action<string, InputModifier> pressed, ListCursor cursor, string listId, Palette? night = null) =>
        Layout.Builder.SegmentedMany<string>([.. options], chosen, pressed, UiThemes.For(night ?? Palette.Current), cursor, listId, SegmentedLook.Accent, wrap: true, fontSize: 12f);

    /// <summary>The choices whose node was heard but cannot be reached now, by key, with when it went quiet (none when that is not known); set by each merge.</summary>
    public IReadOnlyDictionary<string, DateTimeOffset?> Down { get; set; } = new Dictionary<string, DateTimeOffset?>();

    /// <summary>A pill for a node that cannot be reached: its name and when it was last heard, so it reads as last known.</summary>
    internal static string Label(NodeMark node, DateTimeOffset? downSince, bool down) =>
        !down ? Label(node) : $"{Label(node)} · {(downSince is { } since ? $"last heard {since.ToLocalTime():HH:mm}" : "last heard earlier")}";

    /// <summary>
    /// A node's pill: its name, and "(this)" for the node this window runs against, which the page's lines call "this node"
    /// (in maintenance, its usage). Without it nothing on screen said which pill that was (SE1, 2026-10-27). And "(remote)" for one that is connected through the relay, on every page: that is why less of it is shown there.
    /// </summary>
    internal static string Label(NodeMark node) => node.Here ? $"{node.Name} (this)" : node.Remote ? $"{node.Name} (remote)" : node.Name;

    /// <summary>The pills in a line, for a dump or a test: <c>[All nodes] SE1 LE1</c>, the lit ones bracketed.</summary>
    public string Line() =>
        Choices.Count < 2 ? "" : string.Join(" ", new[] { All ? "[All nodes]" : "All nodes" }.Concat(Choices.Select(c => !All && _picked.Contains(c.Key) ? $"[{PillName(c)}]" : PillName(c))));

    private string PillName(NodeMark c) => Down.TryGetValue(c.Key, out var since) ? Label(c, since, true).Replace(" (this)", "") : c.Name;
}

/// <summary>
/// The window's one choice of what the pages list (#1894): what has <see cref="InPlay"/> (left the gate), what is <see cref="Planned"/> (at the
/// gate with no session working on it), or <see cref="Everything"/>. Kept in the GUI's file as <see cref="PlayChoices.Key"/> words.
/// </summary>
internal enum PlayChoice
{
    /// <summary>What has left the gate and still moves: the default.</summary>
    InPlay,

    /// <summary>What waits at the gate, in the order admission takes it.</summary>
    Planned,

    /// <summary>All of it.</summary>
    Everything,
}

/// <summary>The words of a <see cref="PlayChoice"/>: its label on the bar, its key in the saved file and its hit id.</summary>
internal static class PlayChoices
{
    /// <summary>The label on the bar.</summary>
    public static string Label(PlayChoice choice) => choice switch { PlayChoice.Planned => "Planned", PlayChoice.Everything => "Everything", _ => "In play" };

    /// <summary>The word the saved file keeps.</summary>
    public static string Key(PlayChoice choice) => choice switch { PlayChoice.Planned => "planned", PlayChoice.Everything => "everything", _ => "in-play" };

    /// <summary>The choice a saved word names; an unknown word is <see cref="PlayChoice.InPlay"/>.</summary>
    public static PlayChoice Parse(string? key) => key switch { "planned" => PlayChoice.Planned, "everything" => PlayChoice.Everything, _ => PlayChoice.InPlay };

    /// <summary>The bar's hit id of a choice: <c>play:in-play</c>, <c>play:planned</c>, <c>play:everything</c>.</summary>
    public static string Hit(PlayChoice choice) => $"play:{Key(choice)}";
}

/// <summary>The Planned segment of a page that has things to plan, with their count (<c>Planned 48</c>). A page with nothing that can be planned (Sessions) has none, so its bar offers no Planned.</summary>
/// <param name="Count">How many are planned; null shows the word alone.</param>
internal readonly record struct PlannedSegment(int? Count = null)
{
    /// <summary>The segment's words: <c>Planned</c>, with the count when there is one.</summary>
    public string Label => Count is { } n ? $"Planned {n}" : "Planned";
}

/// <summary>
/// What the pages show of what is done and what waits: <b>In play</b> (the default) keeps what has left the gate and lets the rest get out of the
/// way, <b>Planned</b> lists what waits at the gate, <b>Everything</b> shows all. One per window, shared by the Home, Sessions, Flights and Jobs pages and the cards panel, so it
/// holds across a page switch. Each view filters its own tree with it, so the screens stay whole for Home and the jumps
/// between pages, which need the rows that are done. The choice is kept in memory, as the node selection is, and also in a
/// small per-user file when one is given (<see cref="DefaultFile"/>): read when the window starts, written when it flips.
/// </summary>
internal sealed class PlayFilter
{
    private static RGBAColor32 ClauseColor => Palette.Current.Link;

    /// <summary>How long a finished job stays in play, counted back from the screen's moment.</summary>
    public static readonly TimeSpan JobsFinished = Pilot.Contracts.InPlayWindows.JobsFinished;

    /// <summary>The GUI's per-user file beside the node's data, <c>%LOCALAPPDATA%\pilot2\gui.json</c>.</summary>
    public static string DefaultFile => Path.Combine(NodeSocket.DefaultDataFolder, "gui.json");

    private readonly string? _file;

    /// <param name="file">
    /// The file the choice is kept in, or null to keep it in memory only. A missing, unreadable or malformed file is In play,
    /// the default; a file that cannot be written leaves the choice standing for this window.
    /// </param>
    public PlayFilter(string? file = null)
    {
        _file = file;
        Choice = Load(file);
    }

    /// <summary>The choice: In play until a click on another pill or on a page's hidden clause.</summary>
    public PlayChoice Choice { get; private set; }

    /// <summary>Whether only what is in play is shown.</summary>
    public bool InPlay => Choice == PlayChoice.InPlay;

    /// <summary>Whether only what is planned is shown (a page with nothing planned shows what In play does).</summary>
    public bool Planned => Choice == PlayChoice.Planned;

    /// <summary>Shows everything, as the pill and the hidden clause do.</summary>
    public void ShowEverything() => Set(PlayChoice.Everything);

    /// <summary>Shows only what is in play again.</summary>
    public void ShowInPlay() => Set(PlayChoice.InPlay);

    /// <summary>Shows what is planned: what waits at the gate.</summary>
    public void ShowPlanned() => Set(PlayChoice.Planned);

    /// <summary>Takes <paramref name="choice"/> and keeps it in the file.</summary>
    public void Show(PlayChoice choice) => Set(choice);

    private void Set(PlayChoice choice)
    {
        if (Choice == choice)
        {
            return;
        }
        Choice = choice;
        Save(_file, choice);
    }

    /// <summary>
    /// Reads the saved choice: <c>"play"</c> names it; an older file's <c>"inPlay"</c> true is In play and false is Everything;
    /// a missing file or key, a malformed file and an unknown value are In play.
    /// </summary>
    private static PlayChoice Load(string? file)
    {
        if (file is null)
        {
            return PlayChoice.InPlay;
        }
        try
        {
            using var stream = File.OpenRead(file);
            using var document = System.Text.Json.JsonDocument.Parse(stream);
            if (document.RootElement is not { ValueKind: System.Text.Json.JsonValueKind.Object } root)
            {
                return PlayChoice.InPlay;
            }
            if (root.TryGetProperty("play", out var word))
            {
                return word.ValueKind == System.Text.Json.JsonValueKind.String ? PlayChoices.Parse(word.GetString()) : PlayChoice.InPlay;
            }
            return root.TryGetProperty("inPlay", out var old) && old.ValueKind == System.Text.Json.JsonValueKind.False ? PlayChoice.Everything : PlayChoice.InPlay;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return PlayChoice.InPlay;
        }
    }

    private static void Save(string? file, PlayChoice choice)
    {
        if (file is null)
        {
            return;
        }
        try
        {
            if (Path.GetDirectoryName(Path.GetFullPath(file)) is { } folder)
            {
                Directory.CreateDirectory(folder);
            }
            File.WriteAllText(file, $"{{ \"play\": \"{PlayChoices.Key(choice)}\" }}\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A choice that cannot be kept still holds for this window.
        }
    }

    /// <summary>The list id the library's Segmented takes. Each segment carries its own hit (<c>play:*</c>), so no row is its item, and since DIR.Lib#389 the library declares no list for the bar, so it leaves a page's arrows alone, as <see cref="NodeFilter.BarListId"/> says.</summary>
    internal const string BarListId = "header:play";

    // The cursor the library's Segmented takes; no row is its item, since each segment has its own hit.
    private readonly ListCursor _cursor = new();

    /// <summary>The header's In play | Planned | Everything bar (PIL1713, #1894): one joined accent bar beside the node bar, the shown one chosen. It wraps as the node bar does, so on a page too narrow for the words the rest go to a row of their own, never past the page.</summary>
    /// <param name="night">The palette of a night bar.</param>
    /// <param name="planned">The page's Planned segment, with its count; null on a page with nothing that can be planned, whose bar is In play | Everything.</param>
    public IEnumerable<Layout.Node> Pills(Palette? night, PlannedSegment? planned)
    {
        Layout.ButtonGroupOption<PlayChoice>[] options =
        [
            new(PlayChoice.InPlay, "In play") { Hit = new HitResult.ButtonHit(PlayChoices.Hit(PlayChoice.InPlay)), Tooltip = "What has left the gate: flying, in review, on layover, circling or on hold, and a flight whose planner works." },
            .. planned is { } segment
                ? (Layout.ButtonGroupOption<PlayChoice>[])[new(PlayChoice.Planned, segment.Label) { Hit = new HitResult.ButtonHit(PlayChoices.Hit(PlayChoice.Planned)), Tooltip = "What waits at the gate with no session working on it, in the order admission takes it." }]
                : [],
            new(PlayChoice.Everything, "Everything") { Hit = new HitResult.ButtonHit(PlayChoices.Hit(PlayChoice.Everything)), Tooltip = "All of it, what is done too." },
        ];
        yield return Layout.Builder.Segmented<PlayChoice>(options, ShownWith(planned), choice => Set(choice), UiThemes.For(night ?? Palette.Current), _cursor, BarListId, SegmentedLook.Accent, wrap: true, fontSize: 12f);
    }

    // The segment the bar lights: a page with no Planned shows what In play does while the window's choice is Planned, so it is In play that is lit there. The choice itself stands for the pages that have one.
    private PlayChoice ShownWith(PlannedSegment? planned) => planned is null && Planned ? PlayChoice.InPlay : Choice;

    /// <summary>The pills in a line, for a dump or a test: <c>[In play] Planned 48 Everything</c>, the shown one bracketed; with no <paramref name="planned"/>, <c>[In play] Everything</c>.</summary>
    public string Line(PlannedSegment? planned)
    {
        var shown = ShownWith(planned);
        string Name(PlayChoice c) => c == PlayChoice.Planned && planned is { } segment ? segment.Label : PlayChoices.Label(c);
        return string.Join(" ", new[] { PlayChoice.InPlay, PlayChoice.Planned, PlayChoice.Everything }.Where(c => c != PlayChoice.Planned || planned is not null).Select(c => c == shown ? $"[{Name(c)}]" : Name(c)));
    }

    /// <summary>The counts' text size in the bar, design units: what <see cref="TopBar"/> puts on the bar's baseline.</summary>
    public const float TextSize = 15f;

    /// <summary>
    /// A page's count in the header: <paramref name="counts"/>, then <paramref name="hidden"/> (<c>29 landed hidden</c>) as a
    /// click that switches to Everything, so what is out of view is named and one click away.
    /// </summary>
    public static IEnumerable<Layout.Node> Summary(PlayFilter? play, string counts, string? hidden, string action, RGBAColor32 body, RGBAColor32 hover, Palette? night = null)
    {
        // Its words wrap, as the bar flows: a counts line longer than a narrow page's row runs on a second line, not past the page (PIL380).
        yield return WrappedProse.Of(hidden is null ? counts : counts + " ·", TextSize, body).WAuto();
        if (hidden is not null)
        {
            yield return Layout.Builder.Text(hidden, TextSize, night?.Bright ?? ClauseColor, TextAlign.Near, TextAlign.Near)
                .WAuto()
                .BgHover(hover)
                .Follows(new HitResult.ButtonHit(action), _ => play?.ShowEverything());
        }
    }

    /// <summary>
    /// <see cref="Summary"/> with an icon for each count's words: <c>44 flights  ✈ 1  🕒 42  🛬 149</c>. The whole line in words is the tooltip of
    /// every count; the hidden one's says what its click does.
    /// </summary>
    public static IEnumerable<Layout.Node> Marks(PlayFilter? play, IReadOnlyList<CountMark> marks, CountMark? hidden, string action, RGBAColor32 body, RGBAColor32 hover, Palette? night = null)
    {
        var words = string.Join(" · ", marks.Select(m => m.Text));
        yield return Layout.Builder.WrapH([.. marks.Select(m => Mark(m, body, selectable: true).WithTooltip(words).WAuto())]).WithGap(MarkGap).WAuto().HAuto();
        if (hidden is not null)
        {
            yield return Mark(hidden, night?.Bright ?? ClauseColor, selectable: false)
                .WAuto()
                .BgHover(hover)
                .Follows(new HitResult.ButtonHit(action), _ => play?.ShowEverything())
                .WithTooltip($"{hidden.Text}: click to show everything");
        }
    }

    // The icon and its number are two leaves, the icon in a slot of its own width: an emoji is measured with the UI face, which has none, as no width at
    // all, and the next count was drawn over it. Where no font has the icon (a Linux desktop with no emoji font) the number still stands.
    private static Layout.Node Mark(CountMark mark, RGBAColor32 ink, bool selectable)
    {
        Layout.Node Said(string text, TextAlign align)
        {
            var leaf = Layout.Builder.Text(text, TextSize, ink, align, TextAlign.Near);
            return selectable ? leaf.Selectable() : leaf;
        }
        return mark.Icon is { } icon
            ? Layout.Builder.HStack(Said(icon.Emoji, TextAlign.Center).WFixed(IconWidth), Said(mark.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), TextAlign.Far).WAuto()).WithGap(IconGap)
            : Said(mark.Text, TextAlign.Far).WAuto();
    }

    /// <summary>The slot an icon stands in: an emoji at the counts' size, and two cells of a terminal.</summary>
    private const float IconWidth = 20f;

    /// <summary>The room between an icon and its number.</summary>
    private const float IconGap = 3f;

    /// <summary>The room between two counts of <see cref="Marks"/>.</summary>
    private const float MarkGap = 14f;
}

/// <summary>
/// Every page's screen for the nodes a window shows: each node's rows merged, marked with their node when there is more
/// than one, and filtered by the window's <see cref="NodeFilter"/>.
/// </summary>
internal sealed record FleetPages(SessionsScreen Sessions, FlightsScreen Flights, JobsScreen Jobs, IReadOnlyList<JobRow> JobRows, CardsScreen Cards, ReposScreen? Repos = null, SummaryShelf? Summaries = null, IReadOnlyList<MachineLine>? Machines = null, PullRequestsScreen? PullRequests = null, IdeasScreen? Ideas = null)
{
    /// <summary>Whether a feed's <see cref="NodeFeed.Reach"/> says its node cannot be reached: down since a first failed try or a drop. The one test the panel's held lines and the flights' stale marks share.</summary>
    private static bool Unreachable((bool Connected, DateTimeOffset? DownSince) reach) => !reach.Connected && reach.DownSince is not null;

    /// <summary>
    /// A job handed to another node is two rows: the mirror on the node of its owner and the node-owned row on the node it runs on. A page that
    /// shows both shows the job once, as the running node's row saying whose it is (<c>for SE1 · PIL229/leg</c>); the mirror stands in only while that
    /// node is not shown or cannot be reached, or does not hold the row (pilot #229). Lists stay in order: a row is dropped or reworded, never moved.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<JobLine>> OneRowPerRemoteJob(IReadOnlyList<(NodeMark Mark, IReadOnlyList<JobLine> Lines, IReadOnlyList<JobRow> Rows, bool Unreachable)> nodes)
    {
        if (!nodes.Any(n => n.Lines.Any(l => l.Row.IsMirror)))
        {
            return [.. nodes.Select(n => n.Lines)];
        }
        // The running node's row, by (node name, id), to the mirror that stands for it.
        var owners = new Dictionary<(string Node, string Id), JobLine>();
        var dropped = new HashSet<JobLine>();
        foreach (var from in nodes)
        {
            foreach (var mirror in from.Lines.Where(l => l.Row.IsMirror && l.Row.RemoteId is { Length: > 0 }))
            {
                if (mirror.Row.RemoteId is not { Length: > 0 } remoteId)
                {
                    continue;
                }
                var target = nodes.FirstOrDefault(n => !n.Unreachable && string.Equals(n.Mark.Name, mirror.Row.Node, StringComparison.OrdinalIgnoreCase) && n.Rows.Any(r => r.Id == remoteId));
                if (target.Lines is not null && !ReferenceEquals(target.Lines, from.Lines))
                {
                    dropped.Add(mirror);
                    owners[(target.Mark.Name, remoteId)] = mirror with { Node = from.Mark };
                }
            }
        }
        return [.. nodes.Select(n => (IReadOnlyList<JobLine>)[.. n.Lines.Where(l => !dropped.Contains(l)).Select(l => !l.Row.IsMirror && owners.TryGetValue((n.Mark.Name, l.Id), out var mirror)
            ? l with { For = $"for {mirror.Node?.Name} · {mirror.For}", MirrorKey = mirror.Key }
            : l)])];
    }

    /// <summary>
    /// Merges <paramref name="feeds"/> (this window's node first, then the others, each node once). This window's node's
    /// rows stay unmarked while it is the only node to choose, as they were before there was a fleet; another node's rows are
    /// marked always. The header's source is this window's node's.
    /// </summary>
    public static FleetPages Merge(IReadOnlyList<(NodeMark Mark, NodeFeed Feed)> feeds, NodeFilter filter, DateTimeOffset now)
    {
        RenderThread.NoteBuild("FleetPages.Merge");
        // A node that was heard and cannot be reached keeps its pill (dimmed, labelled last heard), as its row keeps its last
        // known state; one never heard stays out. Its rows keep their stale marks, and its commands stay refused.
        var offered = feeds.Select(f => (f.Mark, f.Feed, Reach: f.Feed.Reach)).Where(f => f.Mark.Here || f.Reach.Connected || (Unreachable(f.Reach) && f.Feed.Node is not null)).ToList();
        filter.Choices = [.. offered.Select(f => f.Mark)];
        filter.Down = offered.Where(f => !f.Mark.Here && Unreachable(f.Reach)).ToDictionary(f => f.Mark.Key, f => f.Reach.DownSince);
        var several = filter.Choices.Count > 1;
        var shown = feeds.Where(f => !several || filter.Shows(f.Mark)).ToList();
        // Another node's rows keep their mark while its stream is down: its last rows are still shown, and unmarked they
        // were taken for this node's, so a card's Its transcript asked this node for DE1's worker ("There is no session
        // b87bef5d", SE1 2026-10-25) and any command on such a row went to the wrong node.
        NodeMark? Mark(NodeMark mark) => several || !mark.Here ? mark : null;

        var here = feeds[0].Feed;
        var hereSessions = here.Screen(now);
        // One node whose rows go unmarked: its own lines are the page's, already in this order, so they are not copied and sorted
        // again at every look (5,441 sessions and 8,574 jobs on DE1, pilot #1443). A fleet's are marked with their node and merged.
        var alone = shown.Count == 1 && Mark(shown[0].Mark) is null;
        // A fleet's lines, each node's marked once and kept, merged in order: each node's are in order already (pilot #1443).
        var sessions = alone ? shown[0].Feed.Screen(now).Lines : Ordered.Merge([.. shown.Select(f => f.Feed.MarkedSessions(Mark(f.Mark), now))], SessionLine.Ordering);
        // Read once per node, so a node that answers between two reads is not both reachable and not: the panel's held lines and
        // the flights' stale marks below read this one answer, which is the state the Fleet page shows too.
        var reach = shown.Select(f => (f.Mark, f.Feed, f.Feed.Reach)).ToList();
        // A flight on a node the window cannot reach is its last known row, marked stale with that node's name: it may be long
        // out of date and its commands cannot go anywhere (pilot #325).
        var flights = FlightLine.Order(reach.SelectMany(f => f.Feed.Flights(now).Lines.Select(l => l with { Node = Mark(f.Mark), Stale = Unreachable(f.Reach) ? f.Mark.Name : null })));
        // A node the window cannot reach shows no rounds: a session's state there may be long out of date.
        var rounds = PrRoundLine.Order(reach.Where(f => !Unreachable(f.Reach)).SelectMany(f => f.Feed.Flights(now).Rounds.Select(r => r with { Node = Mark(f.Mark) })));
        var jobs = alone ? shown[0].Feed.JobsPage(now).Lines : Ordered.Merge(OneRowPerRemoteJob(shown.Select(f => (f.Mark, Lines: f.Feed.MarkedJobs(Mark(f.Mark), now), Rows: f.Feed.Jobs(), Unreachable: Unreachable(f.Feed.Reach))).ToList()), JobLine.Ordering);
        // A node the window cannot reach gives the panel none of its cards, which may be long answered and cannot be commanded
        // now (DE1, 2026-10-26: its stale copy stood on the panel and in its counts for hours). One line each says how many it
        // held, and the node's own answer fills the panel again when it is back.
        var cards = CardsScreen.Merge(
            reach.Where(f => f.Reach.Connected).Select(f => (Mark(f.Mark), f.Feed.Cards())),
            feeds[0].Feed.Cards().Watchtower,
            reach.Select(f => Unreachable(f.Reach) && f.Reach.DownSince is { } since ? HeldNode.Of(f.Mark, since, f.Feed.Cards(), now) : null).OfType<HeldNode>());
        var repoScreens = shown.Select(f => (f.Mark, Screen: f.Feed.Repos(now))).ToList();
        var repos = RepoLine.Fleet(repoScreens.Select(f => (Mark(f.Mark), f.Screen.Lines)));
        // Unread while every shown node still waits for its first read; the page is as old as the oldest read.
        var reposUnread = repoScreens.Count == 0 || repoScreens.All(f => f.Screen.Unread);
        var reposRead = repoScreens.Select(f => f.Screen.ReadAt).ToList();
        // A node's machine as it last sampled it; none from a node that sends no row (an older one), and none from one the window
        // cannot reach, whose last figures may be long out of date.
        var machines = reach.Where(f => !Unreachable(f.Reach)).Select(f => f.Feed.Machine is { } row ? new MachineLine(Mark(f.Mark), row) : null).OfType<MachineLine>().ToList();
        // History is coming while any shown node's has been asked and has not arrived: this window's node's lands first, and a pending
        // jump to a peer's ended row must not stop waiting before the peer's pages are in (PIL1723 R1.1). A peer the window cannot
        // reach is left out, or its wait would never end.
        var coming = here.HistoryComing || reach.Any(f => !f.Mark.Here && f.Reach.Connected && f.Feed.HistoryComing);
        var source = several ? $"{hereSessions.Source} · {filter.Choices.Count} nodes{(filter.All ? "" : $", showing {string.Join(", ", filter.Choices.Where(c => filter.Shows(c)).Select(c => c.Name))}")}" : hereSessions.Source;
        return new FleetPages(
            hereSessions with { Lines = sessions, Source = source, HistoryComing = coming },
            new FlightsScreen(flights, several ? source : here.Flights(now).Source, now) { Admission = here.Flights(now).Admission, Waiters = [.. reach.SelectMany(f => (f.Feed.Flights(now).Admission?.PeerWaiters ?? []).Select(w => w.ToItem(Mark(f.Mark)?.Name ?? "")))], Rounds = rounds, Archived = [.. reach.Where(f => !Unreachable(f.Reach) && f.Feed.ArchivedFlights > 0).Select(f => new ArchivedNode(Mark(f.Mark), f.Feed.ArchivedFlights))], Read = here.Flights(now).Read, HistoryComing = coming },
            new JobsScreen(jobs, several ? source : here.JobsPage(now).Source, now) { Read = here.JobsPage(now).Read, HistoryComing = coming },
            [.. shown.SelectMany(f => f.Feed.Jobs())],
            cards with { HistoryComing = coming, Down = feeds[0].Feed.Cards().Down, Pairings = here.Reach.Connected ? here.Cards().Pairings : null },
            new ReposScreen(repos, several ? source : hereSessions.Source, now)
            {
                Unread = reposUnread,
                ReadAt = reposUnread || reposRead.Any(r => r is null) ? null : reposRead.Min(),
                Since = repoScreens.Select(f => f.Screen.Since).Where(t => t is not null).Min(),
            },
            // Every node's summaries, shown or not: the card picks the node it asks about, from the window's node selection.
            new SummaryShelf(filter.Choices, feeds.SelectMany(f => f.Feed.Summaries().Select(s => (Key: (f.Mark.Key, s.Scope), Row: s)))
                .ToDictionary(x => x.Key, x => x.Row)),
            machines,
            // Every shown node reads the same GitHub: a PR two of them read is one row, and the page is as old as the oldest read.
            new PullRequestsScreen(PullRequestsRow.Merge(shown.Select(f => f.Feed.PullRequests())), several ? source : hereSessions.Source, now) { Node = here.Node is { } info ? (info.MachinePrefix.Length > 0 ? info.MachinePrefix : info.MachineName) : null },
            // Ideas are GitHub's, the same whichever node reads them: this window's node's.
            here.Ideas(now));
    }
}

/// <summary>
/// The client a row's command goes through: this window's own for its node's rows, and for another node's a client of
/// its own, encrypted to the machine this one was paired with. A node that nothing is held for is never commanded, and shows this machine nothing either.
/// </summary>
internal sealed class FleetClients(NodeClient here, Func<string, bool> granted, Func<string, NodeClient>? remote = null, Func<string, string?>? tokenOf = null, Func<string, string?, bool>? grantedByName = null,
    Pilot.Commands.HeldGrants? store = null, Pilot.Commands.Whereabouts? whereabouts = null) : IDisposable
{
    // This user's, but for a test's own.
    private readonly Pilot.Commands.HeldGrants _store = store ?? Pilot.Commands.NodeTargets.Held();
    private readonly Pilot.Commands.Whereabouts _whereabouts = whereabouts ?? Pilot.Commands.Whereabouts.Of(store ?? Pilot.Commands.NodeTargets.Held());

    // Swapped whole, never changed in place, as is _revoked: For runs on the render thread (a click, a transcript opened)
    // and on the pool at once, and nothing here makes either wait.
    private System.Collections.Immutable.ImmutableDictionary<string, (NodeClient Client, string? Token)> _remote = System.Collections.Immutable.ImmutableDictionary.Create<string, (NodeClient Client, string? Token)>(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, NodeClient>? _connect = remote;
    // Nodes that let this machine in no more, with what was held for them then.
    private System.Collections.Immutable.ImmutableDictionary<string, string?> _revoked = System.Collections.Immutable.ImmutableDictionary.Create<string, string?>(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string?>? _tokenOf = tokenOf;

    // What is held, as the file was last read: For runs on the render thread (a transcript or a log opened, a click),
    // and it read the file on every call. Read again by Refresh, off the render thread (pilot-gui's page builder, every 5 s).
    private HeldView _held = ReadHeld(store ?? Pilot.Commands.NodeTargets.Held());

    // By the node's machine name when it is known, else by the address, for a node that has not said its name yet.
    private string? TokenOf(string where, string? name) => _tokenOf is { } given ? given(where) : Volatile.Read(ref _held).TokenFor(where, name);

    private static string KeyOf(NodeMark node) => node.HeldName ?? node.Where;

    private static HeldView ReadHeld(Pilot.Commands.HeldGrants store)
    {
        try
        {
            return new HeldView(store.Entries);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return HeldView.None;
        }
    }

    /// <summary>
    /// Whether this user may command <paramref name="node"/>: its own node always, another by a grant held and not since
    /// refused as unauthorized (a pairing taken back), until the two are paired anew.
    /// </summary>
    public bool CanSteer(NodeMark? node)
    {
        if (node is null or { Here: true })
        {
            return true;
        }
        return (grantedByName is { } byName ? byName(node.Where, node.HeldName) : granted(node.Where)) && !Volatile.Read(ref _revoked).ContainsKey(KeyOf(node));
    }

    /// <summary>Whether <paramref name="envelope"/> is a node refusing the grant; notes it so the node reads as watch-only.</summary>
    public bool NoteRefusal<T>(NodeMark? node, ResponseEnvelope<T> envelope)
    {
        if (node is not { Here: false } || envelope is not { Success: false, StatusCode: 401 or 403 })
        {
            return false;
        }
        var token = TokenOf(node.Where, node.HeldName);
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _revoked, revoked => revoked.SetItem(KeyOf(node), token));
        return true;
    }

    /// <summary>A new pairing (another than the one refused) lifts a refusal; called with the fleet tick.</summary>
    public void Refresh()
    {
        if (_tokenOf is null)
        {
            Volatile.Write(ref _held, ReadHeld(_store));
        }
        // A key is the node's name, or its address while it has not said one (KeyOf).
        System.Collections.Immutable.ImmutableInterlocked.Update(ref _revoked,
            revoked => revoked.RemoveRange(revoked.Where(r => (_tokenOf is { } given ? given(r.Key) : Volatile.Read(ref _held).HeldUnder(r.Key)) != r.Value).Select(r => r.Key)));
    }

    /// <summary>
    /// The client for <paramref name="node"/>'s rows (null or this window's: its own); null when it is to be commanded
    /// and this user holds no grant for it.
    /// </summary>
    public NodeClient? For(NodeMark? node, bool command = true)
    {
        if (node is null or { Here: true })
        {
            return here;
        }
        if (command && !CanSteer(node))
        {
            return null;
        }
        // A remote client is of one pairing for life, so one built under another (none before Connect, the old one
        // after Forget or over a refusal) is replaced by one of the pairing held now. Two callers racing to make one: the
        // swap that lands keeps its client, the other disposes its own and takes the kept one.
        var token = TokenOf(node.Where, node.HeldName);
        while (true)
        {
            var remote = Volatile.Read(ref _remote);
            var had = remote.TryGetValue(node.Where, out var held);
            if (had && held.Token == token)
            {
                return held.Client;
            }
            var made = (Client: _connect is { } connect ? connect(node.Where) : Reach(node, token), Token: token);
            if (Interlocked.CompareExchange(ref _remote, remote.SetItem(node.Where, made), remote) == remote)
            {
                if (had)
                {
                    held.Client.Dispose();
                }
                return made.Client;
            }
            made.Client.Dispose();
        }
    }

    // A paired node wherever it is, and any other where its row says.
    private NodeClient Reach(NodeMark node, string? token) => Volatile.Read(ref _held).Find(node.Where, node.HeldName) is { } paired
        ? _whereabouts.Connect(paired) : _store.Connect(node.Where, new Pilot.Commands.HeldLookup(node.HeldName, token));

    /// <summary>What a command on a node without a grant says instead.</summary>
    public static string WatchOnly(NodeMark? node) =>
        $"{node?.Name} ({node?.Where}) is not paired with this machine: pair with {node?.Name} to steer";

    public void Dispose()
    {
        foreach (var (client, _) in Interlocked.Exchange(ref _remote, _remote.Clear()).Values)
        {
            client.Dispose();
        }
    }
}
