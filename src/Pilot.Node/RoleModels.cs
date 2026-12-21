using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The range of model and effort each kind of session the node starts runs on (#114, #599): the watchtower and workers
/// start on Sonnet, planners and reviewers on Opus, unless the settings say otherwise. A leg's own <c>--model</c> or
/// <c>--effort</c> still wins for its worker. Read when a session starts, so <c>set node worker-range opus..opus-xhigh</c>
/// applies to the next one, with no restart.
/// </summary>
public sealed partial class RoleModels
{
    public const string Watchtower = "watchtower";
    public const string Worker = "worker";
    public const string Planner = "planner";
    public const string Reviewer = "reviewer";
    public const string Designer = "designer";
    /// <summary>The thinking tier of autopilot (PIL1285): a short session that finds a cause and ends with one decision.</summary>
    public const string Investigator = "investigator";
    public const string NoneValue = "none";

    public static IReadOnlyList<string> Roles { get; } = [Watchtower, Worker, Planner, Reviewer, Designer, Investigator];

    public static IReadOnlyList<string> Efforts { get; } = ["low", "medium", "high", "xhigh", "max"];

    /// <summary>Passes no model or effort for any role: what a test's commander and watchtower run with.</summary>
    public static RoleModels Unset { get; } = new(null, defaults: false);

    private readonly bool _defaults;
    private readonly Lock _lock = new();
    private NodeSettings _settings = new();

    public RoleModels(NodeSettings? settings, bool defaults = true)
    {
        _defaults = defaults;
        Apply(settings ?? new NodeSettings());
    }

    /// <summary>The setting that holds a role's range (<c>worker-range</c>: <c>sonnet-high..opus-xhigh</c>).</summary>
    public static string RangeKey(string role) => role + "-range";

    /// <summary>A role's built-in range: its default model (the watchtower at medium effort, the others at Claude Code's own effort), up to the max a ladder or a deep review steps to.</summary>
    public static RoleRange BuiltIn(string role) => role switch
    {
        Worker => new RoleRange(new ModelPair("sonnet", null), new ModelPair("opus", "xhigh")),
        Watchtower => new RoleRange(new ModelPair("sonnet", DefaultWatchtowerEffort), new ModelPair("sonnet", "high")),
        _ => new RoleRange(new ModelPair("opus", null), new ModelPair("opus", "high")),
    };

    /// <summary>Why a role's built-in range is what it is, for the setting's detail.</summary>
    public static string BuiltInWhy(string role) => role switch
    {
        Worker => "sonnet by default as most legs are routine; a redone leg climbs to opus at xhigh",
        Watchtower => "sonnet by default as it is the longest-lived session and the costliest per turn; it has no ladder; it starts at medium, so Claude Code's own effort never decides it",
        Planner => "opus by default as it decides everything after it; effort is left to Claude Code",
        Designer => "opus by default as a design is judgement made in conversation, one short turn per brief piece; effort is left to Claude Code",
        Investigator => "opus by default as it decides whether the person is rung and what is filed, in one short run; the watchtower's routine presses stay on sonnet",
        _ => "opus by default as review is judgement; a deep review runs on the max, opus at high",
    };

    /// <summary>The model the summary runs on unless the settings say otherwise (<see cref="NodeSettings.SummaryModelKey"/>).</summary>
    public const string BuiltInSummaryModel = "sonnet";

    /// <summary>Why the summary's built-in model is what it is, for the setting's detail.</summary>
    public const string SummaryModelWhy = "sonnet by default: the summary is what the person reads first, and Haiku's summaries relayed stale cards and internal words";

    /// <summary>Whether <paramref name="text"/> names a model Claude Code takes: an alias (sonnet, opus, haiku) or a full id (<c>claude-sonnet-5-5</c>, with an optional <c>[1m]</c>).</summary>
    public static bool IsModelName(string text) =>
        text is "sonnet" or "opus" or "haiku"
        || (text.StartsWith("claude-", StringComparison.Ordinal) && text.Length > "claude-".Length
            && text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '[' or ']'));

    /// <summary>The model the summary's call runs on: this node's own setting, else the fleet's, else <see cref="BuiltInSummaryModel"/>. Read at each call, so a set applies with no restart.</summary>
    public string SummaryModel => SummaryModelWithSource().Model;

    /// <summary>The summary's model and where it comes from (<see cref="SettingSources.ThisNode"/>, <see cref="SettingSources.Fleet"/> or <see cref="SettingSources.BuiltIn"/>).</summary>
    public (string Model, string Source) SummaryModelWithSource()
    {
        if (Raw(NodeSettings.SummaryModelKey) is { } own && IsModelName(own))
        {
            return (own, SettingSources.ThisNode);
        }
        if (FleetRaw(NodeSettings.SummaryModelKey) is { } fleet && IsModelName(fleet))
        {
            return (fleet, SettingSources.Fleet);
        }
        return (BuiltInSummaryModel, SettingSources.BuiltIn);
    }

    /// <summary>The role's range: this node's own, else the fleet's, else the built-in.</summary>
    public RoleRange Range(string role) => RangeWithSource(role).Range;

    /// <summary>The role's range and where it comes from (<see cref="SettingSources.ThisNode"/>, <see cref="SettingSources.Fleet"/> or <see cref="SettingSources.BuiltIn"/>).</summary>
    public (RoleRange Range, string Source) RangeWithSource(string role)
    {
        if (Raw(RangeKey(role)) is { } own && RoleRange.TryParse([own], out var mine, out _))
        {
            return (mine, SettingSources.ThisNode);
        }
        if (FleetRaw(RangeKey(role)) is { } fleet && RoleRange.TryParse([fleet], out var shared, out _))
        {
            return (shared, SettingSources.Fleet);
        }
        return (BuiltIn(role), SettingSources.BuiltIn);
    }

    /// <summary>The fleet's range for the role, when one was set; null when none was.</summary>
    public RoleRange? FleetRange(string role) =>
        FleetRaw(RangeKey(role)) is { } v && RoleRange.TryParse([v], out var range, out _) ? range : null;

    /// <summary>This node's effective range for every role, with its source: what the node publishes.</summary>
    public RoleRangeInfo[] Ranges() => [.. Roles.Select(r =>
    {
        var (range, source) = RangeWithSource(r);
        return new RoleRangeInfo(r, range.ToString(), source);
    })];

    private string? FleetRaw(string key)
    {
        lock (_lock)
        {
            return _settings.FleetRoles?.GetValueOrDefault(key);
        }
    }

    /// <summary>Raised after <see cref="Apply"/>, for what runs on a setting it must not wait to be asked again (the pull request watch's pace).</summary>
    public event Action? Applied;

    public void Apply(NodeSettings settings)
    {
        lock (_lock)
        {
            _settings = settings;
        }
        Applied?.Invoke();
    }

    /// <summary>How long the pull request watch waits between reads while no client shows the Pull requests page
    /// (<see cref="NodeSettings.PrWatchIdleKey"/>); <see cref="NodeSettings.DefaultPrWatchIdle"/> unless the settings say otherwise.</summary>
    public TimeSpan PrWatchIdle
    {
        get
        {
            lock (_lock)
            {
                return _settings.PrWatchIdle ?? NodeSettings.DefaultPrWatchIdle;
            }
        }
    }

    /// <summary>How long a peer must be unheard before its flights may be taken over (<see cref="NodeSettings.AdoptAfterKey"/>);
    /// <see cref="NodeSettings.DefaultAdoptAfter"/> unless the settings say otherwise.</summary>
    public TimeSpan AdoptAfter
    {
        get
        {
            lock (_lock)
            {
                return _settings.AdoptAfter ?? NodeSettings.DefaultAdoptAfter;
            }
        }
    }

    /// <summary>How long a landed flight stays live before it is archived (<see cref="NodeSettings.ArchiveLandedAfterKey"/>); the default unless set, null when off.</summary>
    public TimeSpan? ArchiveLandedAfter
    {
        get
        {
            lock (_lock)
            {
                return _settings.ArchiveLandedAfter is { } set ? (set == TimeSpan.Zero ? null : set) : NodeSettings.DefaultArchiveLandedAfter;
            }
        }
    }

    /// <summary>How long an ended job stays in the live state (<see cref="NodeSettings.ForgetEndedAfterKey"/>); the default unless set, null when off.</summary>
    public TimeSpan? ForgetEndedAfter
    {
        get
        {
            lock (_lock)
            {
                return _settings.ForgetEndedAfter is { } set ? (set == TimeSpan.Zero ? null : set) : NodeSettings.DefaultForgetEndedAfter;
            }
        }
    }

    /// <summary>How often the idle-time disk sweep runs (<see cref="NodeSettings.MaintenanceEveryKey"/>); 24 hours unless set, null when off.</summary>
    public TimeSpan? MaintenanceEvery
    {
        get
        {
            lock (_lock)
            {
                return _settings.MaintenanceEvery is { } set ? (set == TimeSpan.Zero ? null : set) : NodeSettings.DefaultMaintenanceEvery;
            }
        }
    }

    /// <summary>Whether a person has set <see cref="NodeSettings.MaintenanceEveryKey"/> (the saved value is not null); until then the first sweep waits for its card (PIL1114).</summary>
    public bool MaintenanceEverySet
    {
        get
        {
            lock (_lock)
            {
                return _settings.MaintenanceEvery is not null;
            }
        }
    }

    /// <summary>How long a session told to save itself for a reboot has to write its file (<see cref="NodeSettings.RebootBoundKey"/>); 5 minutes unless set.</summary>
    public TimeSpan RebootBound
    {
        get
        {
            lock (_lock)
            {
                return _settings.RebootBound ?? NodeSettings.DefaultRebootBound;
            }
        }
    }

    /// <summary>How long the node must be idle before the idle-time disk sweep starts (<see cref="NodeSettings.MaintenanceIdleKey"/>); 15 minutes unless set.</summary>
    public TimeSpan MaintenanceIdle
    {
        get
        {
            lock (_lock)
            {
                return _settings.MaintenanceIdle ?? NodeSettings.DefaultMaintenanceIdle;
            }
        }
    }

    /// <summary>The model a session of <paramref name="role"/> starts on, or null for Claude Code's own default.</summary>
    public string? Model(string role) => _defaults ? Range(role).Default.Model : null;

    /// <summary>
    /// Whether this node can start a session on <paramref name="family"/> (<see cref="Verbs.ModelFamily"/>): a role's range, its default or
    /// its max, or the summary model, is on it (PIL1510). Says what a model's cap holds here; false means no role's range reaches the family.
    /// </summary>
    public bool HoldsOnFamily(string family) =>
        string.Equals(Verbs.ModelFamily(SummaryModel), family, StringComparison.Ordinal)
        || Roles.Any(r => Range(r) is var range
            && (string.Equals(Verbs.ModelFamily(range.Default.Model), family, StringComparison.Ordinal)
                || string.Equals(Verbs.ModelFamily(range.Max.Model), family, StringComparison.Ordinal)));

    /// <summary>The effort a session of <paramref name="role"/> starts at, or null for Claude Code's own default.</summary>
    public string? Effort(string role)
    {
        if (!_defaults)
        {
            return null;
        }
        var range = Range(role);
        if (range.Default.Effort is { } set || role != Watchtower)
        {
            return range.Default.Effort;
        }
        // The watchtower is always started at an effort inside its range: with none named, Claude Code's own effortLevel (the
        // user's settings.json, once xhigh on DE1) would decide it, outside the range (#1654). Medium, clamped to the range's max.
        return ClampEffort(DefaultWatchtowerEffort, range.Max.Effort);
    }

    /// <summary>The effort a watchtower starts at when its range's default names none.</summary>
    public const string DefaultWatchtowerEffort = "medium";

    /// <summary>The lower of <paramref name="effort"/> and <paramref name="max"/> on <see cref="Efforts"/>; <paramref name="effort"/> when there is no max.</summary>
    public static string ClampEffort(string effort, string? max)
    {
        if (max is null)
        {
            return effort;
        }
        var cap = Efforts.ToList().IndexOf(max);
        var at = Efforts.ToList().IndexOf(effort);
        return cap >= 0 && at > cap ? max : effort;
    }

    // The setting as saved.
    private string? Raw(string key)
    {
        lock (_lock)
        {
            return _settings.Roles?.GetValueOrDefault(key);
        }
    }

    /// <summary>How a flight's PR is merged when the merge names no method (<see cref="NodeSettings.MergeMethodKey"/>):
    /// rebase unless the settings say otherwise; a test's commander keeps squash, as it always did.</summary>
    public string MergeMethod
    {
        get
        {
            lock (_lock)
            {
                return _settings.MergeMethod ?? (_defaults ? "rebase" : "squash");
            }
        }
    }

    /// <summary>Which Ring cards toast (<see cref="NodeSettings.ToastsKey"/>): all unless the settings say urgent or off, also when the stored member is null.</summary>
    public string Toasts
    {
        get
        {
            lock (_lock)
            {
                return _settings.Toasts is { } mode && NodeSettings.ToastModes.Contains(mode) ? mode : NodeSettings.ToastModes[0];
            }
        }
    }

    /// <summary>How the next session the node starts reaches pilot's MCP server (<see cref="NodeSettings.McpTransportKey"/>, #1385): http unless the settings say stdio.</summary>
    public string McpTransport
    {
        get
        {
            lock (_lock)
            {
                return _settings.McpTransport is { } transport && NodeSettings.McpTransports.Contains(transport) ? transport : NodeSettings.McpTransports[0];
            }
        }
    }

    /// <summary>Whether a flight goes on by itself once a leg is done (its next leg, or its PR and review): always on a
    /// node; a test's commander does not, as it never did.</summary>
    public bool Advances => _defaults;

    /// <summary>The start limit for a flight of <paramref name="repo"/>: <see cref="NodeSettings.PriorityStartLimit"/> for a priority repo
    /// (<see cref="NodeSettings.PriorityReposKey"/>), whose flights have runway as the window runs out, else <see cref="StartLimit"/>.</summary>
    public double StartLimitFor(string repo)
    {
        lock (_lock)
        {
            return IsPriority(repo)
                ? _settings.PriorityStartLimit ?? 98
                : _settings.StartLimit ?? 90;
        }
    }

    /// <summary>Whether the 5-hour window's pace holds a start (<see cref="NodeSettings.FiveHourPaceKey"/>): <see cref="NodeSettings.FiveHourPaceDefault"/> unless set.</summary>
    public bool FiveHourPace
    {
        get
        {
            lock (_lock)
            {
                return _settings.FiveHourPace ?? NodeSettings.FiveHourPaceDefault;
            }
        }
    }

    /// <summary>Whether <paramref name="repo"/> is a priority repo (<see cref="NodeSettings.PriorityReposKey"/>): its reviews are never lightened below standard.</summary>
    public bool IsPriority(string repo)
    {
        lock (_lock)
        {
            return _settings.PriorityRepos?.Contains(repo, StringComparer.OrdinalIgnoreCase) == true;
        }
    }

    /// <summary>The model a reviewer of <paramref name="depth"/> starts on: the reviewer's default, and for a deep review its max.</summary>
    public string? ReviewerModel(ReviewDepth depth) =>
        !_defaults ? null : depth == ReviewDepth.Deep ? Range(Reviewer).Max.Model : Model(Reviewer);

    /// <summary>Whether a landed flight's branch is deleted (<see cref="NodeSettings.DeleteLandedBranchesKey"/>); on unless the settings say off.</summary>
    public bool DeleteLandedBranches
    {
        get
        {
            lock (_lock)
            {
                return _settings.DeleteLandedBranches ?? true;
            }
        }
    }

    /// <summary>Whether the first review of a large diff runs on the deep model (<see cref="NodeSettings.ReviewDeepFirstKey"/>); on unless the settings say off.</summary>
    public bool ReviewDeepFirst
    {
        get
        {
            lock (_lock)
            {
                return _settings.ReviewDeepFirst ?? true;
            }
        }
    }

    /// <summary>
    /// The model a reviewer starts on in <paramref name="round"/> (1 for the first review of a flight): a re-review runs on the leg
    /// model <paramref name="legModel"/> (the worker's, Sonnet by default), as it only reads what changed; the first review is
    /// <see cref="ReviewerModel"/>, its deep model only when the diff is deep-sized and <see cref="ReviewDeepFirst"/> is on.
    /// </summary>
    public string? ReviewerModelFor(ReviewDepth depth, int round, string? legModel) =>
        round > 1 ? legModel ?? Model(Worker)
        : depth == ReviewDepth.Deep && !ReviewDeepFirst ? Model(Reviewer)
        : ReviewerModel(depth);

    /// <summary>The effort a reviewer of <paramref name="depth"/> starts at: the reviewer's default for standard, a step below it for
    /// light (low when none is set), and for deep the reviewer's max. Never effort max.</summary>
    public string? ReviewerEffort(ReviewDepth depth)
    {
        if (!_defaults)
        {
            return null;
        }
        var range = Range(Reviewer);
        return depth switch
        {
            ReviewDepth.Light => Step(range.Default.Effort, -1, "low"),
            ReviewDepth.Deep => range.Max.Effort,
            _ => range.Default.Effort,
        };
    }

    /// <summary>Whether a leg's fresh worker steps up the ladder by attempt (<see cref="NodeSettings.WorkerLadderKey"/>); on unless set off.</summary>
    public bool WorkerLadder
    {
        get
        {
            lock (_lock)
            {
                return _settings.WorkerLadder ?? true;
            }
        }
    }

    /// <summary>The rank of a model by its alias or a full id containing the name (haiku 0, sonnet 1, opus 2); -1 for any other.</summary>
    public static int ModelRank(string? model) =>
        model is null ? -1
        : model.Contains("opus", StringComparison.OrdinalIgnoreCase) ? 2
        : model.Contains("sonnet", StringComparison.OrdinalIgnoreCase) ? 1
        : model.Contains("haiku", StringComparison.OrdinalIgnoreCase) ? 0
        : -1;

    /// <summary>
    /// The model and effort a leg's fresh worker of <paramref name="attempt"/> (go-arounds + 1) starts on: attempts 1 and 2 on the
    /// leg's own (<paramref name="plannedModel"/>, <paramref name="plannedEffort"/>) or the worker role's default, attempt 3 on the
    /// range's max model at the same effort, attempt 4 and on at xhigh. Never past the worker range's max (model or effort), never to
    /// effort max by a step, and never below what the leg's plan names. A step that lands on the max's model is held to the max's
    /// effort only when the plan names neither model nor effort; a plan that names the model keeps the default's effort (the plan wins). A resumed or nudged session does not come here.
    /// </summary>
    public (string? Model, string? Effort) WorkerFor(string? plannedModel, string? plannedEffort, int attempt)
    {
        var model = plannedModel ?? Model(Worker);
        var effort = plannedEffort ?? Effort(Worker);
        if (!WorkerLadder || attempt < 3)
        {
            return (model, effort);
        }
        var max = Range(Worker).Max;
        if (model is null || (ModelRank(model) >= 0 && ModelRank(max.Model) > ModelRank(model)))
        {
            model = max.Model;
        }
        if (attempt >= 4 && max.Effort is { } cap)
        {
            var efforts = RoleRange.Efforts;
            var target = Math.Min(Array.IndexOf(efforts, "xhigh"), Array.IndexOf(efforts, cap));
            if (effort is null || (Array.IndexOf(efforts, effort) is >= 0 and var at && at < target))
            {
                effort = efforts[target];
            }
        }
        if (plannedEffort is null && plannedModel is null && max.Effort is { } top && effort is not null && ModelRank(model) >= 0 && ModelRank(model) >= ModelRank(max.Model))
        {
            // a step that lands on the max's model never runs above the max's effort, whatever the default's was
            var efforts = RoleRange.Efforts;
            if (Array.IndexOf(efforts, effort) > Array.IndexOf(efforts, top))
            {
                effort = top;
            }
        }
        return (model, effort);
    }

    /// <summary>The rungs of the conflict ladder (PIL846): sonnet, then opus, then opus at xhigh.</summary>
    public const int ConflictRungs = 3;

    /// <summary>
    /// The model and effort of the worker sent to resolve a PR's conflict on <paramref name="rung"/> (1 to <see cref="ConflictRungs"/>):
    /// 1 is Sonnet at the worker role's default effort, 2 Opus at that effort, 3 Opus at xhigh, whatever the leg's plan or go-around
    /// count says. Never past the worker range's max: a rung above it runs on the max and says so in <c>Words</c>. Read from the range
    /// even for a commander that passes no model to other workers, so the ladder is the same wherever it runs.
    /// </summary>
    public (string Model, string? Effort, string Words) ConflictWorkerFor(int rung)
    {
        var range = Range(Worker);
        var wanted = rung switch
        {
            <= 1 => new ModelPair("sonnet", range.Default.Effort),
            2 => new ModelPair("opus", range.Default.Effort),
            _ => new ModelPair("opus", "xhigh"),
        };
        var words = Describe(wanted);
        if (wanted.Order <= range.Max.Order)
        {
            return (wanted.Model, wanted.Effort, words);
        }
        return (range.Max.Model, range.Max.Effort, $"{Describe(range.Max)}, clamped from {words} by the worker range max {range.Max}");
    }

    private static string Describe(ModelPair pair) => pair.Effort is null ? pair.Model : $"{pair.Model} at {pair.Effort}";

    /// <summary>
    /// What the next worker of <paramref name="leg"/> will be, for a card's detail: its attempt is go-arounds + 2, numbered as the round it
    /// orders (go-arounds + 1), with the model and effort it runs on, once it is a second round or later (<c>Next worker (round 3, on Opus at xhigh).</c>);
    /// null before that. The buttons that start it say only what they do (<see cref="Verbs.FreshWorker"/>, #797), never the round or the model.
    /// </summary>
    public string? NextWorkerNote(LegRow leg)
    {
        var (model, effort) = WorkerFor(leg.Model, leg.Effort, leg.GoArounds + 2);
        var note = Verbs.SendBack("Next worker", leg.GoArounds + 1, model, effort);
        return note == "Next worker" ? null : $"{note}.";
    }

    private static string Step(string? effort, int by, string whenUnset) =>
        Array.IndexOf(Efforts.ToArray(), effort) is var at and >= 0 ? Efforts[Math.Clamp(at + by, 0, Efforts.Count - 1)] : whenUnset;

    /// <summary>The share of the account's 5-hour window, in percent, past which the node starts nothing by itself
    /// (<see cref="NodeSettings.StartLimitKey"/>); 90 unless the settings say otherwise.</summary>
    public double StartLimit
    {
        get
        {
            lock (_lock)
            {
                return _settings.StartLimit ?? 90;
            }
        }
    }

    /// <summary>The tracker a bare number means in <paramref name="repo"/> (<see cref="NodeSettings.RepoTrackersKey"/>), in force at once.</summary>
    public TrackerKind TrackerOf(string repo)
    {
        lock (_lock)
        {
            return _settings.TrackerOf(repo);
        }
    }

    /// <summary>Whether the node never merges <paramref name="repo"/>'s PRs by itself (<see cref="NodeSettings.NoAutoMergeReposKey"/>), in force at once.</summary>
    public bool NoAutoMerge(string repo)
    {
        lock (_lock)
        {
            return _settings.NoAutoMergeRepos?.Contains(repo, StringComparer.OrdinalIgnoreCase) == true;
        }
    }

    /// <summary>Whether <paramref name="repo"/>'s flights keep their legs as sub-tasks of the work item (<see cref="NodeSettings.SubTaskReposKey"/>), in force at once.</summary>
    public bool SubTasks(string repo)
    {
        lock (_lock)
        {
            return _settings.SubTaskRepos?.Contains(repo, StringComparer.OrdinalIgnoreCase) == true;
        }
    }

    /// <summary>Whether the node takes no new flight (<see cref="NodeSettings.MaintenanceKey"/>): on while the setting says so, at once.</summary>
    public bool Maintenance
    {
        get
        {
            lock (_lock)
            {
                return _settings.Maintenance ?? false;
            }
        }
    }

    /// <summary>The node's labels (#255), key to value, as set by <c>pilot node label</c>: in force at once, read by the placement code.</summary>
    public IReadOnlyDictionary<string, string> Labels
    {
        get
        {
            lock (_lock)
            {
                return NodeLabels.ReadLabels(_settings.Labels);
            }
        }
    }

    /// <summary>The node's taints (#255), as set by <c>pilot node taint</c>: in force at once, read by the placement code.</summary>
    public IReadOnlyList<NodeLabels.Taint> Taints
    {
        get
        {
            lock (_lock)
            {
                return NodeLabels.ReadTaints(_settings.Taints);
            }
        }
    }

    /// <summary>The Shortcut token the settings hold (<see cref="NodeSettings.ShortcutTokenKey"/>), in force at once; null when none is saved.</summary>
    public string? ShortcutToken
    {
        get
        {
            lock (_lock)
            {
                return _settings.ShortcutToken;
            }
        }
    }

    /// <summary>Whether ready merge queue entries are batched (<see cref="NodeSettings.MergeBatchKey"/>): in force at once, and off unless the person saved it on.</summary>
    public bool MergeBatch
    {
        get
        {
            lock (_lock)
            {
                return _settings.MergeBatch ?? false;
            }
        }
    }

    /// <summary>Whether the autopilot switch is on (<see cref="NodeSettings.AutopilotKey"/>): the watchtower runs with a standing goal. In force at once; off unless the person set it on.</summary>
    public bool Autopilot
    {
        get
        {
            lock (_lock)
            {
                return _settings.Autopilot ?? false;
            }
        }
    }

    /// <summary>Whether the node is willing to take a flight another node routes to it (<see cref="NodeSettings.AcceptFleetFlightsKey"/>); off unless set.</summary>
    public bool AcceptsFleetFlights
    {
        get
        {
            lock (_lock)
            {
                return _settings.AcceptFleetFlights ?? false;
            }
        }
    }

    /// <summary>The share of the account's 7-day window, in percent, past which a start rings once per window
    /// (<see cref="NodeSettings.WeekLimitKey"/>); 90 unless the settings say otherwise. It rings and holds nothing.</summary>
    public double WeekLimit
    {
        get
        {
            lock (_lock)
            {
                return _settings.WeekLimit ?? 90;
            }
        }
    }

    /// <summary>The week-pace margin in points that holds a start of <paramref name="repo"/>; null when the setting is off or the repo is
    /// a priority repo (<see cref="NodeSettings.WeekPaceKey"/>).</summary>
    public double? WeekPaceFor(string repo)
    {
        lock (_lock)
        {
            return IsPriority(repo) ? null : _settings.WeekPace;
        }
    }

    /// <summary>How many go-arounds a leg may have before the node and the watchtower send it round no more (<see cref="NodeSettings.MaxGoAroundsKey"/>); 5 by default.</summary>
    public int MaxGoArounds
    {
        get
        {
            lock (_lock)
            {
                return _settings.MaxGoArounds ?? NodeSettings.DefaultMaxGoArounds;
            }
        }
    }

    /// <summary>Days an unused package version may go unread before the idle-time sweep removes it (<see cref="NodeSettings.PackageAgeDaysKey"/>); 14 by default.</summary>
    public int PackageAgeDays
    {
        get
        {
            lock (_lock)
            {
                return _settings.PackageAgeDays ?? NodeSettings.DefaultPackageAgeDays;
            }
        }
    }

    /// <summary>Days an unreachable git object may sit before the sweep's git gc prunes it (<see cref="NodeSettings.GitPruneDaysKey"/>); 1 by default.</summary>
    public int GitPruneDays
    {
        get
        {
            lock (_lock)
            {
                return _settings.GitPruneDays ?? NodeSettings.DefaultGitPruneDays;
            }
        }
    }

    /// <summary>The window the short-age prune is limited to (<see cref="NodeSettings.MaintenancePruneHoursKey"/>); null is always.</summary>
    public string? MaintenancePruneHours
    {
        get
        {
            lock (_lock)
            {
                return _settings.MaintenancePruneHours;
            }
        }
    }

    /// <summary>Days a job's scratch may sit before the disk sweep deletes it (<see cref="NodeSettings.ScratchDaysKey"/>); 2 by default.</summary>
    public int ScratchDays
    {
        get
        {
            lock (_lock)
            {
                return _settings.ScratchDays ?? NodeSettings.DefaultScratchDays;
            }
        }
    }

    /// <summary>Minutes a designer stays up after its last turn (<see cref="NodeSettings.DesignerKeepKey"/>); 30 by default, 0 ends it at once.</summary>
    public int DesignerKeep
    {
        get
        {
            lock (_lock)
            {
                return _settings.DesignerKeep ?? NodeSettings.DefaultDesignerKeep;
            }
        }
    }

    /// <summary>The staleness bounds (#736), each its default unless the settings say.</summary>
    public Pilot.Node.Flights.StaleBounds Stale
    {
        get
        {
            lock (_lock)
            {
                return new Pilot.Node.Flights.StaleBounds
                {
                    FlightHours = _settings.StaleFlightHours ?? NodeSettings.DefaultStaleFlightHours,
                    PrHours = _settings.StalePrHours ?? NodeSettings.DefaultStalePrHours,
                    RecheckHours = _settings.StaleRecheckHours ?? NodeSettings.DefaultStaleRecheckHours,
                    CardHours = _settings.StaleCardHours ?? NodeSettings.DefaultStaleCardHours,
                    Holds = _settings.StaleHolds ?? NodeSettings.DefaultStaleHolds,
                    UnreachableHours = _settings.StaleUnreachableHours ?? NodeSettings.DefaultStaleUnreachableHours,
                };
            }
        }
    }

    /// <summary>Free gigabytes on the repos' drive below which the disk sweep rings (<see cref="NodeSettings.DiskAlertGbKey"/>); 20 by default.</summary>
    public int DiskAlertGb
    {
        get
        {
            lock (_lock)
            {
                return _settings.DiskAlertGb ?? NodeSettings.DefaultDiskAlertGb;
            }
        }
    }

    /// <summary>Red runs in a row with the same failures that stop a flight's pushes (<see cref="NodeSettings.FlightCiRedRunsKey"/>); 3 by default.</summary>
    public int FlightCiRedRuns
    {
        get
        {
            lock (_lock)
            {
                return _settings.FlightCiRedRuns ?? NodeSettings.DefaultFlightCiRedRuns;
            }
        }
    }

    /// <summary>The CI jobs flights may use at once (<see cref="NodeSettings.FlightCiJobsKey"/>); <see cref="Flights.CiCapacity.DefaultFlightShare"/> unless set.</summary>
    public int FlightCiJobs
    {
        get
        {
            lock (_lock)
            {
                return _settings.FlightCiJobs ?? Flights.CiCapacity.DefaultFlightShare;
            }
        }
    }

    /// <summary>CI grants the watchtower may give one flight per local day on autopilot (<see cref="NodeSettings.AutopilotCiGrantsKey"/>); 1 by default.</summary>
    public int AutopilotCiGrants
    {
        get
        {
            lock (_lock)
            {
                return _settings.AutopilotCiGrants ?? NodeSettings.DefaultAutopilotCiGrants;
            }
        }
    }

    /// <summary>Minutes a flight in the air may show no progress before the watchtower is woken for it on autopilot (<see cref="NodeSettings.AutopilotStallMinutesKey"/>); 60 by default.</summary>
    public int AutopilotStallMinutes
    {
        get
        {
            lock (_lock)
            {
                return _settings.AutopilotStallMinutes ?? NodeSettings.DefaultAutopilotStallMinutes;
            }
        }
    }

    /// <summary>Investigator runs the node may start per local day on autopilot (<see cref="NodeSettings.AutopilotInvestigationsKey"/>); 8 by default.</summary>
    public int AutopilotInvestigations
    {
        get
        {
            lock (_lock)
            {
                return _settings.AutopilotInvestigations ?? NodeSettings.DefaultAutopilotInvestigations;
            }
        }
    }

    /// <summary>The share of the 7-day window, in percent, a leg's rounds may spend before the next one rings (<see cref="NodeSettings.SpendAlertKey"/>); 3 by default.</summary>
    public double SpendAlert
    {
        get
        {
            lock (_lock)
            {
                return _settings.SpendAlert ?? 3;
            }
        }
    }

    /// <summary>The share of its window, in percent, past which an idle live watchtower is compacted (<see cref="NodeSettings.WatchtowerCompactShareKey"/>); 60 by default.</summary>
    public double WatchtowerCompactShare
    {
        get
        {
            lock (_lock)
            {
                return _settings.WatchtowerCompactShare ?? 60;
            }
        }
    }

    /// <summary>The person messages in a watchtower chat after which it is compacted once idle (<see cref="NodeSettings.WatchtowerChatMessagesKey"/>); 40 by default, 0 is off.</summary>
    public int WatchtowerChatMessages
    {
        get
        {
            lock (_lock)
            {
                return _settings.WatchtowerChatMessages ?? 40;
            }
        }
    }

    /// <summary>How long an idle watchtower waits before it is compacted when its context is over <see cref="WatchtowerCompactAbove"/> (<see cref="NodeSettings.WatchtowerCompactIdleKey"/>); 50 minutes by default.</summary>
    public TimeSpan WatchtowerCompactIdle
    {
        get
        {
            lock (_lock)
            {
                return TimeSpan.FromMinutes(_settings.WatchtowerCompactIdle ?? 50);
            }
        }
    }

    /// <summary>The context, in tokens, an idle watchtower must hold to be compacted for being idle (<see cref="NodeSettings.WatchtowerCompactAboveKey"/>); 100k by default.</summary>
    public long WatchtowerCompactAbove
    {
        get
        {
            lock (_lock)
            {
                return (_settings.WatchtowerCompactAbove ?? 100) * 1000L;
            }
        }
    }

    /// <summary>The most reviews and fixers this node runs at once (<see cref="NodeSettings.ReviewLimitKey"/>); 2 unless the settings say otherwise, 0 for no limit (#912).</summary>
    public int ReviewLimit
    {
        get
        {
            lock (_lock)
            {
                return _settings.ReviewLimit ?? 2;
            }
        }
    }

    /// <summary>The most doing lines the node writes in any hour (<see cref="NodeSettings.DoingLinesPerHourKey"/>); 20 unless the settings say otherwise, 0 for none (pilot #1854).</summary>
    public int DoingLinesPerHour
    {
        get
        {
            lock (_lock)
            {
                return _settings.DoingLinesPerHour ?? 20;
            }
        }
    }

    /// <summary>The most Opus sessions the fleet runs at once (<see cref="NodeSettings.OpusCapKey"/>); 3 unless the settings say otherwise, 0 for no cap.</summary>
    public int OpusCap
    {
        get
        {
            lock (_lock)
            {
                return _settings.OpusCap ?? 3;
            }
        }
    }

    /// <summary>Whether only one flight per repo flies at a time (<see cref="NodeSettings.OneFlightPerRepoKey"/>); off unless set.</summary>
    public bool OneFlightPerRepo
    {
        get
        {
            lock (_lock)
            {
                return _settings.OneFlightPerRepo ?? false;
            }
        }
    }
}
