using DIR.Lib;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>What a Home chip opens.</summary>
internal enum HomeChipKind
{
    Flight,
    Session,
    Job,
}

/// <summary>One flight, session or job on the Home page, as a chip that opens that thing's own page.</summary>
internal sealed record HomeChip(HomeChipKind Kind, string Label, string Tone)
{
    public FlightLine? Flight { get; init; }

    public SessionLine? Session { get; init; }

    public JobLine? Job { get; init; }

    /// <summary>
    /// A flight chip's tone, in a word, from its place and never from the text of its label: flying, in review, held for the waiting places, on hold. Every chip
    /// is the same plain button, so a tone is no colour here: a place's colour is the Flights page's alone (<c>FlightsView.StateColor</c>: In review is the link blue).
    /// </summary>
    internal static string ToneOf(FlightPlace place) => place switch
    {
        FlightPlace.Flying => "flying",
        FlightPlace.InReview => "in review",
        FlightPlace.AtTheGate or FlightPlace.Layover or FlightPlace.Circling => "held",
        FlightPlace.OnHold => "on hold",
        _ => "landed",
    };

    /// <summary>The chip's short brief for its hover (#258): at most <see cref="ChipBrief.MaxLines"/> lines, one per line of text.</summary>
    public string Brief { get; init; } = "";
}

/// <summary>
/// What the Home page shows, in words: whether anything is flying, whether anything waits on the controller, and every
/// flight, session and job on it as a chip, then each shown node's machine. Built from the merged screens of the other pages and the cards.
/// </summary>
/// <param name="Machines">Each shown node's machine (<see cref="FleetPages.Machines"/>); null, as for an older node that sends none, shows no block.</param>
internal sealed record HomeScreen(FlightsScreen Flights, SessionsScreen Sessions, JobsScreen Jobs, CardsScreen Cards, IReadOnlyList<MachineLine>? Machines = null)
{
    /// <summary>The most chips a section shows before it says how many more.</summary>
    public const int MaxChips = 12;

    private static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";

    private static string Join(IEnumerable<string?> parts) => string.Join(" · ", parts.Where(p => p is not null));

    /// <summary>Flights flying, legs flying, live workers and running jobs, or <c>Nothing is flying</c>.</summary>
    public string Flying
    {
        get
        {
            // A stale flight (its node unreachable) is a last known row: it is not counted as flying.
            var places = Places;
            var flights = places.Flying;
            // Only a flight not landed has a leg in the air: a row a node left flying on a landed flight is not one.
            var legs = Flights.Lines.Where(l => l.Stale is null && l.Row.State != FlightState.Landed).Sum(l => l.LegRows.Count(leg => leg.State == LegState.Flying));
            var workers = Sessions.Lines.Count(l => l.IsLive && l.Row.Role == SessionRole.Worker);
            var jobs = Jobs.Lines.Count(l => l.Row.State == JobState.Running);
            // The other places are said beside the flying ones (#1891), from the one count the Flights header and the Fleet line read.
            var waiting = (places with { Flying = 0 }).Text();
            return flights + legs + workers + jobs == 0 && waiting.Length == 0
                ? "Nothing is flying"
                : Join([
                    flights > 0 ? Count(flights, "flight flying", "flights flying") : null,
                    legs > 0 ? Count(legs, "leg flying", "legs flying") : null,
                    workers > 0 ? Count(workers, "live worker", "live workers") : null,
                    jobs > 0 ? Count(jobs, "job running", "jobs running") : null,
                    waiting.Length > 0 ? waiting : null,
                ]);
        }
    }

    /// <summary>The flights of nodes that answer, counted by place (<see cref="FlightPlaceCounts"/>); a stale flight's last known row is not counted.</summary>
    private FlightPlaceCounts Places => FlightPlaceCounts.Of(Flights.Lines.Where(l => l.Stale is null).Select(l => l.Row), Flights.Lines.Where(l => l.Stale is null).SelectMany(l => l.LegRows));

    /// <summary>Open cards that are ringing and for you, PRs cleared to land and moves that failed, or <c>Nothing waits on you</c>. A flight held for a connection is not the person's wait.</summary>
    public string Waiting
    {
        get
        {
            var rings = Cards.Open.Count(c => c.Bin == CardBin.Ring);
            var forYou = Cards.Open.Count(c => c.Bin == CardBin.ForYou);
            var cleared = Cards.Open.Count(c => c.Choices.Any(ch => ch.Status == ChoiceStatus.Passing));
            // A move that failed leaves the flight here until the person retries it (or the node does): it waits on them.
            var moves = Flights.Lines.Count(l => l.MoveMark is not null);
            return rings + forYou + cleared + moves == 0
                ? "Nothing waits on you"
                : Join([
                    rings > 0 ? $"{rings} ringing" : null,
                    forYou > 0 ? $"{forYou} for you" : null,
                    cleared > 0 ? Count(cleared, "PR cleared to land", "PRs cleared to land") : null,
                    moves > 0 ? Count(moves, "move failed", "moves failed") : null,
                ]);
        }
    }

    /// <summary><c>Opus 2/3</c> as the node said it (<see cref="AdmissionRow.Line"/>); null when it said none.</summary>
    public string? OpusLine => Flights.Admission?.Line();

    /// <summary>The Opus line's hover text: the line, the peers not counted, then one line per away peer (<c>LE1 away since ...</c>); null when no line is said.</summary>
    public string? OpusTooltip => OpusLine is { } opus
        ? string.Join("\n", new[] { opus, Flights.Admission?.PeersNotCounted }.Concat(Flights.Admission?.PeersAway ?? []).OfType<string>())
        : null;

    /// <summary>
    /// PIL1780: the flights waiting for admission, grouped by node and exact reason (<see cref="QueuedGroup"/>), each node's flights in the order
    /// admission lets them go (<see cref="QueuedFlight.Of"/>); a stale flight's last known wait is not one. Two nodes' holds are never merged.
    /// </summary>
    public IReadOnlyList<QueuedGroup<FlightLine>> QueueGroups
    {
        get
        {
            var nodes = new List<string?>();
            foreach (var l in Flights.Lines)
            {
                if (!nodes.Contains(l.Node?.Key))
                {
                    nodes.Add(l.Node?.Key);
                }
            }
            return QueuedGroup.Of(
                Flights.Lines.Where(l => l.Stale is null && l.QueuedEntry is not null)
                    .OrderBy(l => l.QueuedIndex).ThenBy(l => nodes.IndexOf(l.Node?.Key)),
                l => l.Node?.Key, l => l.QueuedEntry ?? throw new InvalidOperationException("a flight listed as queued has no queue entry"));
        }
    }

    /// <summary>Whether anything is flying or waits: false is the quiet page.</summary>
    public bool Quiet => Flying == "Nothing is flying" && Waiting == "Nothing waits on you" && !Flights.Lines.Any(l => l.Stale is null && l.Row.State != FlightState.Landed);

    private static string Mark(NodeMark? node, string label) => node is null ? label : $"{node.Name} · {label}";

    /// <summary>
    /// What the window's choice lists of the flights (#1894): In play what has left the gate, Planned what waits there, in the order admission takes it, Everything
    /// all of them that are not done. The default is Everything, as a page built without the window's choice shows it.
    /// </summary>
    public PlayChoice Choice { get; init; } = PlayChoice.Everything;

    /// <summary>How many flights are planned on this page (the number on the bar's Planned segment): the one count by place.</summary>
    public int PlannedCount => Flights.PlannedCount;

    private IEnumerable<FlightLine> ChosenFlights => Choice switch
    {
        PlayChoice.InPlay => Flights.Lines.Where(PlayRule.IsInPlay),
        PlayChoice.Planned => PlayRule.AdmissionOrder(Flights.Lines, Flights.Waiters, PlayRule.IsPlanned),
        _ => Flights.Lines.Where(l => !PlayRule.IsDone(l)),
    };

    /// <summary>The flights the choice lists, as chips: a landed one has nothing to open for here.</summary>
    public IReadOnlyList<HomeChip> FlightChips =>
        [.. ChosenFlights.Where(l => l.Row.State != FlightState.Landed)
            .Select(l => l.StaleMark is { } stale
                // Its node is in the mark, so the node's name is not said twice; the chip is the last known row, dimmed.
                ? new HomeChip(HomeChipKind.Flight, $"{l.Code} · {stale}", "stale") { Flight = l, Brief = ChipBrief.Text(ChipBrief.Flight(l)) }
                // A failed move's chip says so in its words, and is red; its reason and Retry move are in the band under the chips.
                : l.MoveMark is { } failed
                    ? new HomeChip(HomeChipKind.Flight, Mark(l.Node, $"{l.Code} · {failed}"), "failed") { Flight = l, Brief = ChipBrief.Text(ChipBrief.Flight(l)) }
                    : new HomeChip(HomeChipKind.Flight, Mark(l.Node, $"{l.Code} · {l.State}"), HomeChip.ToneOf(l.Place)) { Flight = l, Brief = ChipBrief.Text(ChipBrief.Flight(l)) })];

    /// <summary>The live sessions.</summary>
    public IReadOnlyList<HomeChip> SessionChips =>
        [.. Sessions.Lines.Where(l => l.IsLive)
            .Select(l => new HomeChip(HomeChipKind.Session, Mark(l.Node, l.ShownName), "live") { Session = l, Brief = ChipBrief.Text(ChipBrief.Session(l)) })];

    /// <summary>The running and queued jobs.</summary>
    public IReadOnlyList<HomeChip> JobChips =>
        [.. Jobs.Lines.Where(l => l.Live)
            .Select(l => new HomeChip(HomeChipKind.Job, Mark(l.Node, $"{l.Id} · {l.State}"), l.State) { Job = l, Brief = ChipBrief.Text(ChipBrief.Job(l)) })];

    /// <summary>The machine blocks to draw: a node that sends no row has none.</summary>
    public IReadOnlyList<MachineLine> MachineBlocks => Machines ?? [];

    /// <summary>What the node marks the watchtower's processes with (the sampler's <c>WatchtowerOwner</c>, which this assembly does not see).</summary>
    private const string WatchtowerOwner = "watchtower";

    /// <summary>
    /// The chip a process of <paramref name="line"/>'s node is owned by, as the sections above show it without the node's name
    /// (the block says it): a live session's name, a running or queued job's id and state; null for a process that is nobody's, or
    /// whose session or job is gone from the page. The watchtower's processes are its session's.
    /// </summary>
    public HomeChip? OwnerChip(MachineLine line, MachineProcess process)
    {
        if (process.Owner is not { } owner)
        {
            return null;
        }
        var session = Sessions.Lines.FirstOrDefault(l => l.IsLive && line.Is(l.Node)
            && (owner == WatchtowerOwner ? l.Row.Role == SessionRole.Watchtower : l.Row.Name == owner));
        if (session is not null)
        {
            return new HomeChip(HomeChipKind.Session, session.ShownName, "live") { Session = session, Brief = ChipBrief.Text(ChipBrief.Session(session)) };
        }
        var job = Jobs.Lines.FirstOrDefault(l => l.Live && line.Is(l.Node) && l.Id == owner);
        return job is null ? null : new HomeChip(HomeChipKind.Job, $"{job.Id} · {job.State}", job.State) { Job = job, Brief = ChipBrief.Text(ChipBrief.Job(job)) };
    }

    private string ProcessDump(MachineLine line, MachineProcess p)
    {
        var owner = OwnerChip(line, p)?.Label ?? p.Owner;
        return $"  {p.Name} · pid {p.Pid} · {MachineLine.Cpu(p)} · {MachineLine.Memory(p)}{(owner is null ? "" : $" · {owner}")}"
            + (p.WorkingDirectory is { } folder ? $" · in {folder}" : "");
    }

    /// <summary>The page as a dump writes it, for a capture and a test: a line for each shown node's machine, and one under it for each process.</summary>
    public string ToDump() =>
        string.Join("\n",
            ((IEnumerable<string>)
            [
                $"flying: {Flying}",
                $"waiting: {Waiting}",
                $"flights: {string.Join(" | ", FlightChips.Select(c => c.Label))}",
                .. Flights.Lines.Where(l => l.MoveFailure is not null).Select(l => $"move failed: {l.Code} | {l.MoveFailure}"),
                .. Flights.Lines.Where(l => l.Provenance is not null).Select(l => $"{l.Code}: {l.Provenance}"),
                $"sessions: {string.Join(" | ", SessionChips.Select(c => c.Label))}",
                $"jobs: {string.Join(" | ", JobChips.Select(c => c.Label))}",
            ]).Concat(MachineBlocks.SelectMany(line => line.Row.Processes
                .Select(p => ProcessDump(line, p))
                .Prepend($"machine{(line.Node is { } node ? $" {node.Name}" : "")}: {line.Row.Line()}"))));
}

/// <summary>
/// The Home page: the Summary card first (what needs you and where it is, for the nodes in view), then the two verdicts,
/// flying and waiting on you, then every flight, session and job on the node as a chip. A chip opens the thing's own page through <see cref="OnFlight"/>, <see cref="OnSession"/> and
/// <see cref="OnJob"/>. Generic over the surface, as the other pages are.
/// </summary>
internal sealed class HomeView<TSurface>(Renderer<TSurface> renderer) : PilotWidgetBase<TSurface>(renderer)
{
    private const float Gutter = 20f;

    private static RGBAColor32 Bright => Palette.Current.Bright;
    private static RGBAColor32 Dim => Palette.Current.Dim;
    private static RGBAColor32 Live => Palette.Current.Flying;
    private static RGBAColor32 Ring => Palette.Current.Held;
    private static RGBAColor32 PageBg => Palette.Current.Well;

    private readonly ListScrollController _scroll = new() { Mode = ScrollBarMode.Interactive };


    /// <summary>The lists this page scrolls, whose scroll bars <see cref="PilotWidgetBase{TSurface}.WithoutScrollBars"/> takes away.</summary>

    protected override IEnumerable<ListScrollController> PageScrolls => [_scroll];

    /// <summary>Whether this window's node is in maintenance: the page says so, under the two verdicts. Set by the host from the node's <see cref="NodeInfo.Maintenance"/>.</summary>
    public bool Maintenance { get; set; }

    /// <summary>The reboot being made ready on this window's node (its <see cref="NodeInfo.RebootRequest"/>), or null: the band replaces the maintenance line while it stands. Set by the host from the node's row.</summary>
    public RebootRow? Reboot { get; set; }

    /// <summary>Asks this window's node <c>reboot node cancel|done</c> and answers its refusal in words, or null when it took it; null draws no button.</summary>
    public Func<string, Task<string?>>? OnReboot { get; set; }

    /// <summary>The header's Autopilot switch, the same on every page.</summary>
    public AutopilotSwitch? Autopilot { get; set; }
    
    /// <summary>The header's Night switch, the same on every page.</summary>
    public NightSwitch? Night { get; set; }

    /// <summary>The header's ? card: which pilot this is and where its things are.</summary>
    public AboutCard? About { get; set; }

    /// <summary>The window's node selection: its pills in the top bar, and the nodes picked are the things shown.</summary>
    public NodeFilter? Nodes { get; set; }

    /// <summary>The window's summaries: the card at the top reads its row from it and its button presses through it. Null draws no card.</summary>
    public SummaryBoard? Summary { get; set; }

    private readonly SummaryCard _card = new();

    /// <summary>
    /// The node's spend report for today, which the page names the flights that spent the most from; null (nothing read, or no spend
    /// today) draws no line. Set by the host from the same read the Spend page makes.
    /// </summary>
    public SpendReport? Today { get; set; }

    /// <summary>How many flights the Home spend line names.</summary>
    public const int TopFlights = 3;

    /// <summary>The flights that spent the most tokens in <paramref name="report"/>, largest first; the ledger's own no-flight row is no flight.</summary>
    internal static IReadOnlyList<SpendRow> TopSpenders(SpendReport? report) =>
        report is null ? [] : [.. report.Flights.Where(f => f.Key != "-" && f.Tokens > 0).OrderByDescending(f => f.Tokens).Take(TopFlights)];

    /// <summary>Opens a flight's page on Flights.</summary>
    public Action<FlightLine>? OnFlight { get; set; }

    /// <summary>
    /// Runs a flight's verb on its node (the failed move's Retry move) and answers with the node's refusal in its words, or null when it took it.
    /// Null (a snapshot has no node) draws no button.
    /// </summary>
    public Func<FlightAction, Task<string?>>? OnAction { get; set; }

    /// <summary>What a press of a flight's button is doing: the Flights page's, shared by the chrome, so Retry move reads the same on both pages.</summary>
    internal Presses Presses { get; set; } = new();

    /// <summary>Says what the last Retry came to, in the page's bar (the Flights page's <c>Say</c>).</summary>
    public Action<string>? Say { get; set; }

    // A Retry move pressed here: working at once on its button, then the outcome said where it was pressed and in the bar.
    private void Retry(FlightLine line, FlightAction action)
    {
        if (OnAction is not { } send || Presses.PendingOf(line.Code) is not null)
        {
            return;
        }
        Say?.Invoke($"{action.Label}…");
        _ = PressedAsync();

        async Task PressedAsync()
        {
            var refused = await Presses.PressAsync(line.Code, "home:" + MoveFailureBand.ActionId(line.Code), _ => send(action), say: why => $"refused: {action.Label}: {why}");
            Say?.Invoke(refused ?? $"ok: {action.Label}");
            Presses.Changed?.Invoke();
        }
    }

    /// <summary>Whether this user may command a node's flights (its own, or one it holds a grant for); null: every row. The Flights page's, set by the chrome.</summary>
    public Func<NodeMark?, bool>? CanSteer { get; set; }

    /// <summary>What the last action said, which the failed move's band shows under it (the Flights page keeps it); null while there is none.</summary>
    public Func<string?>? Said { get; set; }

    /// <summary>Opens a session's transcript on Sessions.</summary>
    public Action<SessionLine>? OnSession { get; set; }

    /// <summary>Shows a job's row on Background tasks.</summary>
    public Action<JobLine>? OnJob { get; set; }

    /// <summary>Puts text on the clipboard: Ctrl+C on selected text. Null where the host has no clipboard, and the page then selects nothing.</summary>
    public Action<string>? CopyText { get; set; }

    internal override Action<string>? SelectionCopy => CopyText;

    protected override RectF32 SelectionViewport => _scroll.Viewport;

    internal override bool SelectionBlocked => base.SelectionBlocked || About is { IsOpen: true };

    public void Render(HomeScreen screen, RectF32 bounds)
    {
        UsePalette(Night);
        BeginFrame();
        RenderLayout(Tree(screen), bounds);
    }

    /// <summary>The page as a tree: what <see cref="Render"/> paints, and what pilot-tui arranges in cells.</summary>
    internal Layout.Node Tree(HomeScreen screen)
    {
        UsePalette(Night);
        ResetTextWidth();
        // The flights follow the window's In play / Planned / Everything choice, which the bar above sets.
        if (Play is { } window && screen.Choice != window.Choice)
        {
            screen = screen with { Choice = window.Choice };
        }
        // The node selection holds here as on every page; the pills above bring the others back.
        if (Nodes is { All: false } nodes)
        {
            screen = screen with
            {
                Flights = screen.Flights with { Lines = [.. screen.Flights.Lines.Where(l => nodes.Shows(l.Node))] },
                Sessions = screen.Sessions with { Lines = [.. screen.Sessions.Lines.Where(l => nodes.Shows(l.Node))] },
                Jobs = screen.Jobs with { Lines = [.. screen.Jobs.Lines.Where(l => nodes.Shows(l.Node))] },
                Cards = screen.Cards with { Open = [.. screen.Cards.Open.Where(c => nodes.Shows(screen.Cards.NodeOf(c)))] },
                Machines = [.. screen.MachineBlocks.Where(l => nodes.Shows(l.Node))],
            };
        }
        var blocks = new List<Layout.Node>();
        // A reboot being made ready: the band, in place of the maintenance line, above everything else.
        if (Reboot is { } reboot)
        {
            blocks.Add(RebootBand.Build<TSurface>(reboot, Palette.Current, OnReboot, "home:", Presses));
            blocks.Add(Layout.Builder.Spacer().RowH(8f));
        }
        else
        {
            RebootBand.Gone(Presses, "home:");
        }
        // The summary of the nodes the window shows comes first: it is what the person came to read.
        if (Summary is { } board && _card.Build(board, board.Shelf.Fleet(Nodes), Palette.Current, screen.Flights.AsOf, Legs) is { } card)
        {
            blocks.Add(card);
            blocks.Add(Layout.Builder.Spacer().RowH(14f));
        }
        if (TopSpenders(Today) is { Count: > 0 } top && Today is { } today)
        {
            blocks.Add(Layout.Builder.Text($"Most tokens spent, {SpendText.Timeframe(today.Window, today.From, today.To, today.FromAccount)}", 13f, Dim).Selectable().RowH(22f));
            blocks.AddRange(top.Select((row, i) => Layout.Builder.Text($"{i + 1}. {row.Key}: {SpendText.Tokens(row.Tokens)} tokens", 14f, Bright).Selectable().RowH(22f)));
            blocks.Add(Layout.Builder.Spacer().RowH(14f));
        }
        blocks.Add(Layout.Builder.Text(screen.Flying, 16f, screen.Flying == "Nothing is flying" ? Dim : Live).Selectable().Whole(screen.Flying).RowH(28f));
        blocks.Add(Layout.Builder.Text(screen.Waiting, 16f, screen.Waiting == "Nothing waits on you" ? Dim : Ring).Selectable().RowH(28f));
        Queue(blocks, screen);
        Flights(blocks, screen);
        MoveFailures(blocks, screen);
        Section(blocks, "Sessions", screen.SessionChips, "no live session");
        Section(blocks, "Background tasks", screen.JobChips, "no job running or queued");
        Machines(blocks, screen);
        var body = Layout.Builder.VStack([.. blocks]).WithScroll(_scroll).Pad(Gutter, 14f).Stretch();
        var page = Layout.Builder.VStack(Header(screen), body.HStar()).Bg(PageBg).Stretch();
        page = WithPageSelection(page);
        return About?.Over(page) ?? page;
    }

    /// <summary>The window's In play / Planned / Everything choice, which Home's flights follow; null shows all of them.</summary>
    public PlayFilter? Play { get; set; }

    // The flights' section: what the choice lists; empty, it says what is true of it (#1894) with a link to the other choice.
    private void Flights(List<Layout.Node> blocks, HomeScreen screen)
    {
        var chips = screen.FlightChips;
        if (chips.Count > 0 || Play is not { } play)
        {
            Section(blocks, "Flights", chips, screen.Choice == PlayChoice.Planned ? "no flight is planned" : "no flight is in play");
            return;
        }
        var planned = screen.PlannedCount;
        var inPlay = screen.Flights.Lines.Count(PlayRule.IsInPlay);
        (string Text, string Link, string Action, Action Go)? other = play.Choice switch
        {
            PlayChoice.InPlay when planned > 0 => ($"Nothing is in play; {planned} {(planned == 1 ? "flight is" : "flights are")} planned", "Show Planned", "home:show-planned", play.ShowPlanned),
            PlayChoice.Planned when inPlay > 0 => ($"Nothing is planned; {inPlay} {(inPlay == 1 ? "flight is" : "flights are")} in play", "Show In play", "home:show-in-play", play.ShowInPlay),
            _ => null,
        };
        if (other is not { } say)
        {
            Section(blocks, "Flights", chips, play.Choice == PlayChoice.Planned ? "no flight is planned" : "no flight is in play");
            return;
        }
        blocks.Add(Layout.Builder.Spacer().RowH(14f));
        blocks.Add(Layout.Builder.Text("Flights", 13f, Dim).Selectable().RowH(22f));
        blocks.Add(WrappedProse.OneLine(say.Text, 12f, Dim).RowH(22f));
        blocks.Add(Layout.Builder.Button(say.Link, Layout.ButtonKind.Standard, say.Go, UiThemes.Current, hit: new HitResult.ButtonHit(say.Action)).WAuto().WithCursor(CursorKind.Pointer));
    }

    private Layout.Node Header(HomeScreen screen) =>
        TopBar.Build(new PageHeader("Home")
        {
            Planned = new PlannedSegment(screen.PlannedCount),
            Source = PageHeader.SourceLine(screen.Flights.Source, screen.Flights.AsOf),
            Lines = Maintenance && Reboot is null ? [Layout.Builder.Text(MaintenanceNotice.Line, 12f, Ring).Selectable().RowH(20f)] : [],
        }, new TopBarParts(Nodes, Play, Autopilot, About, Night));

    private void Section(List<Layout.Node> blocks, string title, IReadOnlyList<HomeChip> chips, string none)
    {
        blocks.Add(Layout.Builder.Spacer().RowH(14f));
        blocks.Add(Layout.Builder.Text(title, 13f, Dim).Selectable().RowH(22f));
        if (chips.Count == 0)
        {
            blocks.Add(Layout.Builder.Text(none, 12f, Dim).Selectable().RowH(22f));
            return;
        }
        var shown = chips.Take(HomeScreen.MaxChips).ToList();
        // Wrapping, as the cards' buttons are: a row of fixed chips ran past the page's edge at a narrow width and cut the last
        // one's words, which a stale flight's longer label ("ORB3 · stale (DE1 unreachable)") made certain.
        blocks.Add(Layout.Builder.WrapH([.. shown.Select(Chip)]).WithGap(8f).WithLineGap(8f).WStar());
        if (chips.Count > shown.Count)
        {
            blocks.Add(Layout.Builder.Text($"and {chips.Count - shown.Count} more on its page", 12f, Dim).Selectable().RowH(22f));
        }
    }

    // The Opus count and the flights waiting for admission, each a row that opens the flight: its words end in an ellipsis where the
    // page is narrower than they are, with the whole text on hover. Nothing is drawn for a node that says no count and has no queue.
    private void Queue(List<Layout.Node> blocks, HomeScreen screen)
    {
        var groups = screen.QueueGroups;
        var total = groups.Sum(g => g.Members.Length);
        if (screen.Flights.Admission is null && total == 0)
        {
            return;
        }
        blocks.Add(Layout.Builder.Spacer().RowH(14f));
        blocks.Add(Layout.Builder.Text("Queue", 13f, Dim).Selectable().RowH(22f));
        if (screen.OpusLine is { } opus)
        {
            blocks.Add(Layout.Builder.Text(opus, 13f, screen.Flights.Admission?.PeersNotCounted is null ? Palette.Current.Body : Ring).WithTooltip(screen.OpusTooltip ?? opus).Selectable().RowH(22f));
            // A gap under the Opus count, so a wrapped first reason does not read as the next line of that sentence.
            blocks.Add(Layout.Builder.Spacer().RowH(QueueChipGap));
        }
        if (total == 0)
        {
            blocks.Add(Layout.Builder.Text("no flight waits for a slot", 12f, Dim).Selectable().RowH(22f));
            return;
        }
        var left = HomeScreen.MaxChips;
        foreach (var group in groups)
        {
            if (left <= 0)
            {
                break;
            }
            var members = group.Members.Take(left).ToArray();
            left -= members.Length;
            if (group.Members.Length == 1)
            {
                // A group of one is the single row it always was.
                var line = members[0];
                var text = $"{(line.ShownPriority is null ? "" : line.ShownPriority + " · ")}{line.Code} · {line.State} · {line.Queued}";
                blocks.Add(WrappedProse.OneLine(text, 13f, Palette.Current.Body, selectable: false)
                    .WithTooltip($"{text}\n{line.Title}")
                    .Follows(new HitResult.ButtonHit($"home:queued:{line.Code}"), _ => OnFlight?.Invoke(line))
                    .RowH(22f));
                continue;
            }
            // The reason once, wrapped and never cut, then the flights as chips; the node's name leads when the page merges nodes.
            var why = group.WhyAsOf(TimeZoneInfo.Local, screen.Flights.AsOf);
            blocks.Add(WrappedProse.Of(members[0].Node is { } node ? $"{node.Name} · {why}" : why, 13f, Palette.Current.Body));
            blocks.Add(Layout.Builder.WrapH([.. members.Select(QueuedChip)]).WithGap(QueueChipGap).WithLineGap(QueueChipGap).WStar());
            blocks.Add(Layout.Builder.Spacer().RowH(QueueChipGap));
        }
        if (total > HomeScreen.MaxChips)
        {
            blocks.Add(Layout.Builder.Text($"and {total - HomeScreen.MaxChips} more on the Flights page", 12f, Dim).RowH(22f));
        }
    }

    // The gap between chips of a queue group, across and down, as the other sections' chips have.
    private const float QueueChipGap = 8f;

    // One queued flight's chip: 'mark · CODE' (or 'CODE'), its title on hover, and a click opens the flight.
    private Layout.Node QueuedChip(FlightLine line)
    {
        var label = line.ShownPriority is { } mark ? $"{mark} · {line.Code}" : line.Code;
        var pill = Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => OnFlight?.Invoke(line), UiThemes.Current, hit: new HitResult.ButtonHit($"home:queued:{line.Code}"));
        return pill.WithTooltip($"{label}\n{line.Title}");
    }

    // The flights whose move failed, each as the red band the Flights page shows (one component): its reason wrapped, and Retry move.
    private void MoveFailures(List<Layout.Node> blocks, HomeScreen screen)
    {
        var bands = MoveFailureBand.All<TSurface>(screen.Flights.Lines, Palette.Current,
            line => OnAction is not null && CanSteer?.Invoke(line.Node) != false ? action => Retry(line, action) : null, "home:", Presses).ToList();
        if (bands.Count == 0)
        {
            return;
        }
        blocks.Add(Layout.Builder.Spacer().RowH(8f));
        foreach (var band in bands)
        {
            blocks.Add(band);
            blocks.Add(Layout.Builder.Spacer().RowH(8f));
        }
        // Wrapped, never cut: a refused retry's reason is what the person came to read.
        if (Said?.Invoke() is { Length: > 0 } said)
        {
            blocks.Add(WrappedProse.Of(said, 12f, Dim));
        }
    }

    // The machine block's measures, in design units. The gauge row is one height and one middle: label, bar and figure are each
    // GaugeRow high and centred in it, and the five process rows are always there (MachineLine.ProcessRows), so nothing below
    // moves as the busiest processes change.
    private const float GaugeRow = 22f;
    private const float GaugeLabelWidth = 40f;
    private const float GaugeBarWidth = 120f;
    private const float GaugeBarHeight = 8f;
    private const float GaugeGap = 8f;
    private const float GaugeSpacing = 28f;
    private const float ProcessRowHeight = 28f;
    // The process table's pid, cpu and memory columns are as wide as the widest of their header and cells, measured in the real font at each
    // one's own size (TextWidth), never capped: a number is never cut, the name and working dir columns give way first. The owner is the one
    // capped column (OwnerMost): its pill ends in an ellipsis with the whole label on hover. Header and rows read the same ProcessColumns,
    // so they stay aligned column for column.
    private const float OwnerMost = 240f;
    private const float PillPadding = 28f;
    private const float HeaderSize = 11f;
    // A little air so a right-aligned figure does not touch the gap's edge after rounding.
    private const float MeasuredSlack = 1f;

    private readonly record struct ProcessColumns(float Pid, float Cpu, float Memory, float Owner);

    private float Fit(float size, string header, IEnumerable<string> cells)
    {
        var measure = TextWidth();
        var widest = measure(header, HeaderSize);
        foreach (var cell in cells)
        {
            widest = Math.Max(widest, measure(cell, size));
        }
        return MathF.Ceiling(widest) + MeasuredSlack;
    }

    private ProcessColumns ColumnsOf(HomeScreen screen, MachineLine line)
    {
        var measure = TextWidth();
        var owner = measure("owner", HeaderSize);
        foreach (var p in line.Row.Processes)
        {
            owner = Math.Max(owner, measure(screen.OwnerChip(line, p)?.Label ?? p.Owner ?? "", 12f) + PillPadding);
        }
        return new(
            Fit(12f, "pid", line.Row.Processes.Select(p => p.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture))),
            Fit(13f, "cpu", line.Row.Processes.Select(MachineLine.Cpu)),
            Fit(13f, "memory", line.Row.Processes.Select(MachineLine.Memory)),
            Math.Min(OwnerMost, owner));
    }

    private const float FolderWidth = 240f;
    private const float ColumnGap = 12f;

    // The process table stops here on a wide page, so a row's name and its figures are not a screen apart; wide enough that the
    // working dir column (FolderWidth) still has its whole width beside the name.
    private const float TableMaxWidth = 1200f;

    // A process's name and owner always carry their whole text on hover: a narrow window cuts even a short name with the column's ellipsis.

    private void Machines(List<Layout.Node> blocks, HomeScreen screen)
    {
        var lines = screen.MachineBlocks;
        if (lines.Count == 0)
        {
            return;
        }
        blocks.Add(Layout.Builder.Spacer().RowH(14f));
        blocks.Add(Layout.Builder.Text(lines.Count == 1 ? "Machine" : "Machines", 13f, Dim).Selectable().RowH(22f));
        var palette = new Same(Palette.Current);
        var theme = new Same(UiThemes.Current);
        foreach (var line in lines)
        {
            if (line.Node is { } node)
            {
                blocks.Add(Layout.Builder.Text(node.Name, 13f, Bright).Selectable().RowH(22f));
            }
            // Wrapping, as the chips are, so a narrow page drops the last gauge to the next line rather than cutting a figure.
            blocks.Add(Layout.Builder.WrapH([.. line.Row.Gauges().Select(Gauge)]).WithGap(GaugeSpacing).WithLineGap(0f).WStar());
            var columns = ColumnsOf(screen, line);
            blocks.Add(Layout.Builder.HStack(
                Layout.Builder.Text("process", 11f, Dim).Selectable().WStar().HStar(),
                Folder(Layout.Builder.Text("working dir", 11f, Dim).Selectable()),
                Layout.Builder.Text("pid", 11f, Dim, TextAlign.Far).Selectable().WFixed(columns.Pid).HStar(),
                Layout.Builder.Text("cpu", 11f, Dim, TextAlign.Far).Selectable().WFixed(columns.Cpu).HStar(),
                Layout.Builder.Text("memory", 11f, Dim, TextAlign.Far).Selectable().WFixed(columns.Memory).HStar(),
                Layout.Builder.Text("owner", 11f, Dim).Selectable().WFixed(columns.Owner).HStar()).WithGap(ColumnGap).RowH(22f).WStar(1f, 0f, TableMaxWidth));
            for (var i = 0; i < MachineLine.ProcessRows; i++)
            {
                var process = i < line.Row.Processes.Length ? line.Row.Processes[i] : null;
                // A process row is kept while what it reads stands: the process, its owner chip, the columns, the palette and theme, the handlers the host gave.
                blocks.Add(process is not null
                    ? _kept.Row($"{line.Node?.Name}|{i}", new ProcessKey(process, screen.OwnerChip(line, process), OwnerLeg(screen.OwnerChip(line, process)), columns, palette, theme, OnSession is not null, OnJob is not null), _ => ProcessRow(screen, line, process, columns))
                    : Layout.Builder.Text(i == 0 ? "no process is busy" : "", 12f, Dim).Selectable().RowH(ProcessRowHeight));
            }
            blocks.Add(Layout.Builder.Spacer().RowH(8f));
        }
        _kept.EndFrame();
    }

    // The machines' process rows, kept across frames while what their build reads stands (DIR.Lib KeptRows, as SessionsView): a repeat frame builds and measures only
    // the rows whose key changed.
    private readonly KeptRows<string, ProcessKey> _kept = new();

    /// <summary>How many process rows were built since the view was made: the observable for "an unchanged row builds nothing".</summary>
    internal int RowBuilds => _kept.Builds;

    private sealed record ProcessKey(MachineProcess Process, HomeChip? Owner, LegTip? Leg, ProcessColumns Columns, Same Palette, Same Theme, bool CanOpenSession, bool CanOpenJob);

    // CPU, GPU or MEM: its label, a bar for how full it is and its figure, on the row's one middle. The row centres them across it
    // (CrossCenter): the bar sat at the row's top, 7 units above the words, while it was centred by two stretching spacers in a column
    // that had no height of its own to share out.
    private static Layout.Node Gauge(MachineGauge gauge) =>
        Layout.Builder.HStack(
            Layout.Builder.Text(gauge.Label.ToUpperInvariant(), 12f, Dim).Selectable().WFixed(GaugeLabelWidth).HStar(),
            SessionsView<TSurface>.Bar((float)gauge.Fraction).WFixed(GaugeBarWidth).HFixed(GaugeBarHeight),
            Layout.Builder.Text(gauge.Figure, 12f, Bright).Selectable().WAuto().HStar())
            .WithGap(GaugeGap)
            .CrossCenter()
            .WAuto()
            .HFixed(GaugeRow);

    private Layout.Node ProcessRow(HomeScreen screen, MachineLine line, MachineProcess process, ProcessColumns columns)
    {
        var name = Layout.Builder.Text(process.Name, 13f, Bright).Selectable().WStar().HStar();
        var folder = Layout.Builder.Text(MachineLine.Folder(process), 12f, Dim).Selectable();
        return Layout.Builder.HStack(
            name.WithTooltip(MachineLine.Hover(process)),
            Folder(process.WorkingDirectory is { } directory ? folder.WithTooltip(directory) : folder),
            Layout.Builder.Text(process.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), 12f, Dim, TextAlign.Far).Selectable().WFixed(columns.Pid).HStar(),
            Layout.Builder.Text(MachineLine.Cpu(process), 13f, Bright, TextAlign.Far).Selectable().WFixed(columns.Cpu).HStar(),
            Layout.Builder.Text(MachineLine.Memory(process), 13f, Bright, TextAlign.Far).Selectable().WFixed(columns.Memory).HStar(),
            Owner(screen.OwnerChip(line, process), process.Owner, columns.Owner))
            .WithGap(ColumnGap)
            .RowH(ProcessRowHeight).WStar(1f, 0f, TableMaxWidth);
    }

    // The folder column, the one a narrow window drops: its whole width while there is room, gone once it could have less, header
    // and rows alike, so the name keeps the room it needs.
    private static Layout.Node Folder(Layout.Node cell) => cell.HStar().WStar(1f, 0f, FolderWidth).CollapseBelow(FolderWidth);

    // The owner as its chip, which opens that session's or job's page as the chip above it does; the node's word when the page has
    // no such session or job any more (it ended since the sample), which opens nothing; empty for a process that is nobody's.
    private Layout.Node Owner(HomeChip? chip, string? owner, float width)
    {
        if (chip is null)
        {
            var cell = Layout.Builder.Text(owner ?? "", 12f, Dim).Selectable().WFixed(width).HStar();
            return owner is { Length: > 0 } ? cell.WithTooltip(owner) : cell;
        }
        var pill = chip switch
        {
            { Kind: HomeChipKind.Session, Session: { } session } =>
                Layout.Builder.Button(chip.Label, Layout.ButtonKind.Standard, () => OnSession?.Invoke(session), UiThemes.Current, hit: new HitResult.ButtonHit($"home:machine:session:{session.Key}"), fill: true),
            { Kind: not HomeChipKind.Session, Job: { } job } =>
                Layout.Builder.Button(chip.Label, Layout.ButtonKind.Standard, () => OnJob?.Invoke(job), UiThemes.Current, hit: new HitResult.ButtonHit($"home:machine:job:{job.Key}"), fill: true),
            // A chip that carries no session or job has nothing to open: its label, as the owner's word is.
            _ => Layout.Builder.Text(chip.Label, 12f, Dim).Selectable().HStar(),
        };
        // Centred in the row, the pill one height with the chips of the sections above.
        return Layout.Builder.VStack(
            Layout.Builder.Spacer().HStar(),
            (OwnerLeg(chip) is { } leg ? pill.WithLegTip(chip.Label, leg) : pill.WithTooltip(chip.Label)).RowH(AboutCard.HeaderButton),
            Layout.Builder.Spacer().HStar()).WFixed(width).HStar();
    }

    // How much of a label a chip shows before it ends in an ellipsis, so one chip is never wider than a narrow page; the brief on
    // hover has the whole of it.
    private const int ChipFits = 30;

    /// <summary>The legs the window knows (#954), set by the chrome: a session chip, or a process owned by one, named after a leg says what that leg is for.</summary>
    public LegBook Legs { get; set; } = LegBook.Empty;

    private LegTip? OwnerLeg(HomeChip? chip) => chip is { Session: { } session } ? Legs.Find(session) : null;

    private Layout.Node Chip(HomeChip chip)
    {
        var label = CardsView<TSurface>.Ellipsize(chip.Label, ChipFits);
        var pill = chip switch
        {
            // A failed move's chip only opens the flight (Destructive is for confirming a destroying action); its words and the band under the chips say it failed, and so does its brief.
            // The chip of a stale flight still opens its page (the last known row); its words, not its tint, say why it is dim,
            // and its brief says it again in full (ChipBrief.Flight). Every flight chip is the same plain button.
            { Kind: HomeChipKind.Flight, Flight: { } flight } =>
                Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => OnFlight?.Invoke(flight), UiThemes.Current, hit: new HitResult.ButtonHit($"home:flight:{flight.Code}")),
            { Kind: HomeChipKind.Session, Session: { } session } =>
                Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => OnSession?.Invoke(session), UiThemes.Current, hit: new HitResult.ButtonHit($"home:session:{session.Key}")),
            { Kind: not HomeChipKind.Flight and not HomeChipKind.Session, Job: { } job } =>
                Layout.Builder.Button(label, Layout.ButtonKind.Standard, () => OnJob?.Invoke(job), UiThemes.Current, hit: new HitResult.ButtonHit($"home:job:{job.Key}")),
            // A chip that carries nothing to open is its label alone.
            _ => Layout.Builder.Text(label, 12f, Dim).Selectable().HStar(),
        };
        // The brief opens below the chip, centred, and the tooltip layer keeps it inside the window (flipping above near the bottom).
        var shown = label == chip.Label ? chip.Brief : chip.Brief.Length > 0 ? $"{chip.Label}\n{chip.Brief}" : chip.Label;
        if (OwnerLeg(chip) is { } leg)
        {
            return pill.WithLegTip(shown, leg);
        }
        return shown.Length > 0 ? pill.WithTooltip(shown) : pill;
    }

    public override bool HandleInput(InputEvent evt) => false;
}
