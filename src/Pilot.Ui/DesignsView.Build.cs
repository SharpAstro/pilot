using DIR.Lib;
using Pilot.Cells;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// Build this version (PIL1153): the design page's one declaration, drawn by the window and the terminal alike. The button sends <c>design-build</c> for the
/// version on show; a design with no repo asks for one first, and a design that came from an idea asks for the milestone its idea is planned into. The page
/// then shows the flights built from that version (the snapshot's <c>FromDesign</c> and <c>FromDesignVersion</c>) with their state and PR, and while one
/// flies the button is not offered.
/// </summary>
internal sealed partial class DesignsView<TSurface>
{
    /// <summary>Asked to build a version (PIL1153): the design's id, the version, the repo and the milestone (each null when the page did not ask). The host sends <c>design-build</c> and answers with <see cref="Built"/>.</summary>
    public Action<string, int, string?, string?>? OnBuild { get; set; }

    /// <summary>Asked for a flight's page (its code): the link on a built version's line.</summary>
    public Action<string>? OnFlight { get; set; }

    /// <summary>Asked to open a web page (its address): the link on a built version's PR.</summary>
    public Action<string>? OnUrl { get; set; }

    private const string BuildKey = "designs:build";

    /// <summary>The label of the button: what it does to the version on show.</summary>
    internal const string BuildLabel = "Build this version";

    // What the page asks while a build is being put together: the design and version it is for (a change of either forgets it), the choices made so far.
    private (string Id, int Version)? _buildFor;
    private bool _buildAsking;
    private string? _buildRepo;
    private string? _buildMilestone;
    private string? _buildNote;
    private DesignsScreen? _buildScreen;

    private sealed record BuildAnswer(string Id, int Version, string? Flight, string? Why);
    private BuildAnswer? _buildAnswer;

    /// <summary>What the node answered to the last build when it refused, or the code of the flight it made; null before any.</summary>
    internal string? BuildNote => _buildNote;

    /// <summary>Whether the page is asking for a repo or a milestone before it sends.</summary>
    internal bool BuildAsking => _buildAsking;

    private bool Building => StartPresses.PendingOf(BuildKey) is not null;

    // A design with a repo of its own, or one from an idea (whose repo is the idea's), asks for no repo.
    internal static bool NeedsRepo(DesignRow row) => string.IsNullOrWhiteSpace(row.Repo) && row.Ideas().Length == 0;

    // Only the first build plans the idea; a later one files a fresh issue in the idea's repo and asks for no milestone.
    internal static bool NeedsMilestone(DesignRow row) => row.Ideas().Length > 0 && row.Builds.Length == 0;

    /// <summary>The flights built from the version <paramref name="version"/> of the design <paramref name="design"/> on the screen, oldest first.</summary>
    internal static FlightRow[] BuiltFrom(DesignsScreen? screen, DesignRow design, int version, NodeMark? node = null) => DesignReads.BuiltOf(screen?.Flights, design, version, node);

    /// <summary>The flight of that version that is still in the air (not landed), or null: while there is one the node refuses a second build.</summary>
    internal static FlightRow? InTheAir(DesignsScreen? screen, DesignRow design, int version, NodeMark? node = null) => BuiltFrom(screen, design, version, node).LastOrDefault(f => f.State != FlightState.Landed);

    /// <summary>The open milestones the idea of <paramref name="row"/> can be planned into: those of its repo, newest first.</summary>
    internal static MilestoneRow[] MilestonesFor(DesignsScreen? screen, DesignRow row)
    {
        var repo = IdeaIds.Parse(row.Ideas().FirstOrDefault() ?? "").Ref?.Repo ?? RepoName(row.Repo) ?? IdeaIds.DefaultRepo;
        return [.. (screen?.Milestones ?? []).Where(m => string.Equals(m.Repo, repo, StringComparison.OrdinalIgnoreCase)).OrderByDescending(m => m.Number)];
    }

    private static string? RepoName(string? repo) => string.IsNullOrWhiteSpace(repo) ? null : repo.Trim().Split('/', '\\')[^1];

    /// <summary>
    /// Presses Build this version for the version on show: asks for the repo, then the milestone, where the design needs them, and sends once it has them. False
    /// while it asks, while a build is with the node, while a flight of the version flies, or with no version or host.
    /// </summary>
    public bool Build()
    {
        if (_buildScreen?.Open is not { Version: { } version } page || OnBuild is null || Building || InTheAir(_buildScreen, page.Detail.Row, version, page.Node) is not null)
        {
            return false;
        }
        var row = page.Detail.Row;
        _buildNote = null;
        if (NeedsRepo(row) && _buildRepo is null || NeedsMilestone(row) && _buildMilestone is null)
        {
            _buildAsking = true;
            return false;
        }
        _buildAsking = false;
        StartPresses.NotePending(BuildKey, BuildKey);
        OnBuild(row.Id, version, NeedsRepo(row) ? _buildRepo : null, NeedsMilestone(row) ? _buildMilestone : null);
        return true;
    }

    /// <summary>Takes <paramref name="repo"/> as the repo to build in, and goes on to the next question or sends.</summary>
    public bool PickBuildRepo(string repo)
    {
        _buildRepo = repo;
        return Build();
    }

    /// <summary>Takes <paramref name="milestone"/> as the milestone the idea is planned into, and sends.</summary>
    public bool PickBuildMilestone(string milestone)
    {
        _buildMilestone = milestone;
        return Build();
    }

    /// <summary>Drops the question and the choices made: the Cancel of the ask.</summary>
    public void CancelBuild()
    {
        _buildAsking = false;
        _buildRepo = null;
        _buildMilestone = null;
    }

    /// <summary>The host's answer to a build: the flight it made (<paramref name="flight"/>) or why the node refused (<paramref name="why"/>). Safe from any thread.</summary>
    public void Built(string id, int version, string? flight, string? why) =>
        Volatile.Write(ref _buildAnswer, new BuildAnswer(id, version, flight, why));

    private void ApplyBuildAnswer()
    {
        if (Interlocked.Exchange(ref _buildAnswer, null) is not { } answer)
        {
            return;
        }
        StartPresses.NotePending(BuildKey, null);
        _buildRepo = null;
        _buildMilestone = null;
        _buildNote = answer.Flight is { } code ? $"Built as {code}." : answer.Why ?? "the node refused";
    }

    // The page's own state belongs to the design and version on show: another one starts with no question asked and no choice made.
    private void NoteBuildTarget(DesignsScreen screen)
    {
        _buildScreen = screen;
        var shown = screen.Open is { Version: { } v } open ? (open.Detail.Row.Id, v) : ((string, int)?)null;
        if (_buildFor != shown)
        {
            _buildFor = shown;
            _buildAsking = false;
            _buildRepo = null;
            _buildMilestone = null;
            _buildNote = null;
        }
    }

    // The document's short line under the first row (PIL1191): the flights built from the version on show, one line each (code linking to the flight, its state, its PR linking
    // to GitHub), the question the build asks first, and what the node answered. No heading, and nothing at all while there is nothing to show. The button itself is on the back row.
    private IEnumerable<Layout.Node> BuildPart(DesignPage page)
    {
        if (page.Version is not { } version)
        {
            yield break;
        }
        var row = page.Detail.Row;
        // Shown during the ask too, as the back row's is (#1210 R1.9): the two places agree, and a second press re-asks.
        if (!BuildOnFirstRow && BuildButton(page) is { } button)
        {
            // A page too narrow for the button beside the title and the chip has it as the document's first line instead (PIL1191).
            yield return Layout.Builder.HStack(button).WithGap(6f).RowH(26f);
        }
        var built = BuiltFrom(_buildScreen, row, version, page.Node);
        foreach (var flight in built.OrderByDescending(f => f.CreatedAt).Take(3))
        {
            yield return BuiltLine(flight);
        }
        if (InTheAir(_buildScreen, row, version, page.Node) is not null)
        {
            yield break;
        }
        if (_buildAsking && !Building)
        {
            foreach (var node in BuildAsk(row))
            {
                yield return node;
            }
        }
        if (_buildNote is { } note)
        {
            yield return Layout.Builder.HStack(WrappedProse.OneLine(note, 12f, Bright).Whole(note)).RowH(22f);
        }
    }

    private Layout.Node BuiltLine(FlightRow flight)
    {
        var code = flight.Code;
        // This page holds no legs, and a place needs them (#1891): it says only what the row alone settles, landed or on hold, never "flying".
        var state = flight.State == FlightState.Landed ? FlightPlaces.Lower(FlightPlace.Landed) : flight.OnHold is not null ? FlightPlaces.Lower(FlightPlace.OnHold) : null;
        var text = flight.PullRequest is { } pr ? (state is null ? $"PR #{pr}" : $"{state}, PR #{pr}") : state ?? "";
        Layout.Node Link(string label, string hit, string tip, Action? go) =>
            go is null
                ? Layout.Builder.Text(label, 12f, Bright, TextAlign.Center, TextAlign.Center).Pad(8f, 0f).WAuto().HFixed(26f)
                : Layout.Builder.Button(label, Layout.ButtonKind.Standard, go, UiThemes.Current, tooltip: tip, hit: new HitResult.ButtonHit(hit)).WAuto();
        List<Layout.Node> parts =
        [
            Link(code, $"designs:flight:{code}", $"Open the flight {code}", OnFlight is null ? null : () => OnFlight(code)),
            WrappedProse.OneLine(state ?? "", 12f, Dim, selectable: false, vAlign: TextAlign.Center).WStar().HFixed(26f).Whole(text),
        ];
        if (flight.PullRequestUrl is { Length: > 0 } url && flight.PullRequest is { } number)
        {
            parts.Add(Link($"PR #{number}", $"designs:pr:{code}", $"Open {url}", OnUrl is null ? null : () => OnUrl(url)));
        }
        return Layout.Builder.HStack([.. parts]).WithGap(6f).RowH(26f);
    }

    /// <summary>Whether the page is wide enough for Build this version on the back row: below it the title would have no room left and its ellipsis would run onto the version chip.</summary>
    private bool BuildOnFirstRow => (Terminal is { } cells ? cells.Columns * PrototypeCells.CellWidth : _width) >= 600f;

    /// <summary>The Build this version button for the back row (PIL1191), after the version chip: one height, the same Presses feedback. Null with no version, or while a flight of it flies.</summary>
    private Layout.Node? BuildButton(DesignPage page)
    {
        if (page.Version is not { } version || InTheAir(_buildScreen, page.Detail.Row, version, page.Node) is not null)
        {
            return null;
        }
        var row = page.Detail.Row;
        if (_awayNode is { } away && _awayId == row.Id)
        {
            return Layout.Builder.Button(BuildLabel, Layout.ButtonKind.Standard, static () => { }, UiThemes.Current, disabledReason: $"{away.Name} is away: the build goes to the node the design is on, once it answers").WAuto().HFixed(BackRowH);
        }
        var target = NeedsRepo(row) ? "in the repo you pick" : NeedsMilestone(row) ? $"its idea {row.Ideas()[0]}, in the milestone you pick" : $"in {row.Repo}";
        return StartPresses.Button(BuildKey, BuildKey,
            () => Layout.Builder.Button(BuildLabel, Layout.ButtonKind.Standard, () => Build(), UiThemes.Current,
                tooltip: $"Files an issue with v{version} of {row.ShownId} and flies it {target}; the review holds the build to this version", hit: new HitResult.ButtonHit(BuildKey)),
            _ => CardsView<TSurface>.Dead("Building…", $"Building v{version} of {row.ShownId}")).WAuto().HFixed(BackRowH);
    }

    /// <summary>The line under the repo question for a repo the node does not list: the command that builds into any repo.</summary>
    internal static string OtherRepoLine(string id) => $"Another repo: pilot design build {id} --repo <name>";

    // The question before the send: the repos of the node (a design with no repo), then the open milestones of the idea's repo, as chips of one row height.
    private IEnumerable<Layout.Node> BuildAsk(DesignRow row)
    {
        if (NeedsRepo(row) && _buildRepo is null)
        {
            yield return Layout.Builder.HStack(WrappedProse.OneLine("Which repo is it built in?", 12f, Bright, selectable: false).Whole("Which repo is it built in?")).RowH(22f);
            var repos = _buildScreen?.Repos ?? [];
            if (repos.Count == 0)
            {
                yield return WrappedProse.OneLine("The node lists no repos.", 12f, Dim).RowH(22f).Whole("The node lists no repos.");
            }
            else
            {
                foreach (var repo in repos)
                {
                    var chosen = repo;
                    yield return Chip(chosen, $"designs:build-repo:{chosen}", $"Build in {chosen}", () => { PickBuildRepo(chosen); });
                }
            }
            // The chips are the repos the node tracks; one nothing has flown in yet is named on the command line (the review of #1179, #1180 R1.7).
            var other = OtherRepoLine(row.ShownId);
            yield return WrappedProse.OneLine(other, 11f, Dim).RowH(20f).Whole(other);
        }
        else
        {
            yield return Layout.Builder.HStack(WrappedProse.OneLine("Which milestone is its idea planned into?", 12f, Bright, selectable: false).Whole("Which milestone is its idea planned into?")).RowH(22f);
            var milestones = MilestonesFor(_buildScreen, row);
            if (milestones.Length == 0)
            {
                yield return WrappedProse.OneLine("No open milestone in its repo.", 12f, Dim).RowH(22f).Whole("No open milestone in its repo.");
            }
            else
            {
                foreach (var m in milestones)
                {
                    var chosen = m;
                    yield return Chip(chosen.Title, $"designs:build-milestone:{chosen.Number}", $"Plan the idea into {chosen.Title}", () => { PickBuildMilestone(chosen.Title); });
                }
            }
        }
        yield return Chip("Cancel", "designs:build-cancel", "Do not build", CancelBuild);
    }

    // One full-width row of the column's one row height, like a version's: a long name ends in an ellipsis and the tooltip says it whole, never a chip wider than its column.
    private static Layout.Node Chip(string label, string hit, string tip, Action press) =>
        Layout.Builder.Button(CardsView<TSurface>.Ellipsize(label, ChipFits), Layout.ButtonKind.Standard, press, UiThemes.Current, tooltip: tip, hit: new HitResult.ButtonHit(hit)).RowH(26f);

    // The characters of a repo or milestone name a chip shows before its ellipsis: the library's button does not cut its label, so the name is cut to what the narrowest column holds.
    private const int ChipFits = 30;
}
