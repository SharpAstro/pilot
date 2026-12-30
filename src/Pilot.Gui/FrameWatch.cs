using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Ui;

namespace Pilot.Gui;

/// <summary>
/// Keeps the window light: says whether a fresh page build is worth a frame (only when what the shown page draws moved), and
/// reports any frame that took longer than <see cref="SlowFrame"/>, the one slow-frame reporter.
/// <see cref="WorthAFrame"/> is for the one page-builder task; <see cref="Frame"/> keeps no state but a count, so the render thread may call it.
/// </summary>
internal sealed class FrameWatch(ILogger logger, TimeSpan? slowFrame = null, TimeSpan? lineEvery = null)
{
    private (int Ask, long Shown)? _drawn;

    private long _frames;

    /// <summary>How many frames have been drawn (reported to <see cref="Frame"/>).</summary>
    public long Frames => Interlocked.Read(ref _frames);

    private long _builds;
    private long _buildTicks;

    /// <summary>How many page builds there were, and the time they took together (reported to <see cref="Built"/>), for the closing line.</summary>
    public (long Count, TimeSpan Took) Builds => (Interlocked.Read(ref _builds), TimeSpan.FromTicks(Interlocked.Read(ref _buildTicks)));

    /// <summary>Counts one page build that took <paramref name="took"/>, frame or not.</summary>
    public void Built(TimeSpan took)
    {
        Interlocked.Increment(ref _builds);
        Interlocked.Add(ref _buildTicks, took.Ticks);
    }

    public TimeSpan SlowFrame { get; } = slowFrame ?? TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// What the header of every page shows that the builder reads and the render thread does not get from the pages: this node's
    /// maintenance and autopilot, the update light's release and, while the light shows, its phase (<paramref name="light"/>,
    /// <see cref="Light"/>), and the node pills (each node's name, and when a down one was last heard).
    /// </summary>
    internal static long Header(bool maintenance, bool autopilot, string? newer, NodeFilter nodes, bool? light = null, RebootRow? reboot = null)
    {
        var hash = new HashCode();
        hash.Add(maintenance);
        // The reboot band's words and buttons: any change of the request repaints an idle page.
        hash.Add(reboot is null ? null : reboot.Headline, StringComparer.Ordinal);
        hash.Add(reboot is null ? 0 : RebootDigest(reboot));
        hash.Add(autopilot);
        hash.Add(newer, StringComparer.Ordinal);
        hash.Add(light);
        hash.Add(nodes.All);
        foreach (var choice in nodes.Choices)
        {
            hash.Add(choice);
            hash.Add(nodes.Down.TryGetValue(choice.Key, out var since) ? since ?? DateTimeOffset.MinValue : (DateTimeOffset?)null);
        }
        return hash.ToHashCode();
    }

    // What the band lists beyond its headline: each session's outcome and work, the stays, why and by whom.
    private static int RebootDigest(RebootRow row)
    {
        var hash = new HashCode();
        hash.Add(row.By, StringComparer.Ordinal);
        hash.Add(row.Why, StringComparer.Ordinal);
        foreach (var s in row.Sessions ?? [])
        {
            hash.Add(s);
        }
        foreach (var s in row.Stays ?? [])
        {
            hash.Add(s);
        }
        return hash.ToHashCode();
    }

    /// <summary>
    /// The update light's phase while it shows <paramref name="shown"/> (what <see cref="AboutCard.Newer"/> last answered the
    /// render thread), null while no light shows: lit and unlit a second each, so a frame a second is asked only while it pulses.
    /// </summary>
    internal static bool? Light(AboutCard about, string? shown) => shown is null ? null : about.Lit;

    /// <summary>
    /// What the Flights page's LAN row says (<see cref="LanWatch.Line"/>), counted in seconds while it discovers or an ask waits;
    /// null while the row is not drawn.
    /// </summary>
    internal static string? LanLine(LanWatch? lan, DateTimeOffset now) => lan is { Quiet: false } ? lan.Line(now) : null;

    /// <summary>
    /// A fingerprint of what the window draws from the built pages on <paramref name="page"/>: the page's own text (every row's
    /// dump line, which carries its own "ago"), the cards panel and the rail, which every page has, and <paramref name="header"/>
    /// (<see cref="Header"/>). It moves exactly when some of that text does, whenever its second or minute turns over.
    /// Home's and Ideas' are whole (<see cref="Whole"/>): a node event that changes nothing the page draws (a busy worker's last
    /// response, on a node of hundreds of sessions) leaves it as it was. The other pages' are not, so <paramref name="version"/>
    /// (the feeds' combined version) is part of theirs, and any node event redraws them. <paramref name="lan"/> is the Flights page's
    /// LAN row (<see cref="LanLine"/>); <paramref name="told"/> is when the readiness answers the Ideas view holds itself were checked.
    /// </summary>
    internal static long Fingerprint(FleetPages pages, FleetScreen fleet, DateTimeOffset now, PilotPage page = PilotPage.Home, long version = 0, long header = 0, string? lan = null,
        IReadOnlyList<DateTimeOffset>? told = null) => Split(pages, fleet, now, page, version, header, lan, told).Whole;

    /// <summary>
    /// <see cref="Fingerprint"/> in two parts (pilot #1443): <see cref="Fingerprints.Data"/>, what the data says (a row's words, a count, a card), and
    /// <see cref="Fingerprints.Clock"/>, what the clock words say (an "ago", a readiness age, the LAN row's seconds, the jobs glyph's counted time, the
    /// summary card's age). A build whose data part stands and whose clock part moved is a time-driven frame, which the frame schedule paces by what a
    /// frame costs; a moved data part is a change, drawn at once. <see cref="Fingerprints.Turn"/> is how often the clock words of the page turn over.
    /// </summary>
    internal static Fingerprints Split(FleetPages pages, FleetScreen fleet, DateTimeOffset now, PilotPage page = PilotPage.Home, long version = 0, long header = 0, string? lan = null,
        IReadOnlyList<DateTimeOffset>? told = null)
    {
        var hash = new HashCode();
        var words = new ClockWords();
        void Add(string? line) => hash.Add(line, StringComparer.Ordinal);
        hash.Add(header);
        // The rail's tasks and ideas glyphs and their hover, and the cards panel: beside every page. The tasks glyph counts "failed just now" from the clock.
        var (glyph, said) = PilotChrome<RgbaImage>.JobsGlyph(pages.Jobs, now);
        words.Add(glyph);
        words.Add(said);
        if (said is not null && said.Contains("just now", StringComparison.Ordinal))
        {
            // The failed count leaves the glyph when its window ends, to the second: it turns over by the second until then.
            words.Add("1s");
        }
        (glyph, said) = PilotChrome<RgbaImage>.IdeasGlyph(pages.Ideas);
        Add(glyph);
        Add(said);
        Panel(ref hash, words, pages.Cards, pages.PullRequests?.Row, pages.Ideas, now);
        if (!Whole(page))
        {
            hash.Add(version);
        }
        // Only the shown page's rows: a row under a minute old on a page that is not drawn must not keep the window redrawing.
        switch (page)
        {
            case PilotPage.Home:
                // Counts, chips (flights, live sessions, running jobs), failed moves and each machine's figures, as a dump writes
                // them; a gauge's bar moves with its figure. A chip's brief is hover text, read from the newest build by the frame
                // the hover asks. The header's source (the "as of" is the frame's own), and which sessions there are, whose
                // transcript a card opens, in any order: a worker turning from working to idle moves its row, not a chip.
                Add(new HomeScreen(pages.Flights, pages.Sessions, pages.Jobs, pages.Cards, pages.Machines).ToDump());
                Add(pages.Flights.Source);
                var sessions = 0;
                foreach (var line in pages.Sessions.Lines) sessions = unchecked(sessions + StringComparer.Ordinal.GetHashCode(line.Key));
                hash.Add(sessions);
                // The summary card's row (its "made ago" is added below).
                if (pages.Summaries is { } summaries)
                {
                    foreach (var mark in summaries.Marks) hash.Add(mark);
                    foreach (var ((node, scope), row) in summaries.Rows)
                    {
                        Add(node);
                        Add(scope);
                        hash.Add(row);
                    }
                }
                break;
            case PilotPage.Sessions:
                foreach (var line in pages.Sessions.Lines)
                {
                    Add(line.ToDumpLine(false));
                    words.Add(line.ClockWords);
                    // The transcript banner's "waiting since", counted at render time from the row.
                    if (line.WaitingSince is { } since) words.Add(Waited.Say(now - since));
                }
                break;
            case PilotPage.Flights:
                // The LAN row's seconds while it discovers or an ask waits (the summary card of a flight's detail is added below).
                words.Add(lan);
                foreach (var line in pages.Flights.Lines)
                {
                    Add(line.ToDumpLine(false));
                    words.Add(line.ClockWords);
                    // The flight detail's artifacts, each with its own "ago".
                    foreach (var leg in line.LegRows)
                    {
                        foreach (var artifact in leg.Artifacts) words.Add(SessionLine.Ago(now - artifact.At));
                    }
                }
                break;
            case PilotPage.Jobs:
                foreach (var line in pages.Jobs.Lines)
                {
                    Add(line.ToDumpLine(false));
                    words.Add(line.ClockWords);
                }
                // Who holds the queue, "held for 12m 4s": counted in seconds.
                words.Add(pages.Jobs.Holder);
                break;
            case PilotPage.Fleet:
                foreach (var line in fleet.Lines) Add(line.ToDumpLine());
                break;
            case PilotPage.Repos:
                if (pages.Repos is { } repos)
                {
                    foreach (var line in repos.Lines) Add(line.ToDumpLine());
                }
                break;
            case PilotPage.PullRequests:
                if (pages.PullRequests?.Row is { } read)
                {
                    // The pull requests' "read ago" and each row's "updated ago".
                    words.Add(PullRequestsRow.Age(read.ReadAt, now));
                    foreach (var pr in read.PullRequests) words.Add(PullRequestsRow.Age(pr.UpdatedAt ?? pr.CreatedAt, now));
                }
                break;
            case PilotPage.Settings:
                // Settings' "checked Ns ago" is counted from the clock in seconds: an open Settings page turns over each second.
                words.Add($"{now.ToUnixTimeSeconds()}s");
                break;
            case PilotPage.Ideas:
                Ideas(ref hash, words, pages.Ideas, now, told);
                break;
        }
        // The summary card's "made 3m ago": on Home, and on a flight's detail on the Flights page.
        if (page is PilotPage.Home or PilotPage.Flights && pages.Summaries is { } shelf)
        {
            foreach (var row in shelf.Rows.Values) words.Add(SessionLine.Ago(now - row.MadeAt));
        }
        return new Fingerprints(hash.ToHashCode(), words.Hash, words.Turn);
    }

    /// <summary>
    /// Whether the fingerprint of <paramref name="page"/> holds everything it draws by value, so the feeds' version is no part of it.
    /// Chat's is whole too: the chat draws nothing from the pages but the header, the rail and the panel, and its conversation asks
    /// for its own frames. It used to count every session row and the version, so every node event drew it in full (129 to 738 ms a
    /// frame on DE1, 2026-11-28, pilot #1443).
    /// </summary>
    internal static bool Whole(PilotPage page) => page is PilotPage.Home or PilotPage.Ideas or PilotPage.Chat;

    // What the Ideas page draws from the pages, by value. No record holding an array or a list is added whole: its generated hash
    // takes the array by reference, new on every read of the feed. The source's "as of" is the frame's own and stays out. The only
    // clock text is a readiness row's "checked 12s ago" (IdeaIds.Age), counted here at the granularity it shows.
    private static void Ideas(ref HashCode hash, ClockWords words, IdeasScreen? screen, DateTimeOffset now, IReadOnlyList<DateTimeOffset>? told)
    {
        if (told is not null)
        {
            foreach (var at in told) words.Add(IdeaIds.Age(at, now));
        }
        if (screen is null)
        {
            hash.Add(-1);
            return;
        }
        hash.Add(screen.Source, StringComparer.Ordinal);
        foreach (var idea in screen.Ideas)
        {
            hash.Add(idea.Id, StringComparer.Ordinal);
            hash.Add(idea.Repo, StringComparer.Ordinal);
            hash.Add(idea.Title, StringComparer.Ordinal);
            hash.Add(idea.Body, StringComparer.Ordinal);
            hash.Add(idea.State);
            hash.Add(idea.Age, StringComparer.Ordinal);
            hash.Add(idea.Origin, StringComparer.Ordinal);
            hash.Add(idea.Url, StringComparer.Ordinal);
            hash.Add(idea.Pinned);
            hash.Add(idea.NeedsDesign);
            hash.Add(idea.Design, StringComparer.Ordinal);
            hash.Add(idea.DesignVersion);
            hash.Add(idea.Priority);
            hash.Add(idea.UpdatedAt);
            foreach (var design in idea.Designs)
            {
                hash.Add(design.Id, StringComparer.Ordinal);
                hash.Add(design.Title, StringComparer.Ordinal);
                hash.Add(design.Version);
            }
            foreach (var image in idea.Images)
            {
                hash.Add(image.Alt, StringComparer.Ordinal);
                hash.Add(image.Url, StringComparer.Ordinal);
                hash.Add(image.Copy, StringComparer.Ordinal);
            }
        }
        foreach (var ask in screen.Asks)
        {
            hash.Add(ask.Id, StringComparer.Ordinal);
            hash.Add(ask.Bin);
            hash.Add(ask.State);
            hash.Add(ask.Kind, StringComparer.Ordinal);
            hash.Add(ask.Subject, StringComparer.Ordinal);
            hash.Add(ask.Title, StringComparer.Ordinal);
            hash.Add(ask.Summary, StringComparer.Ordinal);
            hash.Add(ask.Detail, StringComparer.Ordinal);
            hash.Add(ask.Link, StringComparer.Ordinal);
            foreach (var choice in ask.Choices)
            {
                hash.Add(choice.Label, StringComparer.Ordinal);
                hash.Add(choice.Verb, StringComparer.Ordinal);
                hash.Add(choice.Status, StringComparer.Ordinal);
                hash.Add(choice.Note, StringComparer.Ordinal);
                hash.Add(choice.Consequence, StringComparer.Ordinal);
                hash.Add(choice.Cost, StringComparer.Ordinal);
                hash.Add(choice.Hint, StringComparer.Ordinal);
                hash.Add(choice.Recommended);
            }
            hash.Add(ask.QuestionsAction, StringComparer.Ordinal);
            foreach (var question in ask.Questions ?? [])
            {
                hash.Add(question.Text, StringComparer.Ordinal);
                foreach (var option in question.Options)
                {
                    hash.Add(option.Tag, StringComparer.Ordinal);
                    hash.Add(option.Label, StringComparer.Ordinal);
                    hash.Add(option.Explanation, StringComparer.Ordinal);
                    hash.Add(option.Recommended);
                }
            }
        }
        foreach (var repo in screen.Repos) hash.Add(repo, StringComparer.Ordinal);
        foreach (var milestone in screen.Milestones)
        {
            hash.Add(milestone.Repo, StringComparer.Ordinal);
            hash.Add(milestone.Number);
            hash.Add(milestone.Title, StringComparer.Ordinal);
            hash.Add(milestone.Description, StringComparer.Ordinal);
            hash.Add(milestone.DueOn);
            hash.Add(milestone.OpenIssues);
            hash.Add(milestone.ClosedIssues);
        }
        foreach (var issue in screen.Issues)
        {
            hash.Add(issue.Repo, StringComparer.Ordinal);
            hash.Add(issue.Number);
            hash.Add(issue.Title, StringComparer.Ordinal);
            hash.Add(issue.Body, StringComparer.Ordinal);
            hash.Add(issue.Milestone, StringComparer.Ordinal);
            hash.Add(issue.Age, StringComparer.Ordinal);
            hash.Add(issue.Author, StringComparer.Ordinal);
            hash.Add(issue.Url, StringComparer.Ordinal);
            hash.Add(issue.Flight, StringComparer.Ordinal);
            hash.Add(issue.Pinned);
            hash.Add(issue.Priority);
            hash.Add(issue.UpdatedAt);
            if (issue.Readiness is { } readiness)
            {
                hash.Add(readiness.Ready);
                hash.Add(readiness.CheckedAt);
                foreach (var reason in readiness.Reasons) hash.Add(reason, StringComparer.Ordinal);
                words.Add(IdeaIds.Age(readiness.CheckedAt, now));
            }
            else
            {
                hash.Add(-1);
            }
        }
        foreach (var move in screen.Moves)
        {
            hash.Add(move.Repo, StringComparer.Ordinal);
            hash.Add(move.Id, StringComparer.Ordinal);
            hash.Add(move.NewRepo, StringComparer.Ordinal);
            hash.Add(move.NewId, StringComparer.Ordinal);
        }
        foreach (var flight in screen.Flights)
        {
            hash.Add(flight.Code, StringComparer.Ordinal);
            hash.Add(flight.Repo, StringComparer.Ordinal);
            hash.Add(flight.FromIdea, StringComparer.Ordinal);
            hash.Add(flight.Tracker);
            hash.Add(flight.Issue);
            hash.Add(flight.State);
            foreach (var design in flight.Designs)
            {
                hash.Add(design.Id, StringComparer.Ordinal);
                hash.Add(design.Version);
            }
        }
    }

    // The cards panel as CardsView draws it: the watchtower's line, the summary, each card's words and buttons (a PR's title
    // opens its row only while the node lists the PR) and the ideas it names, a node out of reach, and the handled lines.
    private static void Panel(ref HashCode hash, ClockWords words, CardsScreen cards, PullRequestsRow? pullRequests, IdeasScreen? ideas, DateTimeOffset now)
    {
        if (cards.Watchtower is { } tower)
        {
            hash.Add(tower.Name, StringComparer.Ordinal);
            hash.Add(tower.State);
            hash.Add(tower.ApiError, StringComparer.Ordinal);
            hash.Add(tower.ContextWindow > 0 ? $"{100.0 * tower.ContextTokens / tower.ContextWindow:0}" : null, StringComparer.Ordinal);
            hash.Add(tower.RemoteControlUrl, StringComparer.Ordinal);
            hash.Add(tower.RemoteControlRefused, StringComparer.Ordinal);
        }
        hash.Add(cards.Summary, StringComparer.Ordinal);
        foreach (var card in cards.Open.Concat(cards.Merged).Concat(cards.Handled))
        {
            hash.Add(cards.NodeOf(card));
            hash.Add(card.Id, StringComparer.Ordinal);
            hash.Add(card.Bin);
            hash.Add(card.State);
            hash.Add(card.Kind, StringComparer.Ordinal);
            hash.Add(card.Subject, StringComparer.Ordinal);
            hash.Add(card.Title, StringComparer.Ordinal);
            hash.Add(card.Summary, StringComparer.Ordinal);
            hash.Add(card.Detail, StringComparer.Ordinal);
            hash.Add(card.Link, StringComparer.Ordinal);
            // The row's "stale 5 h" (#736) is counted from the clock, so it moves the fingerprint as the hour turns.
            words.Add(CardsView<RgbaImage>.StaleMark(card, now, CardsView<RgbaImage>.DefaultStaleCardAfter));
            foreach (var choice in card.Choices)
            {
                hash.Add(choice.Label, StringComparer.Ordinal);
                hash.Add(choice.Verb, StringComparer.Ordinal);
                hash.Add(choice.Status, StringComparer.Ordinal);
                hash.Add(choice.Note, StringComparer.Ordinal);
                hash.Add(choice.Consequence, StringComparer.Ordinal);
                hash.Add(choice.Cost, StringComparer.Ordinal);
                hash.Add(choice.Hint, StringComparer.Ordinal);
                hash.Add(choice.Recommended);
            }
            hash.Add(card.QuestionsAction, StringComparer.Ordinal);
            foreach (var question in card.Questions ?? [])
            {
                hash.Add(question.Text, StringComparer.Ordinal);
                foreach (var option in question.Options)
                {
                    hash.Add(option.Tag, StringComparer.Ordinal);
                    hash.Add(option.Label, StringComparer.Ordinal);
                    hash.Add(option.Explanation, StringComparer.Ordinal);
                    hash.Add(option.Recommended);
                }
            }
            hash.Add(PullRequestLinks.Of(card) is { } pr && PullRequestLinks.Lists(pullRequests, pr));
            foreach (var link in (ideas ?? IdeasScreen.Empty).LinksIn($"{card.Title}\n{card.Detail}")) hash.Add(link);
        }
        foreach (var held in cards.Held)
        {
            hash.Add(held.Line, StringComparer.Ordinal);
        }
        // One that this window began opens by itself, whatever nodes are picked and page is shown: the frame that sees its card does it.
        foreach (var pairing in cards.Pairings ?? [])
        {
            hash.Add(pairing.Id, StringComparer.Ordinal);
            hash.Add(pairing.State);
            hash.Add(pairing.Outcome, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// True when a build for the page ask <paramref name="ask"/>, showing <paramref name="shown"/> (<see cref="Fingerprint"/>),
    /// differs from what was last drawn; remembers it as the drawn one. Decided on what the build shows, so an "ago" is redrawn
    /// the moment it turns over, and a node event that changes nothing on the page draws nothing.
    /// </summary>
    public bool WorthAFrame(int ask, long shown)
    {
        var current = (ask, shown);
        if (_drawn == current)
        {
            return false;
        }

        _drawn = current;
        _drawnData = null;
        _drawnWithoutLight = null;
        return true;
    }

    /// <summary>What a build is worth to the window, as <see cref="Judge(int, Fingerprints, Func{long})"/> says it.</summary>
    internal enum Worth
    {
        /// <summary>It shows what was drawn: no frame.</summary>
        Nothing,

        /// <summary>It shows something new beside the update light's phase: a frame in full.</summary>
        Frame,

        /// <summary>Only the update light's phase moved: a frame narrowed to the light's glyph.</summary>
        LightOnly,

        /// <summary>Only a clock word turned over (an "ago", a counted second): a time-driven frame, paced by what a frame costs, not a change.</summary>
        TimeDriven,
    }

    private long? _drawnData;

    private long? _drawnWithoutLight;

    /// <summary>
    /// <see cref="WorthAFrame"/> that also says when the update light's phase is the only thing that moved: <paramref name="shown"/> counts the light,
    /// <paramref name="withoutLight"/> (asked for only when <paramref name="shown"/> differs) does not, and a build that differs from the drawn one by
    /// the light alone is <see cref="Worth.LightOnly"/>. A different page ask is never light only. Remembers the build as the drawn one.
    /// </summary>
    internal Worth Judge(int ask, long shown, Func<long> withoutLight) => Judge(ask, shown, null, withoutLight);

    /// <summary>
    /// <see cref="Judge(int, long, Func{long})"/> over a <see cref="Split"/> fingerprint: a build whose data part stands (same page ask) and whose clock part
    /// moved is <see cref="Worth.TimeDriven"/>, a moved data part is a change. <paramref name="withoutLight"/> counts the clock part too.
    /// </summary>
    internal Worth Judge(int ask, Fingerprints shown, Func<long> withoutLight) => Judge(ask, shown.Whole, shown.Data, withoutLight);

    private Worth Judge(int ask, long shown, long? data, Func<long> withoutLight)
    {
        var current = (ask, shown);
        if (_drawn == current)
        {
            return Worth.Nothing;
        }
        if (data is { } d && _drawn is { } before && before.Ask == ask && _drawnData == d)
        {
            // Only a clock word turned over: nothing the data says moved. Remembered as drawn, with its light-free reading unknown until a build needs it.
            _drawn = current;
            _drawnWithoutLight = null;
            return Worth.TimeDriven;
        }
        _drawnData = data;
        var sans = withoutLight();
        var lightOnly = _drawn is { } was && was.Ask == ask && _drawnWithoutLight == sans;
        _drawn = current;
        _drawnWithoutLight = sans;
        return lightOnly ? Worth.LightOnly : Worth.Frame;
    }

    /// <summary>Whether <paramref name="shown"/> for the page ask <paramref name="ask"/> is what was last drawn; remembers nothing.</summary>
    public bool Drawn(int ask, long shown) => _drawn == (ask, shown);

    /// <summary>Forgets what was drawn, so the next build is worth a frame (a build that failed is tried again).</summary>
    public void Forget()
    {
        _drawn = null;
        _drawnData = null;
        _drawnWithoutLight = null;
    }

    // The frame line's window (pilot #1443), as tianwen's GUI writes one every five seconds: what the frames took, what the render
    // thread allocated, the collections, the page builds and the process's processor time, so a change to the frame schedule is read
    // from gui.log and not guessed. Render thread only, but for the builds, which the builder counts (Interlocked).
    private readonly TimeSpan _lineEvery = lineEvery ?? TimeSpan.FromSeconds(5);

    /// <summary>
    /// What the frame schedule did since it was last asked: the frames it drew full and narrowed, and the narrowed ones' area against the window's.
    /// Read (and so started over) once for each frame line; set by the window from the loop's counts, null where there is none (a test, a capture).
    /// </summary>
    public Func<NarrowedFrames>? Narrowing { get; set; }
    private readonly List<double> _paints = new(512);

    // Each stage's milliseconds a frame (FrameStages), one list per stage, written by the render thread alone, so no lock.
    // How many times each kept chrome part was built since the last line (PIL1443), written by the render thread alone.
    private readonly int[] _keptBuilds = new int[FrameStages.KeptCount];

    private readonly List<double>[] _stageMs = [.. Enumerable.Range(0, FrameStages.Count).Select(_ => new List<double>(512))];
    private long _lineFrom = System.Diagnostics.Stopwatch.GetTimestamp();
    private long _lineAllocated = GC.GetAllocatedBytesForCurrentThread();
    private int _lineGen0 = GC.CollectionCount(0);
    private int _lineGen2 = GC.CollectionCount(2);
    private TimeSpan _linePaused = GC.GetTotalPauseDuration();
    private TimeSpan _lineCpu = Environment.CpuUsage.TotalTime;
    private long _lineBuilds;
    private long _lineBuildTicks;

    // What asked for frames since the last line, by cause (FrameCause): asks, not frames, since several asks before a frame are one.
    private readonly long[] _asks = new long[Enum.GetValues<FrameCause>().Length];

    /// <summary>Counts one ask for a frame, for the frame line: which of the window's causes keeps a page drawing.</summary>
    public void Asked(FrameCause cause) => Interlocked.Increment(ref _asks[(int)cause]);

    /// <summary>
    /// Counts one frame of the render thread, logs it when it took longer than <see cref="SlowFrame"/> (with the page and what it
    /// drew; <paramref name="summary"/> is asked for only then), and once five seconds (<c>lineEvery</c>) has passed since the last line,
    /// writes the frame line for the frames since. True when it logged the frame as slow.
    /// </summary>
    /// <param name="stages">What each stage of the frame took (the pick-up, the rail, the page's tree build, arrange and paint, the layer, the cards panel); cleared here, for the next frame. Null adds none to the line.</param>
    public bool Frame(TimeSpan took, object page, Func<string> summary, FrameStages? stages = null)
    {
        Interlocked.Increment(ref _frames);
        _paints.Add(took.TotalMilliseconds);
        if (stages is not null)
        {
            for (var i = 0; i < _stageMs.Length; i++)
            {
                _stageMs[i].Add(stages.Took((FrameStage)i).TotalMilliseconds);
            }
            for (var i = 0; i < _keptBuilds.Length; i++)
            {
                _keptBuilds[i] += stages.BuildsOf((KeptPartName)i);
            }
            stages.Clear();
        }
        var slow = took > SlowFrame;
        if (slow)
        {
            logger.LogWarning("Slow frame: {Milliseconds} ms on {Page}: {Summary}", (int)took.TotalMilliseconds, page, summary());
        }
        if (System.Diagnostics.Stopwatch.GetElapsedTime(_lineFrom) >= _lineEvery)
        {
            WriteLine(page);
        }
        return slow;
    }

    /// <summary>Writes the frame line now for the frames since the last one, as a test asks (no wall clock to wait out); a window with no frame writes none.</summary>
    internal void WriteLineNow(object page)
    {
        if (_paints.Count > 0)
        {
            WriteLine(page);
        }
    }

    // The window's line, then a fresh window. Written at a frame, so a window nothing was drawn in writes no line: an idle window logs nothing.
    private void WriteLine(object page)
    {
        var seconds = System.Diagnostics.Stopwatch.GetElapsedTime(_lineFrom).TotalSeconds;
        _paints.Sort();
        double At(double share) => _paints[Math.Min(_paints.Count - 1, (int)(share * _paints.Count))];
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var cpu = Environment.CpuUsage.TotalTime;
        var (builds, buildTicks) = (Interlocked.Read(ref _builds), Interlocked.Read(ref _buildTicks));
        logger.LogInformation(
            "Frames in {Seconds:0.#} s on {Page}: {Frames}, paint median {Median:0.#} ms, 90th {P90:0.#} ms, 95th {P95:0.#} ms, most {Most:0.#} ms, {KbAFrame:0} KB a frame on the render thread; {Builds} page builds, {BuildMs:0} ms; gen0 {Gen0}, gen2 {Gen2}, paused {PausedMs:0} ms; the process {Cores:0.###} cores; {Narrowed}asked by {Asks}{Stages}",
            seconds, page, _paints.Count, At(0.5), At(0.9), At(0.95), _paints[^1], (allocated - _lineAllocated) / 1024.0 / _paints.Count,
            builds - _lineBuilds, TimeSpan.FromTicks(buildTicks - _lineBuildTicks).TotalMilliseconds,
            GC.CollectionCount(0) - _lineGen0, GC.CollectionCount(2) - _lineGen2, (GC.GetTotalPauseDuration() - _linePaused).TotalMilliseconds,
            (cpu - _lineCpu).TotalSeconds / seconds, Narrowing?.Invoke().Say() is { } narrowed ? narrowed + "; " : "", AsksSinceLine(), StagesSinceLine());
        _paints.Clear();
        _lineFrom = System.Diagnostics.Stopwatch.GetTimestamp();
        _lineAllocated = allocated;
        _lineGen0 = GC.CollectionCount(0);
        _lineGen2 = GC.CollectionCount(2);
        _linePaused = GC.GetTotalPauseDuration();
        _lineCpu = cpu;
        (_lineBuilds, _lineBuildTicks) = (builds, buildTicks);
    }

    // The stages since the last line, as "; stages (median/95th ms): pickup 0.1/0.4, rail 0.3/0.5, ...", empty when no frame brought any; and a fresh window.
    private string StagesSinceLine()
    {
        var said = new List<string>();
        for (var i = 0; i < _stageMs.Length; i++)
        {
            var ms = _stageMs[i];
            if (ms.Count > 0)
            {
                ms.Sort();
                said.Add($"{(FrameStage)i} {ms[Math.Min(ms.Count - 1, ms.Count / 2)]:0.##}/{ms[Math.Min(ms.Count - 1, (int)(0.95 * ms.Count))]:0.##}".ToLowerInvariant());
                ms.Clear();
            }
        }
        var kept = new List<string>();
        for (var i = 0; i < _keptBuilds.Length; i++)
        {
            if (_keptBuilds[i] > 0)
            {
                kept.Add($"{(KeptPartName)i} {_keptBuilds[i]}".ToLowerInvariant());
            }
            _keptBuilds[i] = 0;
        }
        // The chrome parts that were built again, so the log shows when the rail, the window's frame, the layer or the panel is not kept ("none" when every frame kept them).
        var rebuilt = said.Count == 0 && kept.Count == 0 ? "" : "; kept chrome built: " + (kept.Count == 0 ? "none" : string.Join(", ", kept));
        return (said.Count == 0 ? "" : "; stages (median/95th ms): " + string.Join(", ", said)) + rebuilt;
    }

    // The asks since the last line, as "build 5, change 3, glyphs 12", the causes that asked; and a fresh count.
    private string AsksSinceLine()
    {
        var said = new List<string>();
        foreach (var cause in Enum.GetValues<FrameCause>())
        {
            if (Interlocked.Exchange(ref _asks[(int)cause], 0) is var n and > 0)
            {
                said.Add($"{cause.ToString().ToLowerInvariant()} {n}");
            }
        }
        return said.Count == 0 ? "nothing" : string.Join(", ", said);
    }
}

/// <summary>What asked pilot-gui's window for a frame, as the frame line counts it.</summary>
internal enum FrameCause
{
    /// <summary>A page build that showed something new.</summary>
    Build,

    /// <summary>A change asked for one (a view's Changed, a read come back, a press): <c>Redraw</c>.</summary>
    Change,

    /// <summary>The font atlas still rasterising glyphs.</summary>
    Glyphs,

    /// <summary>A tooltip falling due.</summary>
    Tooltip,

    /// <summary>A toast fading.</summary>
    Fade,

    /// <summary>The For you bar's hover open or close falling due.</summary>
    Hover,

    /// <summary>Another launch handing this window a link.</summary>
    Handoff,

    /// <summary>A link-lit card's highlight ending.</summary>
    Highlight,

    /// <summary>The update light changing phase.</summary>
    Light,

    /// <summary>A clock word on the shown page turning over (an "ago", a counted second): drawn at the interval the frame schedule's cost pacing allows.</summary>
    TimeDriven,
}

/// <summary>
/// A <see cref="FrameWatch.Split"/> fingerprint: the <see cref="Data"/> part, the <see cref="Clock"/> part, and how often the clock words <see cref="Turn"/>
/// over (null when the page shows none, so it owes no time-driven frame).
/// </summary>
internal readonly record struct Fingerprints(long Data, long Clock, TimeSpan? Turn = null)
{
    /// <summary>Both parts as one number: what <see cref="FrameWatch.Fingerprint"/> returns.</summary>
    public long Whole => HashCode.Combine(Data, Clock);
}

/// <summary>The clock words a fingerprint counts: hashed, and read for the finest unit they show.</summary>
internal sealed partial class ClockWords
{
    private HashCode _hash;
    private bool _seconds;
    private bool _coarser;

    public void Add(string? word)
    {
        _hash.Add(word, StringComparer.Ordinal);
        if (word is null)
        {
            return;
        }
        if (SecondsWord().IsMatch(word))
        {
            _seconds = true;
        }
        else if (CoarseWord().IsMatch(word))
        {
            _coarser = true;
        }
    }

    public long Hash => _hash.ToHashCode();

    /// <summary>A second where a word counts seconds, else a minute where one counts minutes or more; null for no clock word.</summary>
    public TimeSpan? Turn => _seconds ? TimeSpan.FromSeconds(1) : _coarser ? TimeSpan.FromMinutes(1) : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+\s*s\b")]
    private static partial System.Text.RegularExpressions.Regex SecondsWord();

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+\s*[mhd]\b")]
    private static partial System.Text.RegularExpressions.Regex CoarseWord();
}

/// <summary>
/// What the frame schedule drew in a frame line's window: <paramref name="Full"/> frames of the whole window and <paramref name="Narrowed"/> of a part, the
/// narrowed ones' area together (<paramref name="NarrowedPixels"/>, overlaps counted twice) against the window's size (<paramref name="WindowPixels"/>).
/// </summary>
internal readonly record struct NarrowedFrames(long Full, long Narrowed, double NarrowedPixels, double WindowPixels, long TimeDriven = 0, TimeSpan Interval = default)
{
    /// <summary>
    /// The line's words: "frames full 3, narrowed 9 (each repainted 4.2% of the window)"; none when the schedule drew nothing in the window. A window of
    /// no size says no share.
    /// </summary>
    public string? Say()
    {
        if (Full + Narrowed == 0)
        {
            return null;
        }
        var paced = TimeDriven > 0 ? $", time-driven {TimeDriven} at {Interval.TotalSeconds.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)} s" : "";
        var share = Narrowed > 0 && WindowPixels > 0
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $" (each repainted {100.0 * NarrowedPixels / Narrowed / WindowPixels:0.#}% of the window)")
            : "";
        return $"frames full {Full}, narrowed {Narrowed}{share}{paced}";
    }
}
