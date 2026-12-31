using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Updates;

namespace Pilot.Node;

/// <summary>
/// The node's settings file, <c>settings.json</c> in its data folder: what the Settings page and <c>set node</c> save,
/// read at every start. The command line (and the environment it stands for) wins over it, so an autostart entry or a
/// test can still pin a value; a key the file leaves out takes the default. A value the file holds that does not read
/// is passed over, never fatal: a node that would not start over a typo in a settings file is worse than one that
/// ignores the typo.
/// </summary>
public sealed record NodeSettings
{
    public const string FileName = "settings.json";

    public const string LanKey = "lan";
    public const string LanPortKey = "lan-port";
    public const string LanLoopbackKey = "lan-loopback";
    public const string MachineKey = "machine";
    public const string RepoRootsKey = "repo-roots";
    public const string UpdatePolicyKey = "update-policy";
    public const string UpdateChannelKey = "update-channel";
    public const string MaxJobsKey = "max-jobs";
    public const string JobMemoryKey = "job-memory";
    public const string HeavyMemoryKey = "heavy-memory";
    public const string JobPriorityKey = "job-priority";
    /// <summary>Whether a job in a plane builds into output under the plane (MSBuild artifacts output), so two planes never share a sibling clone's obj and the sibling lock is skipped for it; off unless set on.</summary>
    public const string JobPlaneOutputKey = "job-plane-output";
    /// <summary>
    /// What <see cref="JobPlaneOutputKey"/> is when the settings file does not say: off (PIL802). A plane builds on the published
    /// packages, so it compiles no sibling and has nothing to share; only a <c>pilot: sibling source</c> flight holds clones.
    /// </summary>
    public const bool JobPlaneOutputDefault = false;
    /// <summary>Whether a job in a plane builds through the content-keyed build cache (Microsoft.MSBuildCache.Local, a trial, PIL860); off unless set on.</summary>
    public const string JobBuildCacheKey = "job-build-cache";
    /// <summary>What <see cref="JobBuildCacheKey"/> is when the settings file does not say: off.</summary>
    public const bool JobBuildCacheDefault = false;
    public const string MergeMethodKey = "merge-method";
    /// <summary>Which Ring cards show a desktop toast (#1356): all (the default), urgent or off.</summary>
    public const string ToastsKey = "toasts";
    /// <summary>How the sessions the node starts reach pilot's MCP server (#1385): <c>stdio</c>, a <c>pilot mcp</c> process each, or <c>http</c>, the node's own loopback endpoint.</summary>
    public const string McpTransportKey = "mcp-transport";
    public const string StartLimitKey = "start-limit";
    public const string PriorityStartLimitKey = "priority-start-limit";
    public const string PriorityReposKey = "priority-repos";
    public const string WeekLimitKey = "week-limit";
    public const string WeekPaceKey = "week-pace";
    /// <summary>Whether the 5-hour window's pace holds a start (<see cref="Pilot.Node.Flights.StartGate.Check"/>): on, a start waits while the window is heading past
    /// the start limit at its recent pace; off, it waits only once the window is spent to the limit.</summary>
    public const string FiveHourPaceKey = "five-hour-pace";
    /// <summary>What <see cref="FiveHourPaceKey"/> is when the settings file does not say: on, as the gate always held on the pace before the setting.</summary>
    public const bool FiveHourPaceDefault = true;
    public const string SpendAlertKey = "spend-alert";
    public const string WatchtowerCompactShareKey = "watchtower-compact-share";
    public const string WatchtowerChatMessagesKey = "watchtower-chat-messages";
    public const string WatchtowerCompactIdleKey = "watchtower-compact-idle";
    public const string WatchtowerCompactAboveKey = "watchtower-compact-above";
    public const string MaintenanceKey = "maintenance";
    public const string AcceptFleetFlightsKey = "accept-fleet-flights";
    /// <summary>Whether the paired devices may connect from another network (#774); off unless the person set it on. What it takes and does is <see cref="Remote.RemoteSettings"/>'s.</summary>
    public const string RemoteConnectionsKey = RemoteKeys.Setting;

    /// <summary>Whether what a remote device asks for is put to the person in the Claude app too: <c>on</c> or <c>off</c>.</summary>
    public const string RemoteInClaudeKey = RemoteKeys.InClaude;
    /// <summary>The autopilot switch (PIL1285): the watchtower runs with a standing goal. The CLI key; the file holds it as <see cref="AutopilotFileMember"/>.</summary>
    public const string AutopilotKey = "autopilot";
    /// <summary>
    /// The member the file stores <see cref="AutopilotKey"/> under. Not "autopilot": before PIL1271 that member was a different switch
    /// (on unless saved off), and a file still holding it must not turn the watchtower's standing goal on after an update.
    /// </summary>
    public const string AutopilotFileMember = "autopilotGoal";
    public const string ReviewDeepFirstKey = "review-deep-first";
    public const string DeleteLandedBranchesKey = "delete-landed-branches";
    public const string UserSkillsKey = "user-skills";
    public const string ShortcutTokenKey = "shortcut-token";
    /// <summary>The key that a sign-in with GitHub needs. It is kept with the user's secrets and never in the file (<see cref="GitHubSignIn.KeepKey"/>), so these settings do not have it.</summary>
    public const string SignInKeyKey = SignInKeys.Setting;
    public const string RepoTrackersKey = "repo-trackers";
    public const string NoAutoMergeReposKey = "no-auto-merge-repos";
    public const string PrWatchIdleKey = "pr-watch-idle";
    /// <summary>How many go-arounds a leg may have, whatever their reasons, before the watchtower and the node send it round no more.</summary>
    public const string MaxGoAroundsKey = "max-go-arounds";
    public const int DefaultMaxGoArounds = 5;
    /// <summary>How many days a job's scratch folder may sit before the disk sweep deletes it, whatever its session did.</summary>
    public const string ScratchDaysKey = "scratch-days";
    public const int DefaultScratchDays = 2;
    /// <summary>Minutes a designer (PIL1159) stays up, idle and warm, after its last turn before the node ends it; its next brief piece resumes it with its context. 0 ends it at once.</summary>
    public const string DesignerKeepKey = "designer-keep";
    public const int DefaultDesignerKeep = 30;
    public const string DiskAlertGbKey = "disk-alert-gb";
    public const int DefaultDiskAlertGb = 20;
    /// <summary>
    /// PIL987: how many finished runs of one workflow in a row, red with the same failures, stop a flight's pushes and ring the owner (2 to 20).
    /// The same flight red for more than <see cref="FlightCiRedHours"/> in a row stops it too.
    /// </summary>
    public const string FlightCiRedRunsKey = "flight-ci-red-runs";
    public const int DefaultFlightCiRedRuns = 3;
    public const int MinFlightCiRedRuns = 2;
    public const int MaxFlightCiRedRuns = 20;
    /// <summary>The share of the fleet's CI job capacity flights may use, in jobs (PIL987); applies only while <see cref="MaxJobsKey"/> is auto.</summary>
    public const string FlightCiJobsKey = "ci-flight-jobs";
    public const int MinFlightCiJobs = 1;
    public const int MaxFlightCiJobs = 20;
    /// <summary>The runner-hour budget setting PIL987 took out: setting it is refused naming <see cref="FlightCiRedRunsKey"/>, and a saved file holding it loads and drops it.</summary>
    public const string RetiredFlightCiBudgetKey = "flight-ci-budget";
    /// <summary>The most CI grants the watchtower may give one flight per local day while autopilot is on; the person is not bound by it.</summary>
    public const string AutopilotCiGrantsKey = "autopilot-ci-grants";
    public const int DefaultAutopilotCiGrants = 1;
    /// <summary>Minutes a flight in the air may show no progress before the watchtower is woken for it while autopilot is on.</summary>
    public const string AutopilotStallMinutesKey = "autopilot-stall-minutes";
    public const int DefaultAutopilotStallMinutes = 60;
    /// <summary>The most investigator runs the node starts per local day while autopilot is on; past it the one ring says the bound is reached.</summary>
    public const string AutopilotInvestigationsKey = "autopilot-investigations";
    public const int DefaultAutopilotInvestigations = 8;
    /// <summary>Hours a flight's PR may stay red before the node stops pushing for it (PIL795).</summary>
    public const int FlightCiRedHours = 3;

    /// <summary>Hours a flight may stay open before the digest and the brief call it stale (#736).</summary>
    public const string StaleFlightHoursKey = "stale-flight-hours";
    public const int DefaultStaleFlightHours = 12;
    /// <summary>Hours a flight's PR may sit open with green CI before it is called stale.</summary>
    public const string StalePrHoursKey = "stale-pr-hours";
    public const int DefaultStalePrHours = 12;
    /// <summary>Hours a leg may sit rechecking its check before it is called stale.</summary>
    public const string StaleRecheckHoursKey = "stale-recheck-hours";
    public const int DefaultStaleRecheckHours = 2;
    /// <summary>Hours a ringing card may stay open before it is called stale.</summary>
    public const string StaleCardHoursKey = "stale-card-hours";
    public const int DefaultStaleCardHours = 2;
    /// <summary>How many times a flight's hold may pass its timeout before it is called stale.</summary>
    public const string StaleHoldsKey = "stale-holds";
    public const int DefaultStaleHolds = 2;
    /// <summary>Hours a flight may be held on a flight of a node that cannot be asked before it is called stale (#753); also how long a peer may fail before it is away and skipped (PIL1312).</summary>
    public const string StaleUnreachableHoursKey = "stale-unreachable-hours";
    public const int DefaultStaleUnreachableHours = 1;

    // Where a bench may run in Azure (#823). A subscription and a resource group both set turn cloud benches on; every other key has a
    // default, and nothing here is secret but the service principal's secret, which is shown as set or not, never as itself.
    /// <summary>The Cloud benches switch (PIL1896): off means every bench runs on this machine whatever Azure values are saved; unset it is on exactly when a subscription and a resource group are saved.</summary>
    public const string BenchCloudKey = "bench-cloud";
    public const string BenchSubscriptionKey = "bench-subscription";
    public const string BenchResourceGroupKey = "bench-resource-group";
    public const string BenchRegionKey = "bench-region";
    public const string BenchVmSizeKey = "bench-vm-size";
    public const string BenchImageKey = "bench-image";
    /// <summary>The most to pay for a spot VM per hour, in USD (<see cref="BenchSpotPrice"/>); the VM is evicted past it.</summary>
    public const string BenchSpotPriceKey = "bench-spot-price";
    /// <summary>The most the node's cloud benches may cost in a calendar month, in USD (<see cref="BenchMonthlyCap"/>).</summary>
    public const string BenchMonthlyCapKey = "bench-monthly-cap";
    public const string BenchAuthKey = "bench-auth";
    public const string BenchSpAppIdKey = "bench-sp-app-id";
    public const string BenchSpTenantKey = "bench-sp-tenant";
    public const string BenchSpSecretKey = "bench-sp-secret";

    /// <summary>Sign in with the machine's own <c>az login</c>: what <see cref="BenchAuthKey"/> means unless set.</summary>
    public const string AuthAzLogin = "az-login";
    /// <summary>Sign in as a service principal, from the app id, tenant and secret settings.</summary>
    public const string AuthServicePrincipal = "service-principal";

    // What a bench-cloud key takes when the file leaves it out, once cloud benches are on. A fixed size, image and region are what make two
    // bench runs compare; the price and the cap are what a runaway cannot pass.
    public const string DefaultBenchRegion = "westeurope";
    public const string DefaultBenchVmSize = "Standard_F8s_v2";
    public const string DefaultBenchImage = "Canonical:ubuntu-24_04-lts:server:latest";
    public const double DefaultBenchSpotPrice = 0.30;
    public const double DefaultBenchMonthlyCap = 50;

    /// <summary>The bench-cloud keys (#823), in the order the Settings page shows them.</summary>
    public static IReadOnlyList<string> BenchKeys { get; } =
        [BenchCloudKey, BenchSubscriptionKey, BenchResourceGroupKey, BenchRegionKey, BenchVmSizeKey, BenchImageKey, BenchSpotPriceKey, BenchMonthlyCapKey, BenchAuthKey, BenchSpAppIdKey, BenchSpTenantKey, BenchSpSecretKey];

    /// <summary>Whether <paramref name="key"/> is a bench-cloud key.</summary>
    public static bool IsBenchKey(string key) => BenchKeys.Contains(key);

    /// <summary>Whether <paramref name="key"/> holds a secret: shown by the settings output as set or not, never as itself.</summary>
    public static bool IsSecret(string key) => key is ShortcutTokenKey or BenchSpSecretKey or SignInKeyKey;

    /// <summary>The five staleness bounds' keys (#736).</summary>
    public static IReadOnlyList<string> StaleKeys { get; } = [StaleFlightHoursKey, StalePrHoursKey, StaleRecheckHoursKey, StaleCardHoursKey, StaleHoldsKey, StaleUnreachableHoursKey];

    /// <summary>The default of a staleness key; 0 for any other key.</summary>
    public static int StaleDefault(string key) => key switch
    {
        StaleFlightHoursKey => DefaultStaleFlightHours,
        StalePrHoursKey => DefaultStalePrHours,
        StaleRecheckHoursKey => DefaultStaleRecheckHours,
        StaleCardHoursKey => DefaultStaleCardHours,
        StaleHoldsKey => DefaultStaleHolds,
        StaleUnreachableHoursKey => DefaultStaleUnreachableHours,
        _ => 0,
    };

    /// <summary>The value saved for a staleness key; null when unset.</summary>
    public int? StaleValue(string key) => key switch
    {
        StaleFlightHoursKey => StaleFlightHours,
        StalePrHoursKey => StalePrHours,
        StaleRecheckHoursKey => StaleRecheckHours,
        StaleCardHoursKey => StaleCardHours,
        StaleHoldsKey => StaleHolds,
        StaleUnreachableHoursKey => StaleUnreachableHours,
        _ => null,
    };

    private NodeSettings WithStale(string key, int? value) => key switch
    {
        StaleFlightHoursKey => this with { StaleFlightHours = value },
        StalePrHoursKey => this with { StalePrHours = value },
        StaleRecheckHoursKey => this with { StaleRecheckHours = value },
        StaleCardHoursKey => this with { StaleCardHours = value },
        StaleUnreachableHoursKey => this with { StaleUnreachableHours = value },
        _ => this with { StaleHolds = value },
    };

    /// <summary>How long the pull request watch waits between reads while no client shows the Pull requests page.</summary>
    public static readonly TimeSpan DefaultPrWatchIdle = TimeSpan.FromMinutes(15);
    /// <summary>How long a peer must have been unheard before a flight it flew may be taken over by this node (#894).</summary>
    public const string AdoptAfterKey = "adopt-after";
    public static readonly TimeSpan DefaultAdoptAfter = TimeSpan.FromHours(1);
    /// <summary>How long a landed flight stays live before the node archives it (PIL1083); <see cref="TimeSpan.Zero"/> saved means off. As long as <see cref="DefaultForgetEndedAfter"/>, since a flight in the state holds its jobs and cards there (#2280).</summary>
    public const string ArchiveLandedAfterKey = "archive-landed-after";
    public static readonly TimeSpan DefaultArchiveLandedAfter = TimeSpan.FromDays(3);
    /// <summary>How long an ended job (and a closed card or PR review) stays in the live state before the node takes it out, keeping it on disk (#2038); <see cref="TimeSpan.Zero"/> saved means off.</summary>
    public const string ForgetEndedAfterKey = "forget-ended-after";
    public static readonly TimeSpan DefaultForgetEndedAfter = TimeSpan.FromDays(3);
    /// <summary>
    /// The longest hold that reads a closed card (#2038): a person's dismissal and an investigator's settling keep a cause from ringing again for <c>NodeState.DismissalHolds</c>, and the disk
    /// sweep opens a card it closed again within its reopen window, both a day. <see cref="ForgetEndedAfterKey"/> cannot be set below it, or a card a hold still needs would be gone.
    /// </summary>
    public static readonly TimeSpan LongestCardHold = TimeSpan.FromDays(1);
    /// <summary>How often the idle-time disk sweep runs (PIL1102; not <see cref="MaintenanceKey"/>, the reboot mode); <see cref="TimeSpan.Zero"/> saved means off.</summary>
    public const string MaintenanceEveryKey = "maintenance-every";
    public static readonly TimeSpan DefaultMaintenanceEvery = TimeSpan.FromHours(24);
    /// <summary>How long the node must be idle before the idle-time disk sweep starts (PIL1102).</summary>
    public const string MaintenanceIdleKey = "maintenance-idle";
    /// <summary>How long a session told to save itself for a reboot (#916) has to write its file before the node writes it and ends the session.</summary>
    public const string RebootBoundKey = "reboot-bound";
    public static readonly TimeSpan DefaultRebootBound = TimeSpan.FromMinutes(5);
    /// <summary>How many days an unused NuGet package version may go unread before the idle-time sweep removes it.</summary>
    public const string PackageAgeDaysKey = "package-age-days";
    public const int DefaultPackageAgeDays = 14;
    /// <summary>How many days an unreachable git object may sit before the sweep's git gc prunes it.</summary>
    public const string GitPruneDaysKey = "git-prune-days";
    public const int DefaultGitPruneDays = 1;
    /// <summary>The local-time window (HH-HH, may wrap midnight) in which the sweep may prune at the short age; null is always.</summary>
    public const string MaintenancePruneHoursKey = "maintenance-prune-hours";
    public static readonly TimeSpan DefaultMaintenanceIdle = TimeSpan.FromMinutes(15);
    public const string OpusCapKey = "opus-cap";

    /// <summary>The most reviews and fixers this node runs at once (#912); a start past it waits for a slot.</summary>
    public const string ReviewLimitKey = "review-limit";

    /// <summary>The most doing lines (a flight's one-line summary by Haiku, pilot #1854) the node writes in any hour (<see cref="DoingLinesPerHour"/>); 0 turns them off.</summary>
    public const string DoingLinesPerHourKey = "doing-lines-per-hour";
    /// <summary>The most jobs of one repo the node runs at once; jobs of other repos fill the other slots (owner, 2026-11-10).</summary>
    public const string JobsPerRepoKey = "jobs-per-repo";
    public const string GuiSlotsKey = "gui-slots";
    public const string OneFlightPerRepoKey = "one-flight-per-repo";
    /// <summary>The repos whose flights keep their legs as sub-tasks of the work item (a GitHub sub-issue, a Shortcut task); off for a repo left out.</summary>
    public const string SubTaskReposKey = "sub-task-repos";
    public const string MergeBatchKey = "merge-batch";
    /// <summary>Whether a leg's fresh worker steps up a model ladder by attempt; on unless set off.</summary>
    public const string WorkerLadderKey = "worker-ladder";
    /// <summary>The model the summary's one <c>claude -p</c> call runs on (#797); kept in the role layers (this node's, the fleet's) as the role ranges are.</summary>
    public const string SummaryModelKey = "summary-model";

    /// <summary>How a flight's PR is merged when the merge names no method: rebase keeps every commit's subject, which a
    /// repo's docs may cite (tianwen's rule); squash makes one commit of them; merge adds a merge commit.</summary>
    public static IReadOnlyList<string> MergeMethods { get; } = ["rebase", "squash", "merge"];

    /// <summary>The values of <see cref="ToastsKey"/>; the first is the default.</summary>
    public static IReadOnlyList<string> ToastModes { get; } = ["all", "urgent", "off"];

    /// <summary>The values of <see cref="McpTransportKey"/>; the first is the default.</summary>
    public static IReadOnlyList<string> McpTransports { get; } = ["http", "stdio"];

    /// <summary>Every key, in the order the Settings page shows them: the node's own, then a range per role.</summary>
    public static IReadOnlyList<string> Keys { get; } =
        [LanKey, MachineKey, RepoRootsKey, UpdateChannelKey, UpdatePolicyKey, MaxJobsKey, JobsPerRepoKey, GuiSlotsKey, JobMemoryKey, HeavyMemoryKey, JobPriorityKey, JobPlaneOutputKey, JobBuildCacheKey, LanPortKey, LanLoopbackKey, RemoteConnectionsKey, RemoteInClaudeKey, StartLimitKey, FiveHourPaceKey, PriorityReposKey, PriorityStartLimitKey, WeekLimitKey, WeekPaceKey, SpendAlertKey, WatchtowerCompactShareKey, WatchtowerChatMessagesKey, WatchtowerCompactIdleKey, WatchtowerCompactAboveKey, MergeMethodKey, ToastsKey, McpTransportKey, MaintenanceKey, AcceptFleetFlightsKey, AutopilotKey, ReviewDeepFirstKey, UserSkillsKey, SignInKeyKey, ShortcutTokenKey, RepoTrackersKey, NoAutoMergeReposKey, OpusCapKey, ReviewLimitKey, DoingLinesPerHourKey, OneFlightPerRepoKey, SubTaskReposKey, MergeBatchKey, PrWatchIdleKey, AdoptAfterKey, ArchiveLandedAfterKey, ForgetEndedAfterKey, MaintenanceEveryKey, MaintenanceIdleKey, RebootBoundKey, PackageAgeDaysKey, GitPruneDaysKey, MaintenancePruneHoursKey, DeleteLandedBranchesKey, MaxGoAroundsKey, ScratchDaysKey, DesignerKeepKey, DiskAlertGbKey, FlightCiRedRunsKey, FlightCiJobsKey, AutopilotCiGrantsKey, AutopilotStallMinutesKey, AutopilotInvestigationsKey, StaleFlightHoursKey, StalePrHoursKey, StaleRecheckHoursKey, StaleCardHoursKey, StaleHoldsKey, StaleUnreachableHoursKey,
         .. BenchKeys, .. RoleModels.Roles.Select(RoleModels.RangeKey), SummaryModelKey, WorkerLadderKey];

    /// <summary>Whether <paramref name="key"/> is a role's range (<see cref="RoleModels"/>).</summary>
    public static bool IsRoleKey(string key) => RoleModels.Roles.Any(r => key == RoleModels.RangeKey(r));

    /// <summary>Whether <paramref name="key"/> is the summary's model (<see cref="SummaryModelKey"/>): one model, not a range.</summary>
    public static bool IsModelKey(string key) => key == SummaryModelKey;

    /// <summary>Whether <paramref name="key"/> has a fleet layer beside this node's own value: a role's range or the summary's model.</summary>
    public static bool IsLayeredKey(string key) => IsRoleKey(key) || IsModelKey(key);

    public bool? Lan { get; init; }

    /// <summary>How many Opus sessions the fleet runs at once (<see cref="OpusCapKey"/>); 0 for no cap, 3 unless set.</summary>
    public int? OpusCap { get; init; }

    /// <summary>How many reviews and fixers this node runs at once (<see cref="ReviewLimitKey"/>); 0 for no limit, 2 unless set.</summary>
    public int? ReviewLimit { get; init; }

    /// <summary>The most doing lines the node writes in any hour (<see cref="DoingLinesPerHourKey"/>); 20 unless set, 0 for none.</summary>
    public int? DoingLinesPerHour { get; init; }

    /// <summary>The most jobs of one repo this node runs at once (<see cref="JobsPerRepoKey"/>); 0 for no limit, 1 unless set.</summary>
    public JobLimit? JobsPerRepo { get; init; }

    /// <summary>What <see cref="JobsPerRepoKey"/> is when the settings file does not say.</summary>
    public const int JobsPerRepoDefault = 1;

    /// <summary>The range of <see cref="JobsPerRepoKey"/>: 0 for no limit up to 16.</summary>
    public const int JobsPerRepoMin = 0, JobsPerRepoMax = 16;

    /// <summary>The range of <see cref="MaxJobsKey"/>.</summary>
    public const int MaxJobsMin = 1, MaxJobsMax = 64;

    /// <summary>A limit as the file holds it: a JSON number for a fixed count, a string (<c>auto</c>, <c>auto:4</c>) for auto, which an older node reads as not set.</summary>
    private static JsonNode? LimitNode(JobLimit? limit, int autoCeiling) =>
        limit is not { } l ? null : l.IsAuto ? JsonValue.Create(l.Text(autoCeiling)) : JsonValue.Create(l.Count);

    /// <summary>The most GUI jobs (<c>pilot run --gui</c>) this node runs at once (<see cref="GuiSlotsKey"/>); 0 turns the lane off, <see cref="GuiSlotsDefault"/> unless set.</summary>
    public int? GuiSlots { get; init; }

    /// <summary>What <see cref="GuiSlotsKey"/> is when the settings file does not say.</summary>
    public const int GuiSlotsDefault = 1;

    /// <summary>Whether only one flight per repo is in the air at a time (<see cref="OneFlightPerRepoKey"/>); off unless set.</summary>
    public bool? OneFlightPerRepo { get; init; }

    /// <summary>Whether the node takes no new flight (<see cref="MaintenanceKey"/>): flights already made carry on, a create-flight is refused.</summary>
    public bool? Maintenance { get; init; }

    /// <summary>Whether the node is willing to take a flight another node of the fleet routes to it (<see cref="AcceptFleetFlightsKey"/>); off unless set.</summary>
    public bool? AcceptFleetFlights { get; init; }

    /// <summary>Whether the paired devices may connect from another network (<see cref="RemoteConnectionsKey"/>); off unless set.</summary>
    public bool? RemoteConnections { get; init; }

    /// <summary>Whether what needs the person's approval is asked in the Claude app too (<see cref="RemoteInClaudeKey"/>); off unless set.</summary>
    public bool? RemoteApproveInClaude { get; init; }

    /// <summary>Whether a repo's ready merge queue entries are merged as one batch (<see cref="MergeBatchKey"/>), its CI run once; off unless set.</summary>
    public bool? MergeBatch { get; init; }

    /// <summary>Whether the watchtower runs with a standing goal (<see cref="AutopilotKey"/>); off unless the person set it on, and only the person may. Stored as <see cref="AutopilotFileMember"/>.</summary>
    public bool? Autopilot { get; init; }

    /// <summary>Whether the first review of a large diff runs on the deep model (<see cref="ReviewDeepFirstKey"/>); on unless the person saved it off. A re-review never does.</summary>
    public bool? ReviewDeepFirst { get; init; }

    /// <summary>Whether the node deletes a landed flight's branch, locally and on origin, when its tip is the merged head (<see cref="DeleteLandedBranchesKey"/>); on unless the person saved it off.</summary>
    public bool? DeleteLandedBranches { get; init; }

    /// <summary>Whether the node installs and keeps current the Claude Code skills it carries (<see cref="UserSkillsKey"/>, <see cref="Node.UserSkills"/>); on unless the person saved it off.</summary>
    public bool? UserSkills { get; init; }

    /// <summary>Whether a leg's fresh worker steps up the model ladder by attempt (<see cref="WorkerLadderKey"/>); on unless set off.</summary>
    public bool? WorkerLadder { get; init; }

    /// <summary>Whether the node's jobs in a plane build into <c>&lt;plane&gt;/artifacts</c> (<see cref="JobPlaneOutputKey"/>); <see cref="JobPlaneOutputDefault"/> unless set.</summary>
    public bool? JobPlaneOutput { get; init; }

    /// <summary>Whether the node's jobs in a plane build through the build cache (<see cref="JobBuildCacheKey"/>); <see cref="JobBuildCacheDefault"/> unless set.</summary>
    public bool? JobBuildCache { get; init; }

    /// <summary>The Shortcut API token (<see cref="ShortcutTokenKey"/>) that reads a story's title; the <c>SHORTCUT_API_TOKEN</c> variable wins over it. Never shown by the settings output beyond set or not.</summary>
    public string? ShortcutToken { get; init; }

    /// <summary>The Cloud benches switch (<see cref="BenchCloudKey"/>) as saved; null when it says nothing, and then <see cref="BenchCloudEffective"/> reads the subscription and the resource group.</summary>
    public bool? BenchCloudOn { get; init; }

    /// <summary>Whether cloud benches are on: the switch when saved, else on exactly when a subscription and a resource group are both saved, so nobody's benches change.</summary>
    public bool BenchCloudEffective => BenchCloudOn ?? (BenchSubscription is { Length: > 0 } && BenchResourceGroup is { Length: > 0 });

    /// <summary>The Azure subscription a cloud bench's VM is made in (<see cref="BenchSubscriptionKey"/>), a GUID; with <see cref="BenchResourceGroup"/> it turns cloud benches on, and left out they are off.</summary>
    public string? BenchSubscription { get; init; }

    /// <summary>The resource group a cloud bench's VM is made in (<see cref="BenchResourceGroupKey"/>); left out, cloud benches are off.</summary>
    public string? BenchResourceGroup { get; init; }

    /// <summary>The Azure region of the VM (<see cref="BenchRegionKey"/>), as <c>az account list-locations</c> names it; <see cref="DefaultBenchRegion"/> unless set.</summary>
    public string? BenchRegion { get; init; }

    /// <summary>The VM size (<see cref="BenchVmSizeKey"/>), an Azure SKU; <see cref="DefaultBenchVmSize"/> unless set. Fixed, so two bench runs compare.</summary>
    public string? BenchVmSize { get; init; }

    /// <summary>The VM's image (<see cref="BenchImageKey"/>), a marketplace URN <c>publisher:offer:sku:version</c>; <see cref="DefaultBenchImage"/> unless set.</summary>
    public string? BenchImage { get; init; }

    /// <summary>The most to pay per VM hour, in USD (<see cref="BenchSpotPriceKey"/>); <see cref="DefaultBenchSpotPrice"/> unless set.</summary>
    public double? BenchSpotPrice { get; init; }

    /// <summary>The most cloud benches may cost in a calendar month, in USD (<see cref="BenchMonthlyCapKey"/>); <see cref="DefaultBenchMonthlyCap"/> unless set.</summary>
    public double? BenchMonthlyCap { get; init; }

    /// <summary>How the node signs in to Azure (<see cref="BenchAuthKey"/>): <see cref="AuthAzLogin"/> (the default) or <see cref="AuthServicePrincipal"/>.</summary>
    public string? BenchAuth { get; init; }

    /// <summary>The service principal's application (client) id (<see cref="BenchSpAppIdKey"/>), used when <see cref="BenchAuth"/> is <see cref="AuthServicePrincipal"/>.</summary>
    public string? BenchSpAppId { get; init; }

    /// <summary>The service principal's tenant (<see cref="BenchSpTenantKey"/>), a GUID or a domain.</summary>
    public string? BenchSpTenant { get; init; }

    /// <summary>The service principal's secret (<see cref="BenchSpSecretKey"/>). It lives in the node's settings file and nowhere else; the settings output shows only that it is set.</summary>
    public string? BenchSpSecret { get; init; }

    /// <summary>
    /// Where a bench may run in Azure as these settings say it, defaults filled in, or why it may not: no subscription or no resource group
    /// (cloud benches are off, every bench stays on the node's machine), or a service principal that is missing a part.
    /// </summary>
    public (BenchCloud? Cloud, string? Why) BenchCloudOrWhy() => BenchCloud.From(this);

    /// <summary><see cref="BenchCloudOrWhy"/> without asking the <see cref="BenchCloudKey"/> switch: for what ends and deletes a VM that is already up, and for pricing the benches already run.</summary>
    public (BenchCloud? Cloud, string? Why) BenchCloudRegardless() => BenchCloud.From(this, respectSwitch: false);

    public int? LanPort { get; init; }

    /// <summary>Listen on the machine's loopback only and announce nothing, for a node reached over SSH; null is off.</summary>
    public bool? LanLoopback { get; init; }

    public string? Machine { get; init; }

    public IReadOnlyList<string>? RepoRoots { get; init; }

    public UpdatePolicy? UpdatePolicy { get; init; }

    public UpdateChannel? UpdateChannel { get; init; }

    public JobLimit? MaxJobs { get; init; }

    /// <summary>The cap on a leg's go-arounds (<see cref="MaxGoAroundsKey"/>); <see cref="DefaultMaxGoArounds"/> unless set.</summary>
    public int? MaxGoArounds { get; init; }

    /// <summary>Days before a job's scratch is swept (<see cref="ScratchDaysKey"/>); <see cref="DefaultScratchDays"/> unless set.</summary>
    public int? ScratchDays { get; init; }

    /// <summary>Minutes a designer stays up after its last turn (<see cref="DesignerKeepKey"/>); <see cref="DefaultDesignerKeep"/> unless set.</summary>
    public int? DesignerKeep { get; init; }

    /// <summary>Free gigabytes on the repos' drive below which the node rings (<see cref="DiskAlertGbKey"/>); <see cref="DefaultDiskAlertGb"/> unless set.</summary>
    public int? DiskAlertGb { get; init; }

    /// <summary>Red runs in a row with the same failures that stop a flight's pushes (<see cref="FlightCiRedRunsKey"/>); <see cref="DefaultFlightCiRedRuns"/> unless set.</summary>
    public int? FlightCiRedRuns { get; init; }

    /// <summary>The jobs of the fleet's CI that flights may use at once (<see cref="FlightCiJobsKey"/>); <c>CiCapacity.DefaultFlightShare</c> unless set.</summary>
    public int? FlightCiJobs { get; init; }

    /// <summary>CI grants the watchtower may give one flight per local day on autopilot (<see cref="AutopilotCiGrantsKey"/>); <see cref="DefaultAutopilotCiGrants"/> unless set.</summary>
    public int? AutopilotCiGrants { get; init; }

    /// <summary>Minutes of no progress after which the watchtower is woken for a flight (<see cref="AutopilotStallMinutesKey"/>); <see cref="DefaultAutopilotStallMinutes"/> unless set.</summary>
    public int? AutopilotStallMinutes { get; init; }

    /// <summary>Investigator runs per local day on autopilot (<see cref="AutopilotInvestigationsKey"/>); <see cref="DefaultAutopilotInvestigations"/> unless set.</summary>
    public int? AutopilotInvestigations { get; init; }

    /// <summary>The staleness bounds (<see cref="StaleKeys"/>); each its default unless set.</summary>
    public int? StaleFlightHours { get; init; }
    public int? StalePrHours { get; init; }
    public int? StaleRecheckHours { get; init; }
    public int? StaleCardHours { get; init; }
    public int? StaleHolds { get; init; }
    public int? StaleUnreachableHours { get; init; }

    public double? JobMemoryGigabytes { get; init; }

    /// <summary>Below this much free memory in GB the node runs one heavy job machine-wide (<see cref="HeavyMemoryKey"/>, #1396); 0 turns it off, <see cref="HeavyMemoryDefault"/> unless set.</summary>
    public double? HeavyMemoryGigabytes { get; init; }

    /// <summary>What <see cref="HeavyMemoryKey"/> is when the settings file does not say, in GB.</summary>
    public const double HeavyMemoryDefault = 4;
    public Pilot.Node.Flights.JobPriority? JobPriority { get; init; }

    public string? MergeMethod { get; init; }

    /// <summary>Which Ring cards toast (<see cref="ToastsKey"/>); all unless set, also when the stored member is null.</summary>
    public string? Toasts { get; init; }

    /// <summary>How the node's sessions reach pilot's MCP server (<see cref="McpTransportKey"/>); http unless set (stdio when the node serves no endpoint).</summary>
    public string? McpTransport { get; init; }

    public double? StartLimit { get; init; }

    /// <summary>Whether the 5-hour window's pace holds a start (<see cref="FiveHourPaceKey"/>); <see cref="FiveHourPaceDefault"/> unless set.</summary>
    public bool? FiveHourPace { get; init; }

    public double? PriorityStartLimit { get; init; }

    /// <summary>The 7-day window's share past which a start rings, once per window, and goes ahead.</summary>
    public double? WeekLimit { get; init; }

    /// <summary>The wait between the pull request watch's reads while no client shows the Pull requests page (<see cref="PrWatchIdleKey"/>); a minute is read while one does.</summary>
    public TimeSpan? PrWatchIdle { get; init; }
    /// <summary>How long a silent peer must be unheard before its flights may be taken over (<see cref="AdoptAfterKey"/>); <see cref="DefaultAdoptAfter"/> unless set.</summary>
    public TimeSpan? AdoptAfter { get; init; }
    /// <summary>How long a landed flight waits before it is archived (<see cref="ArchiveLandedAfterKey"/>); null reads as <see cref="DefaultArchiveLandedAfter"/>, <see cref="TimeSpan.Zero"/> is off.</summary>
    public TimeSpan? ArchiveLandedAfter { get; init; }
    /// <summary>How long an ended job stays in the live state (<see cref="ForgetEndedAfterKey"/>); null reads as <see cref="DefaultForgetEndedAfter"/>, <see cref="TimeSpan.Zero"/> is off.</summary>
    public TimeSpan? ForgetEndedAfter { get; init; }
    /// <summary>How often the idle-time disk sweep runs (<see cref="MaintenanceEveryKey"/>); null reads as <see cref="DefaultMaintenanceEvery"/>, <see cref="TimeSpan.Zero"/> is off.</summary>
    public TimeSpan? MaintenanceEvery { get; init; }
    /// <summary>How long the node is idle before the idle-time disk sweep starts (<see cref="MaintenanceIdleKey"/>); null reads as <see cref="DefaultMaintenanceIdle"/>.</summary>
    public TimeSpan? MaintenanceIdle { get; init; }
    /// <summary>How long a session told to save itself for a reboot has to write its file (<see cref="RebootBoundKey"/>); null reads as <see cref="DefaultRebootBound"/>.</summary>
    public TimeSpan? RebootBound { get; init; }

    /// <summary>Days a package version may sit unread before the idle-time sweep removes it (<see cref="PackageAgeDaysKey"/>); null reads as <see cref="DefaultPackageAgeDays"/>.</summary>
    public int? PackageAgeDays { get; init; }
    /// <summary>Days an unreachable git object may sit before the sweep's git gc prunes it (<see cref="GitPruneDaysKey"/>); null reads as <see cref="DefaultGitPruneDays"/>.</summary>
    public int? GitPruneDays { get; init; }
    /// <summary>The prune window text (<see cref="MaintenancePruneHoursKey"/>); null is no window.</summary>
    public string? MaintenancePruneHours { get; init; }
    /// <summary>The margin, in points, a start tolerates between the 7-day window's used share and its elapsed share; null is off.</summary>
    public double? WeekPace { get; init; }

    /// <summary>The share of the 7-day window, in percent, a leg's rounds may spend before the next round rings; 3 when unset.</summary>
    public double? SpendAlert { get; init; }

    /// <summary>The share of its window, in percent, past which an idle live watchtower is compacted (<see cref="WatchtowerCompactShareKey"/>); 60 when unset.</summary>
    public double? WatchtowerCompactShare { get; init; }

    /// <summary>The person messages in a watchtower chat, since its last compaction, after which it is compacted once idle (<see cref="WatchtowerChatMessagesKey"/>); 40 when unset, 0 is off.</summary>
    public int? WatchtowerChatMessages { get; init; }

    /// <summary>How many minutes an idle watchtower (the brain) sits before it is compacted, when its context is over <see cref="WatchtowerCompactAbove"/> (<see cref="WatchtowerCompactIdleKey"/>); 50 when unset.</summary>
    public int? WatchtowerCompactIdle { get; init; }

    /// <summary>The context, in thousands of tokens, an idle watchtower must hold for the idle compaction to be worth its turn (<see cref="WatchtowerCompactAboveKey"/>); 100 when unset.</summary>
    public int? WatchtowerCompactAbove { get; init; }

    /// <summary>The repos whose flights have runway: they go on past <see cref="StartLimit"/>, up to <see cref="PriorityStartLimit"/>.</summary>
    public IReadOnlyList<string>? PriorityRepos { get; init; }

    /// <summary>Per repo (its folder name), the tracker a bare number means (<see cref="RepoTrackersKey"/>), each entry <c>repo=shortcut</c> or <c>repo=github</c>; a repo left out means GitHub.</summary>
    public IReadOnlyList<string>? RepoTrackers { get; init; }

    /// <summary>The repos (folder names) whose PRs the node never merges by itself (<see cref="NoAutoMergeReposKey"/>): an assistant's merge raises a card, and a passed flight rings.</summary>
    public IReadOnlyList<string>? NoAutoMergeRepos { get; init; }

    /// <summary>The repos (folder names) whose flights write their legs to the work item as sub-tasks (<see cref="SubTaskReposKey"/>); a repo left out writes nothing to its tracker.</summary>
    public IReadOnlyList<string>? SubTaskRepos { get; init; }

    /// <summary>The roles' ranges by key (<c>worker-range</c>: <c>sonnet..opus-xhigh</c>); a key left out takes the role's built-in range.</summary>
    public IReadOnlyDictionary<string, string>? Roles { get; init; }

    /// <summary>The file's object holding the fleet layer of the role ranges: not a setting a person sets by key, but what <c>set node &lt;range&gt; --fleet</c> on any node saved here.</summary>
    public const string FleetRangesField = "fleet-ranges";

    /// <summary>The fleet's role ranges by key, kept apart from this node's own (<see cref="Roles"/>), which win over them.</summary>
    public IReadOnlyDictionary<string, string>? FleetRoles { get; init; }

    /// <summary>The file's member holding the node's labels (#255), as <c>key=value</c> texts: set by <c>pilot node label</c>, not by a settings key.</summary>
    public const string LabelsField = "labels";

    /// <summary>The file's member holding the node's taints (#255), as <c>key[=value]:NoSchedule</c> texts: set by <c>pilot node taint</c>, not by a settings key.</summary>
    public const string TaintsField = "taints";

    /// <summary>The node's labels as <see cref="NodeLabels.Say(IReadOnlyDictionary{string, string})"/> says them; null reads as none (an older file has none).</summary>
    public string[]? Labels { get; init; }

    /// <summary>The node's taints as <see cref="NodeLabels.Say(IReadOnlyList{NodeLabels.Taint})"/> says them; null reads as none.</summary>
    public string[]? Taints { get; init; }

    /// <summary>These settings with the fleet's range for <paramref name="key"/> set to <paramref name="values"/> (none, or <c>default</c>, takes it out), or why not.</summary>
    public static (NodeSettings? Settings, string? Error) WithFleet(NodeSettings settings, string key, IReadOnlyList<string> values)
    {
        if (!IsLayeredKey(key))
        {
            return (null, $"{key} has no fleet value; the fleet holds {string.Join(", ", RoleModels.Roles.Select(RoleModels.RangeKey).Append(SummaryModelKey))}");
        }
        // Checked as an own value is, then the own layer is put back as it was.
        var (checkedRange, error) = With(new NodeSettings(), key, values);
        if (checkedRange is null)
        {
            return (null, error);
        }
        var fleet = new Dictionary<string, string>(settings.FleetRoles ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        if (checkedRange.Roles?.GetValueOrDefault(key) is { } range)
        {
            fleet[key] = range;
        }
        else
        {
            fleet.Remove(key);
        }
        return (settings with { FleetRoles = fleet.Count == 0 ? null : fleet }, null);
    }

    /// <summary>The member the file holds <paramref name="key"/> under: the key itself, but for <see cref="AutopilotKey"/>.</summary>
    private static string FileMember(string key) => key == AutopilotKey ? AutopilotFileMember : key;

    public static string PathIn(string dataFolder) => Path.Combine(dataFolder, FileName);

    /// <summary>The file at <paramref name="file"/>; none, or one that is not a JSON object, is no settings at all.</summary>
    public static NodeSettings Read(string file)
    {
        JsonObject? root;
        try
        {
            root = File.Exists(file)
                ? JsonNode.Parse(File.ReadAllText(file), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            root = null;
        }
        if (root is null)
        {
            return new NodeSettings();
        }
        var settings = new NodeSettings();
        foreach (var key in Keys)
        {
            if (root[FileMember(key)] is { } value && Values(value) is { } values && With(settings, key, values) is { Settings: { } read })
            {
                settings = read;
            }
        }
        if (root[FleetRangesField] is JsonObject fleetRanges)
        {
            foreach (var key in RoleModels.Roles.Select(RoleModels.RangeKey).Append(SummaryModelKey))
            {
                if (fleetRanges[key] is JsonValue v && v.TryGetValue<string>(out var text) && WithFleet(settings, key, [text]) is { Settings: { } withFleet })
                {
                    settings = withFleet;
                }
            }
        }
        settings = settings with { Labels = ReadTexts(root[LabelsField]), Taints = ReadTexts(root[TaintsField]) };
        return Migrated(settings, root);
    }

    private static string[]? ReadTexts(JsonNode? node) =>
        node is JsonArray { Count: > 0 } array ? [.. array.Select(n => n is JsonValue v && v.TryGetValue<string>(out var text) ? text : null).OfType<string>()] : null;

    // A reviewer pinned to Sonnet (reviewer-model) with no reviewer-deep-* keys migrates to sonnet..opus-high: its deep reviews
    // now run on the built-in max, on purpose, as the settlement of the sonnet-versus-opus mismatch.
    // Settings from before ranges (#599) held a model and an effort per role, a worker max and a deep review's own: each role that
    // has any becomes the nearest range, its max raised to its default when that sits above, effort max read as xhigh.
    private static NodeSettings Migrated(NodeSettings settings, JsonObject root)
    {
        string? Old(string key) => root[key] is { } v && Values(v) is [{ } first, ..] ? first.Trim().ToLowerInvariant() : null;
        var roles = new Dictionary<string, string>(settings.Roles ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var role in RoleModels.Roles)
        {
            var key = RoleModels.RangeKey(role);
            if (roles.ContainsKey(key))
            {
                continue;
            }
            var (model, effort) = (Old(role + "-model"), Old(role + "-effort"));
            var (maxModel, maxEffort) = role switch
            {
                RoleModels.Worker => (Old("worker-model-max"), Old("worker-effort-max")),
                RoleModels.Reviewer => (Old("reviewer-deep-model"), Old("reviewer-deep-effort")),
                _ => (null, null),
            };
            if (model is null && effort is null && maxModel is null && maxEffort is null)
            {
                continue;
            }
            var built = RoleModels.BuiltIn(role);
            var def = RoleRange.Nearest(model, effort, built.Default);
            var max = RoleRange.Nearest(maxModel, maxEffort, built.Max);
            if (max.Order < def.Order)
            {
                max = def;
            }
            roles[key] = new RoleRange(def, max).ToString();
        }
        return roles.Count == 0 ? settings : settings with { Roles = roles };
    }

    /// <summary>Writes the file whole, through a temporary file, so a reader never sees half of it.</summary>
    public void Write(string file)
    {
        var root = new JsonObject();
        foreach (var key in Keys)
        {
            if (Get(key) is { } values)
            {
                root[FileMember(key)] = key switch
                {
                    LanKey => JsonValue.Create(Lan),
                    MaintenanceKey => JsonValue.Create(Maintenance),
                    OneFlightPerRepoKey => JsonValue.Create(OneFlightPerRepo),
                    OpusCapKey => JsonValue.Create(OpusCap),
                    ReviewLimitKey => JsonValue.Create(ReviewLimit),
                    DoingLinesPerHourKey => JsonValue.Create(DoingLinesPerHour),
                    JobsPerRepoKey => LimitNode(JobsPerRepo, JobLimit.JobsPerRepoAutoCeiling),
                    GuiSlotsKey => JsonValue.Create(GuiSlots),
                    AcceptFleetFlightsKey => JsonValue.Create(AcceptFleetFlights),
                    RemoteConnectionsKey => JsonValue.Create(RemoteConnections),
                    RemoteInClaudeKey => JsonValue.Create(RemoteApproveInClaude),
                    AutopilotKey => JsonValue.Create(Autopilot),
                    ReviewDeepFirstKey => JsonValue.Create(ReviewDeepFirst),
                    DeleteLandedBranchesKey => JsonValue.Create(DeleteLandedBranches),
                    UserSkillsKey => JsonValue.Create(UserSkills),
                    MergeBatchKey => JsonValue.Create(MergeBatch),
                    WorkerLadderKey => JsonValue.Create(WorkerLadder),
                    JobPlaneOutputKey => JsonValue.Create(JobPlaneOutput),
                    JobBuildCacheKey => JsonValue.Create(JobBuildCache),
                    FiveHourPaceKey => JsonValue.Create(FiveHourPace),
                    BenchCloudKey => JsonValue.Create(BenchCloudOn),
                    LanPortKey => JsonValue.Create(LanPort),
                    LanLoopbackKey => JsonValue.Create(LanLoopback),
                    MaxJobsKey => LimitNode(MaxJobs, JobLimit.MaxJobsAutoCeiling),
                    MaxGoAroundsKey => JsonValue.Create(MaxGoArounds),
                    ScratchDaysKey => JsonValue.Create(ScratchDays),
                    DesignerKeepKey => JsonValue.Create(DesignerKeep),
                    PackageAgeDaysKey => JsonValue.Create(PackageAgeDays),
                    GitPruneDaysKey => JsonValue.Create(GitPruneDays),
                    MaintenancePruneHoursKey => JsonValue.Create(MaintenancePruneHours),
                    DiskAlertGbKey => JsonValue.Create(DiskAlertGb),
                    FlightCiRedRunsKey => JsonValue.Create(FlightCiRedRuns),
                    FlightCiJobsKey => JsonValue.Create(FlightCiJobs),
                    AutopilotCiGrantsKey => JsonValue.Create(AutopilotCiGrants),
                    AutopilotStallMinutesKey => JsonValue.Create(AutopilotStallMinutes),
                    AutopilotInvestigationsKey => JsonValue.Create(AutopilotInvestigations),
                    StaleFlightHoursKey or StalePrHoursKey or StaleRecheckHoursKey or StaleCardHoursKey or StaleHoldsKey or StaleUnreachableHoursKey => JsonValue.Create(StaleValue(key)),
                    JobMemoryKey => JsonValue.Create(JobMemoryGigabytes),
                    HeavyMemoryKey => JsonValue.Create(HeavyMemoryGigabytes),
                    BenchSpotPriceKey => JsonValue.Create(BenchSpotPrice),
                    BenchMonthlyCapKey => JsonValue.Create(BenchMonthlyCap),
                    JobPriorityKey => JobPriority is { } priority ? JsonValue.Create(Pilot.Node.Flights.JobPriorities.Name(priority)) : null,
                    RepoRootsKey or PriorityReposKey or RepoTrackersKey or NoAutoMergeReposKey or SubTaskReposKey => new JsonArray([.. values.Select(v => (JsonNode?)JsonValue.Create(v))]),
                    _ => JsonValue.Create(values[0]),
                };
            }
        }
        if (FleetRoles is { Count: > 0 })
        {
            var fleet = new JsonObject();
            foreach (var (key, range) in FleetRoles.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                fleet[key] = JsonValue.Create(range);
            }
            root[FleetRangesField] = fleet;
        }
        if (Labels is { Length: > 0 })
        {
            root[LabelsField] = new JsonArray([.. Labels.Select(v => (JsonNode?)JsonValue.Create(v))]);
        }
        if (Taints is { Length: > 0 })
        {
            root[TaintsField] = new JsonArray([.. Taints.Select(v => (JsonNode?)JsonValue.Create(v))]);
        }
        Directory.CreateDirectory(PathFolder.Of(Path.GetFullPath(file)));
        var temp = file + ".tmp";
        using (var stream = File.Create(temp))
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            root.WriteTo(writer);
        }
        AtomicFile.Replace(temp, file);
    }

    /// <summary>The value the file holds for <paramref name="key"/>, as <c>set node</c> spells it; null when it holds none.</summary>
    public IReadOnlyList<string>? Get(string key) => key switch
    {
        LanKey => Lan is { } lan ? [lan ? "on" : "off"] : null,
        MaintenanceKey => Maintenance is { } maintenance ? [maintenance ? "on" : "off"] : null,
        OneFlightPerRepoKey => OneFlightPerRepo is { } one ? [one ? "on" : "off"] : null,
        OpusCapKey => OpusCap is { } cap ? [cap.ToString(CultureInfo.InvariantCulture)] : null,
        ReviewLimitKey => ReviewLimit is { } reviews ? [reviews.ToString(CultureInfo.InvariantCulture)] : null,
        DoingLinesPerHourKey => DoingLinesPerHour is { } doingLines ? [doingLines.ToString(CultureInfo.InvariantCulture)] : null,
        JobsPerRepoKey => JobsPerRepo is { } perRepo ? [perRepo.Text(JobLimit.JobsPerRepoAutoCeiling)] : null,
        GuiSlotsKey => GuiSlots is { } guiSlotsSet ? [guiSlotsSet.ToString(CultureInfo.InvariantCulture)] : null,
        AcceptFleetFlightsKey => AcceptFleetFlights is { } accept ? [accept ? "on" : "off"] : null,
        RemoteConnectionsKey => RemoteConnections is { } remotely ? [remotely ? "on" : "off"] : null,
        RemoteInClaudeKey => RemoteApproveInClaude is { } inClaude ? [inClaude ? "on" : "off"] : null,
        AutopilotKey => Autopilot is { } autopilot ? [autopilot ? "on" : "off"] : null,
        ReviewDeepFirstKey => ReviewDeepFirst is { } deepFirst ? [deepFirst ? "on" : "off"] : null,
        DeleteLandedBranchesKey => DeleteLandedBranches is { } deleteBranches ? [deleteBranches ? "on" : "off"] : null,
        UserSkillsKey => UserSkills is { } skills ? [skills ? "on" : "off"] : null,
        MergeBatchKey => MergeBatch is { } batch ? [batch ? "on" : "off"] : null,
        WorkerLadderKey => WorkerLadder is { } ladder ? [ladder ? "on" : "off"] : null,
        JobPlaneOutputKey => JobPlaneOutput is { } planeOutput ? [planeOutput ? "on" : "off"] : null,
        JobBuildCacheKey => JobBuildCache is { } buildCache ? [buildCache ? "on" : "off"] : null,
        LanPortKey => LanPort is { } port ? [port.ToString(CultureInfo.InvariantCulture)] : null,
        LanLoopbackKey => LanLoopback is { } loopback ? [loopback ? "on" : "off"] : null,
        ShortcutTokenKey => ShortcutToken is { } token ? [token] : null,
        BenchCloudKey => BenchCloudOn is { } cloudOn ? [cloudOn ? "on" : "off"] : null,
        BenchSubscriptionKey => BenchSubscription is { } subscription ? [subscription] : null,
        BenchResourceGroupKey => BenchResourceGroup is { } group ? [group] : null,
        BenchRegionKey => BenchRegion is { } region ? [region] : null,
        BenchVmSizeKey => BenchVmSize is { } size ? [size] : null,
        BenchImageKey => BenchImage is { } image ? [image] : null,
        BenchSpotPriceKey => BenchSpotPrice is { } spot ? [spot.ToString(CultureInfo.InvariantCulture)] : null,
        BenchMonthlyCapKey => BenchMonthlyCap is { } monthly ? [monthly.ToString(CultureInfo.InvariantCulture)] : null,
        BenchAuthKey => BenchAuth is { } auth ? [auth] : null,
        BenchSpAppIdKey => BenchSpAppId is { } appId ? [appId] : null,
        BenchSpTenantKey => BenchSpTenant is { } tenant ? [tenant] : null,
        BenchSpSecretKey => BenchSpSecret is { } spSecret ? [spSecret] : null,
        MachineKey => Machine is { } machine ? [machine] : null,
        RepoRootsKey => RepoRoots,
        UpdatePolicyKey => UpdatePolicy is { } policy ? [policy.Name()] : null,
        UpdateChannelKey => UpdateChannel is { } channel ? [channel.Name()] : null,
        MaxJobsKey => MaxJobs is { } jobs ? [jobs.Text(JobLimit.MaxJobsAutoCeiling)] : null,
        MaxGoAroundsKey => MaxGoArounds is { } rounds ? [rounds.ToString(CultureInfo.InvariantCulture)] : null,
        ScratchDaysKey => ScratchDays is { } days ? [days.ToString(CultureInfo.InvariantCulture)] : null,
        DesignerKeepKey => DesignerKeep is { } keep ? [keep.ToString(CultureInfo.InvariantCulture)] : null,
        PackageAgeDaysKey => PackageAgeDays is { } ageDays ? [ageDays.ToString(CultureInfo.InvariantCulture)] : null,
        GitPruneDaysKey => GitPruneDays is { } pruneDays ? [pruneDays.ToString(CultureInfo.InvariantCulture)] : null,
        MaintenancePruneHoursKey => MaintenancePruneHours is { } pruneHours ? [pruneHours] : null,
        DiskAlertGbKey => DiskAlertGb is { } alertGb ? [alertGb.ToString(CultureInfo.InvariantCulture)] : null,
        FlightCiRedRunsKey => FlightCiRedRuns is { } ciBudget ? [ciBudget.ToString(CultureInfo.InvariantCulture)] : null,
        FlightCiJobsKey => FlightCiJobs is { } ciJobs ? [ciJobs.ToString(CultureInfo.InvariantCulture)] : null,
        AutopilotCiGrantsKey => AutopilotCiGrants is { } ciGrants ? [ciGrants.ToString(CultureInfo.InvariantCulture)] : null,
        AutopilotStallMinutesKey => AutopilotStallMinutes is { } stallMinutes ? [stallMinutes.ToString(CultureInfo.InvariantCulture)] : null,
        AutopilotInvestigationsKey => AutopilotInvestigations is { } investigations ? [investigations.ToString(CultureInfo.InvariantCulture)] : null,
        StaleFlightHoursKey or StalePrHoursKey or StaleRecheckHoursKey or StaleCardHoursKey or StaleHoldsKey or StaleUnreachableHoursKey => StaleValue(key) is { } stale ? [stale.ToString(CultureInfo.InvariantCulture)] : null,
        JobPriorityKey => JobPriority is { } priority ? [Pilot.Node.Flights.JobPriorities.Name(priority)] : null,
        JobMemoryKey => JobMemoryGigabytes is { } memory ? [memory.ToString(CultureInfo.InvariantCulture)] : null,
        HeavyMemoryKey => HeavyMemoryGigabytes is { } heavyMemory ? [heavyMemory.ToString(CultureInfo.InvariantCulture)] : null,
        MergeMethodKey => MergeMethod is { } merge ? [merge] : null,
        ToastsKey => Toasts is { } toasts ? [toasts] : null,
        McpTransportKey => McpTransport is { } transport ? [transport] : null,
        StartLimitKey => StartLimit is { } limit ? [limit.ToString(CultureInfo.InvariantCulture)] : null,
        FiveHourPaceKey => FiveHourPace is { } fivePace ? [fivePace ? "on" : "off"] : null,
        PriorityStartLimitKey => PriorityStartLimit is { } high ? [high.ToString(CultureInfo.InvariantCulture)] : null,
        WeekLimitKey => WeekLimit is { } week ? [week.ToString(CultureInfo.InvariantCulture)] : null,
        PrWatchIdleKey => PrWatchIdle is { } idle ? [DurationText(idle)] : null,
        AdoptAfterKey => AdoptAfter is { } adoptAfter ? [DurationText(adoptAfter)] : null,
        MaintenanceEveryKey => MaintenanceEvery is { } every ? [every == TimeSpan.Zero ? "off" : ArchiveDurationText(every)] : null,
        MaintenanceIdleKey => MaintenanceIdle is { } idle ? [DurationText(idle)] : null,
        RebootBoundKey => RebootBound is { } rebootBound ? [DurationText(rebootBound)] : null,
        ArchiveLandedAfterKey => ArchiveLandedAfter is { } archiveAfter ? [archiveAfter == TimeSpan.Zero ? "off" : ArchiveDurationText(archiveAfter)] : null,
        ForgetEndedAfterKey => ForgetEndedAfter is { } forgetAfter ? [forgetAfter == TimeSpan.Zero ? "off" : ArchiveDurationText(forgetAfter)] : null,
        WeekPaceKey => WeekPace is { } pace ? [pace.ToString(CultureInfo.InvariantCulture)] : null,
        SpendAlertKey => SpendAlert is { } alert ? [alert.ToString(CultureInfo.InvariantCulture)] : null,
        WatchtowerCompactShareKey => WatchtowerCompactShare is { } wcs ? [wcs.ToString(CultureInfo.InvariantCulture)] : null,
        WatchtowerChatMessagesKey => WatchtowerChatMessages is { } wcm ? [wcm.ToString(CultureInfo.InvariantCulture)] : null,
        WatchtowerCompactIdleKey => WatchtowerCompactIdle is { } wci ? [wci.ToString(CultureInfo.InvariantCulture)] : null,
        WatchtowerCompactAboveKey => WatchtowerCompactAbove is { } wca ? [wca.ToString(CultureInfo.InvariantCulture)] : null,
        PriorityReposKey => PriorityRepos,
        RepoTrackersKey => RepoTrackers,
        NoAutoMergeReposKey => NoAutoMergeRepos,
        SubTaskReposKey => SubTaskRepos,
        _ when IsLayeredKey(key) && Roles?.GetValueOrDefault(key) is { } role => [role],
        _ => null,
    };

    /// <summary>
    /// These settings with <paramref name="key"/> set to <paramref name="values"/> (none, or <c>default</c>, takes it
    /// out), or why not: an unknown key, or a value it does not take.
    /// </summary>
    public static (NodeSettings? Settings, string? Error) With(NodeSettings settings, string key, IReadOnlyList<string> values)
    {
        var given = values.Select(v => v.Trim()).Where(v => v.Length > 0).ToArray();
        var clear = given.Length == 0 || given is ["default"];
        string? One() => given.Length == 1 ? given[0] : null;
        switch (key)
        {
            case LanKey:
                if (clear)
                {
                    return (settings with { Lan = null }, null);
                }
                return One()?.ToLowerInvariant() switch
                {
                    "on" or "true" or "yes" => (settings with { Lan = true }, null),
                    "off" or "false" or "no" => (settings with { Lan = false }, null),
                    _ => (null, "lan takes on or off"),
                };
            case LanLoopbackKey:
                if (clear)
                {
                    return (settings with { LanLoopback = null }, null);
                }
                return OnOff(One()) is { } lanLoopback
                    ? (settings with { LanLoopback = lanLoopback }, null)
                    : (null, "lan-loopback takes on or off");
            case MaintenanceKey:
                if (clear)
                {
                    return (settings with { Maintenance = null }, null);
                }
                return OnOff(One()) is { } maintenance
                    ? (settings with { Maintenance = maintenance }, null)
                    : (null, "maintenance takes on or off");
            case OneFlightPerRepoKey:
                if (clear)
                {
                    return (settings with { OneFlightPerRepo = null }, null);
                }
                return OnOff(One()) is { } oneFlight
                    ? (settings with { OneFlightPerRepo = oneFlight }, null)
                    : (null, "one-flight-per-repo takes on or off");
            case OpusCapKey:
                if (clear)
                {
                    return (settings with { OpusCap = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var opus) && opus is >= 0 and <= 64
                    ? (settings with { OpusCap = opus }, null)
                    : (null, "opus-cap takes the most Opus sessions the fleet runs at once, 0 to 64 (0 for no cap)");
            case ReviewLimitKey:
                if (clear)
                {
                    return (settings with { ReviewLimit = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var reviewLimit) && reviewLimit is >= 0 and <= 16
                    ? (settings with { ReviewLimit = reviewLimit }, null)
                    : (null, "review-limit takes the most reviews and fixers this node runs at once, 0 to 16 (0 for no limit)");
            case DoingLinesPerHourKey:
                if (clear)
                {
                    return (settings with { DoingLinesPerHour = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var doingLines) && doingLines is >= 0 and <= 120
                    ? (settings with { DoingLinesPerHour = doingLines }, null)
                    : (null, "doing-lines-per-hour takes the most doing lines the node writes in any hour, 0 to 120 (0 turns them off)");
            case GuiSlotsKey:
                if (clear)
                {
                    return (settings with { GuiSlots = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var guiSlots) && guiSlots is >= 0 and <= 4
                    ? (settings with { GuiSlots = guiSlots }, null)
                    : (null, "gui-slots takes the most windowed jobs (pilot run --gui) the node runs at once, 0 to 4 (0 turns the GUI lane off)");
            case JobsPerRepoKey:
                if (clear)
                {
                    return (settings with { JobsPerRepo = null }, null);
                }
                return JobLimit.Parse(One(), JobsPerRepoMin, JobsPerRepoMax, JobLimit.JobsPerRepoAutoCeiling) is { } perRepoJobs
                    ? (settings with { JobsPerRepo = perRepoJobs }, null)
                    : (null, $"jobs-per-repo takes the most jobs of one repo the node runs at once, {JobsPerRepoMin} to {JobsPerRepoMax} (0 for no limit), auto, or auto:<n> for a ceiling of n, 1 to {JobsPerRepoMax}");
            case AcceptFleetFlightsKey:
                if (clear)
                {
                    return (settings with { AcceptFleetFlights = null }, null);
                }
                return OnOff(One()) is { } accept
                    ? (settings with { AcceptFleetFlights = accept }, null)
                    : (null, "accept-fleet-flights takes on or off");
            case RemoteConnectionsKey:
                if (clear)
                {
                    return (settings with { RemoteConnections = null }, null);
                }
                return OnOff(One()) is { } remotely
                    ? (settings with { RemoteConnections = remotely }, null)
                    : (null, $"{RemoteConnectionsKey} takes on or off");
            case RemoteInClaudeKey:
                if (clear)
                {
                    return (settings with { RemoteApproveInClaude = null }, null);
                }
                return OnOff(One()) is { } inClaude
                    ? (settings with { RemoteApproveInClaude = inClaude }, null)
                    : (null, $"{RemoteInClaudeKey} takes on or off");
            case AutopilotKey:
                if (clear)
                {
                    return (settings with { Autopilot = null }, null);
                }
                return OnOff(One()) is { } autopilot
                    ? (settings with { Autopilot = autopilot }, null)
                    : (null, "autopilot takes on or off");
            case ReviewDeepFirstKey:
                if (clear)
                {
                    return (settings with { ReviewDeepFirst = null }, null);
                }
                return OnOff(One()) is { } deepFirst
                    ? (settings with { ReviewDeepFirst = deepFirst }, null)
                    : (null, "review-deep-first takes on or off");
            case DeleteLandedBranchesKey:
                if (clear)
                {
                    return (settings with { DeleteLandedBranches = null }, null);
                }
                return OnOff(One()) is { } deleteBranches
                    ? (settings with { DeleteLandedBranches = deleteBranches }, null)
                    : (null, "delete-landed-branches takes on or off");
            case UserSkillsKey:
                if (clear)
                {
                    return (settings with { UserSkills = null }, null);
                }
                return OnOff(One()) is { } userSkills
                    ? (settings with { UserSkills = userSkills }, null)
                    : (null, "user-skills takes on or off");
            case MergeBatchKey:
                if (clear)
                {
                    return (settings with { MergeBatch = null }, null);
                }
                return OnOff(One()) is { } mergeBatch
                    ? (settings with { MergeBatch = mergeBatch }, null)
                    : (null, "merge-batch takes on or off");
            case WorkerLadderKey:
                if (clear)
                {
                    return (settings with { WorkerLadder = null }, null);
                }
                return OnOff(One()) is { } ladder
                    ? (settings with { WorkerLadder = ladder }, null)
                    : (null, "worker-ladder takes on or off");
            case JobPlaneOutputKey:
                if (clear)
                {
                    return (settings with { JobPlaneOutput = null }, null);
                }
                return OnOff(One()) is { } planeOut
                    ? (settings with { JobPlaneOutput = planeOut }, null)
                    : (null, "job-plane-output takes on or off");
            case FiveHourPaceKey:
                if (clear)
                {
                    return (settings with { FiveHourPace = null }, null);
                }
                return OnOff(One()) is { } fivePaceOn
                    ? (settings with { FiveHourPace = fivePaceOn }, null)
                    : (null, "five-hour-pace takes on or off");
            case JobBuildCacheKey:
                if (clear)
                {
                    return (settings with { JobBuildCache = null }, null);
                }
                return OnOff(One()) is { } cacheOn
                    ? (settings with { JobBuildCache = cacheOn }, null)
                    : (null, "job-build-cache takes on or off");
            case SignInKeyKey:
                return clear || One() is not null
                    ? (settings, null)
                    : (null, "sign-in-key takes the Web API key of pilot's Firebase project, one word");
            case ShortcutTokenKey:
                return clear
                    ? (settings with { ShortcutToken = null }, null)
                    : One() is { } secret ? (settings with { ShortcutToken = secret }, null) : (null, "shortcut-token takes the API token, one word");
            case BenchCloudKey:
                if (clear)
                {
                    return (settings with { BenchCloudOn = null }, null);
                }
                return OnOff(One()) is { } cloudSwitch
                    ? (settings with { BenchCloudOn = cloudSwitch }, null)
                    : (null, "bench-cloud takes on or off (unset, it is on exactly when bench-subscription and bench-resource-group are saved)");
            case BenchSubscriptionKey:
                if (clear)
                {
                    return (settings with { BenchSubscription = null }, null);
                }
                return Guid.TryParseExact(One(), "D", out var subscription)
                    ? (settings with { BenchSubscription = subscription.ToString("D") }, null)
                    : (null, "bench-subscription takes the Azure subscription id, a GUID (az account show --query id)");
            case BenchResourceGroupKey:
                if (clear)
                {
                    return (settings with { BenchResourceGroup = null }, null);
                }
                return IsResourceGroupName(One())
                    ? (settings with { BenchResourceGroup = One() }, null)
                    : (null, "bench-resource-group takes an Azure resource group name: 1 to 90 letters, digits, underscores, hyphens, periods or parentheses, not ending in a period");
            case BenchRegionKey:
                if (clear)
                {
                    return (settings with { BenchRegion = null }, null);
                }
                return One()?.ToLowerInvariant() is { } region && IsRegionName(region)
                    ? (settings with { BenchRegion = region }, null)
                    : (null, "bench-region takes an Azure region as az names it (az account list-locations), such as westeurope or eastus2");
            case BenchVmSizeKey:
                if (clear)
                {
                    return (settings with { BenchVmSize = null }, null);
                }
                return IsVmSize(One())
                    ? (settings with { BenchVmSize = One() }, null)
                    : (null, "bench-vm-size takes an Azure VM size (a SKU), such as Standard_F8s_v2");
            case BenchImageKey:
                if (clear)
                {
                    return (settings with { BenchImage = null }, null);
                }
                return IsImageUrn(One())
                    ? (settings with { BenchImage = One() }, null)
                    : (null, "bench-image takes a marketplace image URN, publisher:offer:sku:version, as in Canonical:ubuntu-24_04-lts:server:latest");
            case BenchSpotPriceKey:
                if (clear)
                {
                    return (settings with { BenchSpotPrice = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var spotPrice) && spotPrice is > 0 and <= 1000
                    ? (settings with { BenchSpotPrice = spotPrice }, null)
                    : (null, "bench-spot-price takes the most to pay per VM hour in USD, above 0 and up to 1000, as in 0.30");
            case BenchMonthlyCapKey:
                if (clear)
                {
                    return (settings with { BenchMonthlyCap = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var monthlyCap) && monthlyCap is > 0 and <= 1_000_000
                    ? (settings with { BenchMonthlyCap = monthlyCap }, null)
                    : (null, "bench-monthly-cap takes the most cloud benches may cost in a month in USD, above 0, as in 50");
            case BenchAuthKey:
                if (clear)
                {
                    return (settings with { BenchAuth = null }, null);
                }
                return One()?.ToLowerInvariant() is (AuthAzLogin or AuthServicePrincipal) and { } auth
                    ? (settings with { BenchAuth = auth }, null)
                    : (null, $"bench-auth takes {AuthAzLogin} (the machine's az login) or {AuthServicePrincipal} (bench-sp-app-id, bench-sp-tenant and bench-sp-secret)");
            case BenchSpAppIdKey:
                if (clear)
                {
                    return (settings with { BenchSpAppId = null }, null);
                }
                return Guid.TryParseExact(One(), "D", out var appId)
                    ? (settings with { BenchSpAppId = appId.ToString("D") }, null)
                    : (null, "bench-sp-app-id takes the service principal's application (client) id, a GUID");
            case BenchSpTenantKey:
                if (clear)
                {
                    return (settings with { BenchSpTenant = null }, null);
                }
                return Guid.TryParseExact(One(), "D", out var tenantId)
                    ? (settings with { BenchSpTenant = tenantId.ToString("D") }, null)
                    : One() is { } domain && IsDomainName(domain) ? (settings with { BenchSpTenant = domain.ToLowerInvariant() }, null)
                    : (null, "bench-sp-tenant takes the tenant id (a GUID) or its domain, as in contoso.onmicrosoft.com");
            case BenchSpSecretKey:
                return clear
                    ? (settings with { BenchSpSecret = null }, null)
                    : One() is { } spSecret ? (settings with { BenchSpSecret = spSecret }, null) : (null, "bench-sp-secret takes the service principal's secret, one word");
            case LanPortKey:
                if (clear)
                {
                    return (settings with { LanPort = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and < 65536
                    ? (settings with { LanPort = port }, null)
                    : (null, "lan-port takes a TCP port, 1 to 65535");
            case MachineKey:
                if (clear)
                {
                    return (settings with { Machine = null }, null);
                }
                return MachinePrefixes.Normalise(One()) is { } prefix
                    ? (settings with { Machine = prefix }, null)
                    : (null, $"machine takes {MachinePrefixes.Form}");
            case RepoRootsKey:
                if (clear)
                {
                    return (settings with { RepoRoots = null }, null);
                }
                var roots = given.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                return roots.FirstOrDefault(r => !Directory.Exists(r)) is { } missing
                    ? (null, $"{missing} is not a folder on this machine")
                    : (settings with { RepoRoots = roots }, null);
            case UpdatePolicyKey:
                if (clear)
                {
                    return (settings with { UpdatePolicy = null }, null);
                }
                return UpdatePolicies.Parse(One()) is { } policy
                    ? (settings with { UpdatePolicy = policy }, null)
                    : (null, $"update-policy takes {string.Join(", ", UpdatePolicies.Names)}");
            case UpdateChannelKey:
                if (clear)
                {
                    return (settings with { UpdateChannel = null }, null);
                }
                return UpdateChannels.Parse(One()) is { } channel
                    ? (settings with { UpdateChannel = channel }, null)
                    : (null, $"update-channel takes {string.Join(" or ", UpdateChannels.Names)}");
            case MaxJobsKey:
                if (clear)
                {
                    return (settings with { MaxJobs = null }, null);
                }
                return JobLimit.Parse(One(), MaxJobsMin, MaxJobsMax, JobLimit.MaxJobsAutoCeiling) is { } jobs
                    ? (settings with { MaxJobs = jobs }, null)
                    : (null, $"max-jobs takes a number, {MaxJobsMin} to {MaxJobsMax}, auto, or auto:<n> for a ceiling of n, 1 to {MaxJobsMax}");
            case MaxGoAroundsKey:
                if (clear)
                {
                    return (settings with { MaxGoArounds = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var goArounds) && goArounds is >= 1 and <= 50
                    ? (settings with { MaxGoArounds = goArounds }, null)
                    : (null, "max-go-arounds takes a number, 1 to 50");
            case PackageAgeDaysKey:
                if (clear)
                {
                    return (settings with { PackageAgeDays = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var packageAge) && packageAge is >= 1 and <= 365
                    ? (settings with { PackageAgeDays = packageAge }, null)
                    : (null, "package-age-days takes a number, 1 to 365");
            case GitPruneDaysKey:
                if (clear)
                {
                    return (settings with { GitPruneDays = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var gitPrune) && gitPrune is >= 1 and <= 365
                    ? (settings with { GitPruneDays = gitPrune }, null)
                    : (null, "git-prune-days takes a number, 1 to 365");
            case MaintenancePruneHoursKey:
                if (clear || One() is "off" or "none" or "always")
                {
                    return (settings with { MaintenancePruneHours = null }, null);
                }
                return One() is { } hoursText && PruneWindow.TryParse(hoursText, out var window)
                    ? (settings with { MaintenancePruneHours = window.ToString() }, null)
                    : (null, "maintenance-prune-hours takes a window like 22-06 or 22:30-06:00 (local time, may wrap midnight), or off");
            case ScratchDaysKey:
                if (clear)
                {
                    return (settings with { ScratchDays = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var scratchDays) && scratchDays is >= 1 and <= 365
                    ? (settings with { ScratchDays = scratchDays }, null)
                    : (null, "scratch-days takes a number, 1 to 365");
            case DesignerKeepKey:
                if (clear)
                {
                    return (settings with { DesignerKeep = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var designerKeep) && designerKeep is >= 0 and <= 1440
                    ? (settings with { DesignerKeep = designerKeep }, null)
                    : (null, "designer-keep takes the minutes a designer stays up after its last turn before the node ends it, 0 to 1440 (0 ends it at once)");
            case StaleFlightHoursKey:
            case StalePrHoursKey:
            case StaleRecheckHoursKey:
            case StaleCardHoursKey:
            case StaleHoldsKey:
            case StaleUnreachableHoursKey:
                if (clear)
                {
                    return (settings.WithStale(key, null), null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var staleBound) && staleBound is >= 1 and <= 1000
                    ? (settings.WithStale(key, staleBound), null)
                    : (null, $"{key} takes a number, 1 to 1000");
            case DiskAlertGbKey:
                if (clear)
                {
                    return (settings with { DiskAlertGb = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var diskAlertGb) && diskAlertGb is >= 1 and <= 10000
                    ? (settings with { DiskAlertGb = diskAlertGb }, null)
                    : (null, "disk-alert-gb takes a number, 1 to 10000");
            case RetiredFlightCiBudgetKey:
                return (null, $"{RetiredFlightCiBudgetKey} is gone: the node no longer stops a flight for the runner-hours its CI spent; set {FlightCiRedRunsKey} (how many red runs in a row with the same failures stop it, {MinFlightCiRedRuns} to {MaxFlightCiRedRuns}) instead");
            case FlightCiRedRunsKey:
                if (clear)
                {
                    return (settings with { FlightCiRedRuns = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var ciRedRuns) && ciRedRuns is >= MinFlightCiRedRuns and <= MaxFlightCiRedRuns
                    ? (settings with { FlightCiRedRuns = ciRedRuns }, null)
                    : (null, $"{FlightCiRedRunsKey} takes a number of runs, {MinFlightCiRedRuns} to {MaxFlightCiRedRuns}");
            case FlightCiJobsKey:
                if (clear)
                {
                    return (settings with { FlightCiJobs = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var ciJobs) && ciJobs is >= MinFlightCiJobs and <= MaxFlightCiJobs
                    ? (settings with { FlightCiJobs = ciJobs }, null)
                    : (null, $"{FlightCiJobsKey} takes a number of CI jobs, {MinFlightCiJobs} to {MaxFlightCiJobs}");
            case AutopilotCiGrantsKey:
                if (clear)
                {
                    return (settings with { AutopilotCiGrants = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var ciGrants) && ciGrants is >= 0 and <= 20
                    ? (settings with { AutopilotCiGrants = ciGrants }, null)
                    : (null, "autopilot-ci-grants takes a number, 0 to 20");
            case AutopilotStallMinutesKey:
                if (clear)
                {
                    return (settings with { AutopilotStallMinutes = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var stallMinutes) && stallMinutes is >= 5 and <= 1440
                    ? (settings with { AutopilotStallMinutes = stallMinutes }, null)
                    : (null, "autopilot-stall-minutes takes a number of minutes, 5 to 1440");
            case AutopilotInvestigationsKey:
                if (clear)
                {
                    return (settings with { AutopilotInvestigations = null }, null);
                }
                return int.TryParse(One(), NumberStyles.None, CultureInfo.InvariantCulture, out var investigations) && investigations is >= 0 and <= 100
                    ? (settings with { AutopilotInvestigations = investigations }, null)
                    : (null, "autopilot-investigations takes a number, 0 to 100");
            case JobPriorityKey:
                if (clear)
                {
                    return (settings with { JobPriority = null }, null);
                }
                return Pilot.Node.Flights.JobPriorities.Parse(One()) is { } jobPriority
                    ? (settings with { JobPriority = jobPriority }, null)
                    : (null, $"job-priority takes {string.Join(", ", Pilot.Node.Flights.JobPriorities.Names)}");
            case JobMemoryKey:
                if (clear)
                {
                    return (settings with { JobMemoryGigabytes = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var memory) && memory is >= 0 and <= 1024
                    ? (settings with { JobMemoryGigabytes = memory }, null)
                    : (null, "job-memory takes the least free memory in GB a second job waits for (a floor under its measured need), 0 for the measured need alone");
            case HeavyMemoryKey:
                if (clear)
                {
                    return (settings with { HeavyMemoryGigabytes = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var heavyMemory) && heavyMemory is >= 0 and <= 1024
                    ? (settings with { HeavyMemoryGigabytes = heavyMemory }, null)
                    : (null, "heavy-memory takes the free memory in GB below which one heavy job (a test run or a solution build) runs on the whole machine, 0 to turn it off");
            case PriorityStartLimitKey:
                if (clear)
                {
                    return (settings with { PriorityStartLimit = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var high) && high is > 0 and <= 100
                    ? (settings with { PriorityStartLimit = high }, null)
                    : (null, "priority-start-limit takes the 5-hour window's share in percent, above 0 and up to 100");
            case WeekLimitKey:
                if (clear)
                {
                    return (settings with { WeekLimit = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var weekly) && weekly is > 0 and <= 100
                    ? (settings with { WeekLimit = weekly }, null)
                    : (null, "week-limit takes the 7-day window's share in percent, above 0 and up to 100");
            case PrWatchIdleKey:
                if (clear)
                {
                    return (settings with { PrWatchIdle = null }, null);
                }
                return ParseDuration(One()) is { } idle && idle >= TimeSpan.FromMinutes(1) && idle <= TimeSpan.FromHours(24)
                    ? (settings with { PrWatchIdle = idle }, null)
                    : (null, "pr-watch-idle takes how long to wait between reads while no one looks at the Pull requests page, 1 minute to 24 hours, as 15m or 1h (a bare number is minutes)");
            case AdoptAfterKey:
                if (clear)
                {
                    return (settings with { AdoptAfter = null }, null);
                }
                return ParseDuration(One()) is { } adopt && adopt >= TimeSpan.FromMinutes(1) && adopt <= TimeSpan.FromDays(7)
                    ? (settings with { AdoptAfter = adopt }, null)
                    : (null, "adopt-after takes how long a peer node must be unheard before this node may take over its flights, 1 minute to 7 days, as 30m or 1h (a bare number is minutes)");
            case MaintenanceEveryKey:
                if (clear)
                {
                    return (settings with { MaintenanceEvery = null }, null);
                }
                if (One() is "off" or "none" or "never")
                {
                    return (settings with { MaintenanceEvery = TimeSpan.Zero }, null);
                }
                return ParseDuration(One(), days: true) is { } every && every >= TimeSpan.FromHours(1) && every <= TimeSpan.FromDays(365)
                    ? (settings with { MaintenanceEvery = every }, null)
                    : (null, "maintenance-every takes how often the idle-time disk sweep runs, 1 hour to 365 days, as 12h or 1d (a bare number is minutes), or off to never run it (this is not the reboot maintenance mode)");
            case MaintenanceIdleKey:
                if (clear)
                {
                    return (settings with { MaintenanceIdle = null }, null);
                }
                return ParseDuration(One()) is { } idleFor && idleFor >= TimeSpan.FromMinutes(1) && idleFor <= TimeSpan.FromDays(1)
                    ? (settings with { MaintenanceIdle = idleFor }, null)
                    : (null, "maintenance-idle takes how long the node must be idle before the idle-time disk sweep starts, 1 minute to 1 day, as 15m or 1h (a bare number is minutes)");
            case RebootBoundKey:
                if (clear)
                {
                    return (settings with { RebootBound = null }, null);
                }
                return ParseDuration(One()) is { } bound && bound >= TimeSpan.FromMinutes(1) && bound <= TimeSpan.FromHours(1)
                    ? (settings with { RebootBound = bound }, null)
                    : (null, "reboot-bound takes how long a session told to save itself for a reboot has to write its file before the node writes it, 1 minute to 1 hour, as 5m or 10m (a bare number is minutes)");
            case ArchiveLandedAfterKey:
                if (clear)
                {
                    return (settings with { ArchiveLandedAfter = null }, null);
                }
                if (One() is "off" or "none" or "never")
                {
                    return (settings with { ArchiveLandedAfter = TimeSpan.Zero }, null);
                }
                return ParseDuration(One(), days: true) is { } archive && archive >= TimeSpan.FromHours(1) && archive <= TimeSpan.FromDays(365)
                    ? (settings with { ArchiveLandedAfter = archive }, null)
                    : (null, "archive-landed-after takes how long a landed flight stays live before it is archived, 1 hour to 365 days, as 12h or 7d (a bare number is minutes), or off to keep them");
            case ForgetEndedAfterKey:
                if (clear)
                {
                    return (settings with { ForgetEndedAfter = null }, null);
                }
                if (One() is "off" or "none" or "never")
                {
                    return (settings with { ForgetEndedAfter = TimeSpan.Zero }, null);
                }
                return ParseDuration(One(), days: true) is { } forget && forget >= LongestCardHold && forget <= TimeSpan.FromDays(365)
                    ? (settings with { ForgetEndedAfter = forget }, null)
                    : (null, "forget-ended-after takes how long an ended job or a closed card stays in the live state before the node takes it out (it stays on disk), 1 day to 365 days (a day is how long a dismissal holds a card from ringing again, and the longest of the holds on a closed card, so a shorter time is refused), as 24h or 3d, or off to keep them");
            case WeekPaceKey:
            {
                var raw = clear ? "off" : One();
                if (raw is "off" or "none")
                {
                    return (settings with { WeekPace = null }, null);
                }
                if (raw == "on")
                {
                    return (settings with { WeekPace = 10 }, null);
                }
                return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var margin) && margin is >= 0 and <= 100
                    ? (settings with { WeekPace = margin }, null)
                    : (null, "week-pace takes off, on (a margin of 10 points) or a margin in points, 0 to 100");
            }
            case SpendAlertKey:
                if (clear)
                {
                    return (settings with { SpendAlert = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var share) && share is > 0 and <= 100
                    ? (settings with { SpendAlert = share }, null)
                    : (null, "spend-alert takes the 7-day window's share in percent, above 0 and up to 100");
            case WatchtowerCompactShareKey:
                if (clear)
                {
                    return (settings with { WatchtowerCompactShare = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var compactShare) && compactShare is > 0 and <= 100
                    ? (settings with { WatchtowerCompactShare = compactShare }, null)
                    : (null, "watchtower-compact-share takes the share of its window in percent, above 0 and up to 100");
            case WatchtowerChatMessagesKey:
                if (clear)
                {
                    return (settings with { WatchtowerChatMessages = null }, null);
                }
                return int.TryParse(One(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var chatMessages) && chatMessages >= 0
                    ? (settings with { WatchtowerChatMessages = chatMessages }, null)
                    : (null, "watchtower-chat-messages takes a count of person messages, 0 or more (0 is off)");
            case WatchtowerCompactIdleKey:
                if (clear)
                {
                    return (settings with { WatchtowerCompactIdle = null }, null);
                }
                return int.TryParse(One(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var compactIdle) && compactIdle > 0
                    ? (settings with { WatchtowerCompactIdle = compactIdle }, null)
                    : (null, "watchtower-compact-idle takes the minutes an idle watchtower waits before it is compacted, 1 or more");
            case WatchtowerCompactAboveKey:
                if (clear)
                {
                    return (settings with { WatchtowerCompactAbove = null }, null);
                }
                return int.TryParse(One(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var compactAbove) && compactAbove >= 0
                    ? (settings with { WatchtowerCompactAbove = compactAbove }, null)
                    : (null, "watchtower-compact-above takes the context in thousands of tokens an idle watchtower must hold to be compacted, 0 or more");
            case PriorityReposKey:
            {
                if (clear)
                {
                    return (settings with { PriorityRepos = null }, null);
                }
                var (priority, priorityError) = RepoNames(given);
                return priority is null ? (null, priorityError) : (settings with { PriorityRepos = priority }, null);
            }
            case NoAutoMergeReposKey:
            {
                if (clear)
                {
                    return (settings with { NoAutoMergeRepos = null }, null);
                }
                var (noMerge, noMergeError) = RepoNames(given);
                return noMerge is null ? (null, noMergeError) : (settings with { NoAutoMergeRepos = noMerge }, null);
            }
            case SubTaskReposKey:
            {
                if (clear)
                {
                    return (settings with { SubTaskRepos = null }, null);
                }
                var (subTask, subTaskError) = RepoNames(given);
                return subTask is null ? (null, subTaskError) : (settings with { SubTaskRepos = subTask }, null);
            }
            case RepoTrackersKey:
            {
                if (clear)
                {
                    return (settings with { RepoTrackers = null }, null);
                }
                var entries = new List<string>();
                foreach (var entry in given)
                {
                    // The last '=' splits, as a folder given by path may hold one.
                    var at = entry.LastIndexOf('=');
                    var tracker = at > 0 ? entry[(at + 1)..].Trim().ToLowerInvariant() : "";
                    if (at <= 0 || entry[..at].Trim().Length == 0 || tracker is not ("github" or "shortcut"))
                    {
                        return (null, "repo-trackers takes repo=tracker entries, as in bullclip-backend=shortcut (github or shortcut)");
                    }
                    var (repo, folderError) = RepoName(entry[..at].Trim());
                    if (repo is null)
                    {
                        return (null, folderError);
                    }
                    entries.RemoveAll(e => e.StartsWith(repo + "=", StringComparison.OrdinalIgnoreCase));
                    entries.Add($"{repo}={tracker}");
                }
                return (settings with { RepoTrackers = entries }, null);
            }
            case StartLimitKey:
                if (clear)
                {
                    return (settings with { StartLimit = null }, null);
                }
                return double.TryParse(One(), NumberStyles.Float, CultureInfo.InvariantCulture, out var limit) && limit is > 0 and <= 100
                    ? (settings with { StartLimit = limit }, null)
                    : (null, "start-limit takes the 5-hour window's share in percent, above 0 and up to 100");
            case MergeMethodKey:
                if (clear)
                {
                    return (settings with { MergeMethod = null }, null);
                }
                return One()?.ToLowerInvariant() is { } merge && MergeMethods.Contains(merge)
                    ? (settings with { MergeMethod = merge }, null)
                    : (null, $"merge-method takes {string.Join(", ", MergeMethods)}");
            case ToastsKey:
                if (clear)
                {
                    return (settings with { Toasts = null }, null);
                }
                return One()?.ToLowerInvariant() is { } toasts && ToastModes.Contains(toasts)
                    ? (settings with { Toasts = toasts }, null)
                    : (null, $"toasts takes {string.Join(", ", ToastModes)}");
            case McpTransportKey:
                if (clear)
                {
                    return (settings with { McpTransport = null }, null);
                }
                return One()?.ToLowerInvariant() is { } transport && McpTransports.Contains(transport)
                    ? (settings with { McpTransport = transport }, null)
                    : (null, $"mcp-transport takes {string.Join(", ", McpTransports)}");
            case SummaryModelKey:
            {
                var roles = new Dictionary<string, string>(settings.Roles ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                if (clear)
                {
                    roles.Remove(key);
                    return (settings with { Roles = roles.Count == 0 ? null : roles }, null);
                }
                if (One()?.ToLowerInvariant() is not { } model || !RoleModels.IsModelName(model))
                {
                    return (null, "summary-model takes a model: sonnet, opus or haiku, or a full model id such as claude-sonnet-5-5");
                }
                roles[key] = model;
                return (settings with { Roles = roles }, null);
            }
            case var role when IsRoleKey(role):
            {
                var roles = new Dictionary<string, string>(settings.Roles ?? new Dictionary<string, string>(), StringComparer.Ordinal);
                if (clear)
                {
                    roles.Remove(role);
                    return (settings with { Roles = roles.Count == 0 ? null : roles }, null);
                }
                if (!RoleRange.TryParse(given, out var range, out var why))
                {
                    return (null, $"{role} {why}");
                }
                roles[role] = range.ToString();
                return (settings with { Roles = roles }, null);
            }
            default:
                return (null, $"there is no setting {key}; there are {string.Join(", ", Keys)}");
        }
    }

    // An Azure resource group's name: 1 to 90 of letters, digits, underscores, hyphens, periods and parentheses, never ending in a period.
    private static bool IsResourceGroupName(string? text) =>
        text is { Length: >= 1 and <= 90 } && text[^1] != '.' && text.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or '(' or ')');

    // A region as az names it (az account list-locations): lower-case letters and digits, as westeurope, eastus2, uksouth.
    private static bool IsRegionName(string text) =>
        text is { Length: >= 3 and <= 30 } && char.IsAsciiLetterLower(text[0]) && text.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c));

    // An Azure VM size (a SKU): Standard_ and then one or more parts of letters and digits, as Standard_F8s_v2 or Standard_NC6s_v3. The
    // first part after the prefix starts with a letter (the family).
    private static bool IsVmSize(string? text)
    {
        if (text is null || !text.StartsWith("Standard_", StringComparison.Ordinal))
        {
            return false;
        }
        var parts = text["Standard_".Length..].Split('_');
        return parts.Length > 0 && char.IsAsciiLetter(parts[0].FirstOrDefault()) && parts.All(p => p.Length > 0 && p.All(char.IsAsciiLetterOrDigit));
    }

    // A marketplace image URN: publisher:offer:sku:version, four non-empty parts of letters, digits, dots, hyphens and underscores.
    private static bool IsImageUrn(string? text) =>
        text?.Split(':') is { Length: 4 } parts && parts.All(p => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_'));

    // A tenant's domain: dotted labels of letters, digits and hyphens, none starting or ending with a hyphen.
    private static bool IsDomainName(string? text) =>
        text is { Length: >= 3 and <= 253 } && text.Split('.') is { Length: >= 2 } labels
        && labels.All(l => l.Length is >= 1 and <= 63 && l[0] != '-' && l[^1] != '-' && l.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'));

    // A repo as the lists name it: its folder's name. A path (what the page's free entry sends for a clone the picker does not
    // list) must be a folder on this machine, and stands for its name; a bare name is taken as it is.
    private static (string? Name, string? Error) RepoName(string entry)
    {
        if (!Path.IsPathRooted(entry) && !entry.Contains('/') && !entry.Contains('\\'))
        {
            return (entry, null);
        }
        var full = Path.GetFullPath(entry);
        return Directory.Exists(full) && Path.GetFileName(Path.TrimEndingDirectorySeparator(full)) is { Length: > 0 } name
            ? (name, null)
            : (null, $"{entry} is not a folder on this machine");
    }

    private static (string[]? Names, string? Error) RepoNames(string[] given)
    {
        var names = new List<string>();
        foreach (var entry in given)
        {
            var (name, error) = RepoName(entry);
            if (name is null)
            {
                return (null, error);
            }
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                names.Add(name);
            }
        }
        return ([.. names], null);
    }

    /// <summary>The tracker a bare number means in <paramref name="repo"/> (its folder name): its <see cref="RepoTrackersKey"/> entry, else GitHub.</summary>
    public TrackerKind TrackerOf(string repo) =>
        RepoTrackers?.Select(e => e.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && string.Equals(p[0], repo, StringComparison.OrdinalIgnoreCase)) is { } found
            && found[1] == "shortcut" ? TrackerKind.Shortcut : TrackerKind.GitHub;

    /// <summary>A duration as <c>set node</c> spells it: <c>90s</c>, <c>15m</c>, <c>2h</c>, a bare number meaning minutes; null for anything else.</summary>
    public static TimeSpan? ParseDuration(string? text, bool days = false)
    {
        if (text is null || text.Length == 0)
        {
            return null;
        }
        var unit = char.ToLowerInvariant(text[^1]);
        var number = char.IsAsciiDigit(unit) ? text : text[..^1];
        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n <= 0 || double.IsInfinity(n))
        {
            return null;
        }
        return unit switch
        {
            's' => TimeSpan.FromSeconds(n),
            'h' => TimeSpan.FromHours(n),
            'd' when days => TimeSpan.FromDays(n),
            'm' or >= '0' and <= '9' => TimeSpan.FromMinutes(n),
            _ => null,
        };
    }

    /// <summary>A duration the way <see cref="ParseDuration"/> reads it: whole hours as <c>2h</c>, whole minutes as <c>15m</c>, else seconds.</summary>
    public static string DurationText(TimeSpan span) =>
        span.TotalSeconds % 3600 == 0 ? $"{(long)span.TotalHours}h"
        : span.TotalSeconds % 60 == 0 ? $"{(long)span.TotalMinutes}m"
        : $"{(long)span.TotalSeconds}s";

    /// <summary>A duration for <see cref="ArchiveLandedAfterKey"/>: whole days as <c>7d</c>, else as <see cref="DurationText"/>.</summary>
    public static string ArchiveDurationText(TimeSpan span) => span.TotalSeconds % 86400 == 0 ? $"{(long)span.TotalDays}d" : DurationText(span);

    // The on/off words set node takes for a switch; null for anything else.
    private static bool? OnOff(string? value) => value?.ToLowerInvariant() switch
    {
        "on" or "true" or "yes" => true,
        "off" or "false" or "no" => false,
        _ => null,
    };

    // A file's value as set node's words: a list's items, or the one value as text.
    private static string[]? Values(JsonNode value) => value switch
    {
        JsonArray array => [.. array.Select(v => v is JsonValue item && item.TryGetValue<string>(out var text) ? text : "").Where(v => v.Length > 0)],
        JsonValue v when v.TryGetValue<bool>(out var flag) => [flag ? "on" : "off"],
        JsonValue v when v.TryGetValue<string>(out var text) => [text],
        JsonValue v => [v.ToJsonString()],
        _ => null,
    };
}

/// <summary>The settings file laid under a node's command line.</summary>
public static class NodeSettingsMerge
{
    /// <summary>
    /// <paramref name="options"/> (the command line's, its defaults filled in) with every setting the command line did
    /// not give (<paramref name="given"/>) taken from <paramref name="saved"/> where it holds one.
    /// </summary>
    public static NodeOptions Over(this NodeSettings saved, NodeOptions options, IReadOnlySet<string> given)
    {
        bool Free(string key) => !given.Contains(key);
        return options with
        {
            Lan = Free(NodeSettings.LanKey) && saved.Lan is { } lan ? lan : options.Lan,
            LanPort = Free(NodeSettings.LanPortKey) && saved.LanPort is { } port ? port : options.LanPort,
            LanLoopbackOnly = Free(NodeSettings.LanLoopbackKey) && saved.LanLoopback is { } loopback ? loopback : options.LanLoopbackOnly,
            MachinePrefix = Free(NodeSettings.MachineKey) && saved.Machine is { } machine ? machine : options.MachinePrefix,
            RepoRootsGiven = Free(NodeSettings.RepoRootsKey) && saved.RepoRoots is { Count: > 0 } roots ? roots : options.RepoRootsGiven,
            UpdatePolicy = Free(NodeSettings.UpdatePolicyKey) && saved.UpdatePolicy is { } policy ? policy : options.UpdatePolicy,
            UpdateChannel = Free(NodeSettings.UpdateChannelKey) && saved.UpdateChannel is { } channel ? channel : options.UpdateChannel,
            MaxJobs = Free(NodeSettings.MaxJobsKey) && saved.MaxJobs is { } jobs ? jobs : options.MaxJobs,
            JobMemoryGigabytes = Free(NodeSettings.JobMemoryKey) && saved.JobMemoryGigabytes is { } memory ? memory : options.JobMemoryGigabytes,
            JobPriority = saved.JobPriority is { } savedPriority ? savedPriority : options.JobPriority,
            Saved = saved,
            CommandLineKeys = given,
        };
    }
}
