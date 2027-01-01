using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// One leg of a flight: a step with a goal, a checklist and a Done-when, flown on the flight's plane by a fresh worker
/// (and a fresh one again on each go-around). Legs fly in their order, each on the work of the ones before.
/// </summary>
public sealed record LegRow
{
    /// <summary>The flight it belongs to (<see cref="FlightRow.Code"/>).</summary>
    public required string Flight { get; init; }

    /// <summary>Its name within the flight, lower case and dashes (<c>parser</c>); the worker's name ends in it.</summary>
    public required string Name { get; init; }

    /// <summary>Its place in the flight's order, from 1.</summary>
    public required int Order { get; init; }

    /// <summary>What it is for, in a sentence or two: the brief's heart.</summary>
    public required string Goal { get; init; }

    /// <summary>The steps, each ticked by the worker as it goes.</summary>
    public CheckItem[] Checklist { get; init => field = value ?? []; } = [];

    /// <summary>When it is done, in words: what the checker reruns and what it must show.</summary>
    public required string DoneWhen { get; init; }

    /// <summary>
    /// A command that proves <see cref="DoneWhen"/>, rerun by the node in the plane before it takes the leg as done
    /// (exit 0); null when the Done-when is judged by reading, not by running.
    /// </summary>
    public string? Check { get; init; }

    public required LegState State { get; init; }

    /// <summary>Its budget in weighted tokens, which its worker's row is measured against; null without one.</summary>
    public long? Budget { get; init; }

    /// <summary>The model its workers run (<c>sonnet</c> for a mechanical leg); null for the default.</summary>
    public string? Model { get; init; }

    /// <summary>The effort its workers run at; null for the default.</summary>
    public string? Effort { get; init; }

    /// <summary>The model its current worker was started on, as the worker ladder chose it for the attempt (PIL402); null before one starts.</summary>
    public string? AttemptModel { get; init; }

    /// <summary>The effort its current worker was started at, as the worker ladder chose it for the attempt; null when none was passed or before one starts.</summary>
    public string? AttemptEffort { get; init; }

    /// <summary>Its current worker's session name, <c>&lt;machine&gt;-&lt;flight&gt;-&lt;leg&gt;</c> in lower case; null before it starts.</summary>
    public string? Worker { get; init; }

    /// <summary>Its current worker's background job (the first eight of its session id); null before it starts.</summary>
    public string? WorkerJob { get; init; }

    /// <summary>How many fresh workers it took after the first: each go-around starts one, briefed anew.</summary>
    public int GoArounds { get; init; }

    /// <summary>Why each go-around was sent, oldest first, one per round (<see cref="GoArounds"/> counts them): what the go-around cap card lists.</summary>
    public GoAroundReason[] GoAroundReasons { get; init => field = value ?? []; } = [];

    /// <summary>
    /// How many of those <see cref="GoArounds"/> were a done leg sent round on its review's findings: the count the node caps,
    /// as a leg that failed or stalled and went round again is not a review asking for what no worker can do.
    /// </summary>
    public int ReviewGoArounds { get; init; }

    /// <summary>
    /// How many <see cref="ReviewGoArounds"/> the watchtower may send before the card is the person's: here, so the node
    /// (LegCommander) and the flight page read one number and cannot drift. It is the review loop's runaway guard (pilot #1371:
    /// a fix round is not a review round): a converging review goes on past three rounds, and what stops one that does not is
    /// the loop's hold on no progress, not this count, which only backs the guard.
    /// </summary>
    public const int MaxReviewGoArounds = 8;

    /// <summary>What the last <c>finish-leg</c> or check said: the worker's report, or why the check failed.</summary>
    public string? Report { get; init; }

    /// <summary>What its workers produced to be looked at: screenshots, captures, published pages, at their latest.</summary>
    public Artifact[] Artifacts { get; init => field = value ?? []; } = [];

    /// <summary>Where its validation is: none for a first leg or one not yet asked, else pending, go or no-go.</summary>
    public LegValidation Validation { get; init; }

    /// <summary>Its validator's session name, <c>&lt;machine&gt;-&lt;flight&gt;-&lt;leg&gt;-validator</c> in lower case; null before one starts.</summary>
    public string? Validator { get; init; }

    /// <summary>Its validator's background job; null before one starts.</summary>
    public string? ValidatorJob { get; init; }

    /// <summary>What its validator last reported: the stale facts of a no-go, or what a go checked.</summary>
    public string? ValidationReport { get; init; }

    /// <summary>
    /// The package it holds for: its restore failed on a package a connected flight or a sibling's merged release is publishing,
    /// so it stays <see cref="LegState.Planned"/> (no worker, nobody rung) and the node starts it afresh once nuget.org serves
    /// it. Null when it holds for nothing.
    /// </summary>
    public PackageWait? Hold { get; init; }

    /// <summary>
    /// Why its start waits for admission (<c>waiting for an Opus slot: 1 of 1 flying: ...</c>): the Opus cap or the one-flight-per-repo
    /// mode. Not a stall and no ring: the node asks again on its sweep and starts it once admitted. Distinct from <see cref="Hold"/>,
    /// which waits for a package. Null when it waits for nothing.
    /// </summary>
    public string? Queued { get; init; }

    /// <summary>PIL1749: when the node last asked admission for the wait <see cref="Queued"/> holds (see <see cref="FlightRow.QueuedAt"/>); cleared with it. Nullable and optional.</summary>
    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>
    /// What its worker waits on without a job (<c>pilot leg wait</c>): a file to appear or a time to come. The worker ends its
    /// turn; the node looks about every minute and wakes it once when it comes. Null when it waits on nothing.
    /// </summary>
    public LegWait? Wait { get; init; }

    /// <summary>
    /// Where the node wrote this leg in the flight's work item (a sub-issue, a Shortcut task); null when it has not, as for a leg
    /// written before sub-tasks or in a repo that has them off.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SubTask? SubTask { get; init; }

    /// <summary>
    /// The check <c>pilot leg finish done</c> reruns, while it runs (it is a bare process of the node, not a job, so nothing else
    /// shows it): which check, since when, and later its outcome. Null when no rerun is on the leg.
    /// </summary>
    public LegRecheck? Recheck { get; init; }

    /// <summary>
    /// The side the leg's last check ran on and why (<see cref="CheckSides"/>), kept on the finished leg so a view can say it after the rerun is gone; null under a fixed
    /// max-jobs, before any check, and on a leg from before this.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckSide { get; init; }

    /// <summary>The page of the CI run the leg's last check ran on, once it is found; null when the check ran here, under a fixed max-jobs, and before the run is listed. A view shows it as a link that leaves the app.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckUrl { get; init; }

    /// <summary>A go-around accepted that cannot start yet (pilot #1993); null when none waits. Cleared when its worker is recorded, and when the leg is done or put back to planned.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PendingRound? PendingRound { get; init; }

    /// <summary>Whether to show it as failed: one with a go-around waiting (<see cref="PendingRound"/>) goes round again, so it is not.</summary>
    [JsonIgnore]
    public bool IsFailed => State == LegState.Failed && PendingRound is null;

    /// <summary>
    /// The line the last check rerun left for this leg's done report when failed tests (a CI round's, or a stored check's misplaced ones) were
    /// left out of the check because no project it runs defines them (#1767), naming each with its defining project. Kept on the leg, so a
    /// node restart between the rerun and the finish does not lose it, and per leg, not per flight. Null when none were left out.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LeftOutTests { get; init; }

    /// <summary>
    /// A <c>leg finish done</c> that only GitHub's pause refused, held by the node (pilot #1414): the node runs that same finish itself once
    /// the pause is over, so its worker has nothing to schedule. Null when no finish is held.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeldFinish? HeldFinish { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>
    /// The plane's HEAD (a commit sha) when its current worker started, on the first start and again on each go-around; null before a
    /// worker starts or when HEAD could not be read. The node compares it with the plane's HEAD later to tell whether the worker
    /// committed anything, as a worker that commits and ends with no step ticked is finished by the node's ticking pass (PIL804).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartHead { get; init; }

    /// <summary>
    /// The background job of the ticking pass the node started for its current worker, which ended (or sat idle past its nudges) with
    /// steps unticked and commits since <see cref="StartHead"/>; null before one starts. Set once per worker, so a second ticker is never
    /// started for the same worker; a new worker (first start, go-around, restart) clears it. Its session is named
    /// <c>&lt;machine&gt;-&lt;flight&gt;-&lt;leg&gt;-ticker</c> in lower case (PIL804).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TickerJob { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>
    /// The rounds that have ended, oldest first: the one in the air is <see cref="StartedAt"/> to now, and is not here. The node
    /// records them when it puts the leg (#2172), so the time a leg was done, in review or held is not counted as flown.
    /// </summary>
    public LegRound[] Rounds { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The spans its flight was on the owner's hold (<see cref="FlightRow.OnHold"/>), each recorded at the release: a grounded leg stays
    /// flying, its worker ended and a fresh one started after the release, so those spans are taken out of its rounds (#2172).
    /// </summary>
    public LegRound[] Grounded { get; init => field = value ?? []; } = [];
}

/// <summary>A span of a leg's time: a round that has ended (<see cref="LegRow.Rounds"/>, the machine's sleep not taken out) or a hold of its flight (<see cref="LegRow.Grounded"/>).</summary>
public sealed record LegRound
{
    public required DateTimeOffset From { get; init; }

    public required DateTimeOffset To { get; init; }
}

/// <summary>A leg's finish held for GitHub's pause: who asked it, what they said, since when, and until when the node waits before running it.</summary>
public sealed record HeldFinish
{
    /// <summary>Who asked for the finish (its command's <c>Who</c>): the leg's worker or ticker.</summary>
    public required string By { get; init; }

    /// <summary>What the worker said with <c>done</c>; empty for none.</summary>
    public string Report { get; init; } = "";

    public required DateTimeOffset Since { get; init; }

    /// <summary>When the pause was expected to end; the node runs the finish after it, once GitHub's budget no longer holds.</summary>
    public required DateTimeOffset Until { get; init; }
}

/// <summary>A leg's check being rerun by its finish: which, since when, and how it ended once it has.</summary>
public sealed record LegRecheck
{
    /// <summary>The check command being run.</summary>
    public required string Check { get; init; }

    public required DateTimeOffset Since { get; init; }

    /// <summary>
    /// How the rerun ended, worded for the worker whose finish it was, when that worker may not have been told (the run outlasted the
    /// node's reply deadline, or a retry was refused meanwhile, or the node restarted); the leg watch says it once and clears it.
    /// Null while the rerun runs.
    /// </summary>
    public string? Outcome { get; init; }

    /// <summary>The side the rerun's check was put on and why (<see cref="CheckSides"/>); null under a fixed max-jobs, and before the side is chosen.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Side { get; init; }

    /// <summary>
    /// What the worker said when it asked for the finish (the words after <c>done</c>), kept so the node can run that same finish
    /// itself if it restarts meanwhile (pilot #819). Written only with <see cref="By"/>; null for a rerun no finish of a worker asked for.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Report { get; init; }

    /// <summary>
    /// Who asked for the finish (its command's <c>Who</c>). When set, a rerun that outlives the node is finished by the next node
    /// itself (<see cref="Resume"/>), not by a second <c>leg finish done</c> from its worker. Null on a rerun an older node wrote.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? By { get; init; }

    /// <summary>
    /// Set by a node's restart pass on a rerun that names <see cref="By"/> and had no outcome when the node went down: the leg watch
    /// runs that finish once, under the node's own token, and clears the mark when it ends.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Resume { get; init; }

    /// <summary>
    /// While the rerun's check job is still queued: which job, and what it waits on (<c>job j5, next in line: its flight X is on hold
    /// (...)</c>), kept current by the job runner and cleared once the job runs. Null while it runs and on a row from before this
    /// (pilot #1020: a queued check was worded as rerunning since it was asked for).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Queued { get; init; }

    /// <summary>What the worker is told when the node, after a restart, finished its leg itself by waiting on or rerunning the check.</summary>
    public static string NodeFinishedOutcome(string check) =>
        $"The node restarted while it was rerunning your leg's check `{check}`. It waited on that check (or ran it again, if its job did not survive), it passed, and the node finished the leg with your report. You do not need to run `leg finish done`; end your turn.";

    /// <summary>What the worker is told when the node's own finish after a restart ended with the check failing or the finish refused, so the leg is still flying.</summary>
    public static string NodeFinishRefusedOutcome(string check, string error) =>
        $"The node restarted while it was rerunning your leg's check `{check}`, so it finished your `leg finish done` itself, and the node refused it; the leg is still flying. {error}\nFix what it says, then run `leg finish done` again.";

    /// <summary>The outcome of a rerun that died with the node that ran it.</summary>
    public static string RestartedOutcome(string check) =>
        $"The node restarted while it was rerunning your leg's check `{check}`, so the rerun never finished and the leg is still flying. Run `leg finish done` again.";

    /// <summary>The outcome of a rerun whose check job is still queued: it carried over the node's restart and keeps its place (pilot #737).</summary>
    public static string CarriedOutcome(string check) =>
        $"The node restarted while it was rerunning your leg's check `{check}`, but the check's job carried over the restart and keeps its place in the queue. Run `leg finish done` again: it waits on that same job rather than starting over.";

    /// <summary>
    /// The outcome of a rerun whose check job was running when the node restarted: a graceful stop lets it run on, and the next node
    /// follows it; a crash ended it, and then the next finish runs it afresh (pilot #737).
    /// </summary>
    public static string RunningCarriedOutcome(string check) =>
        $"The node restarted while it was rerunning your leg's check `{check}`. The check's job was running and carries over a graceful restart. Run `leg finish done` again: it waits on that same job, or runs the check afresh if the job did not survive.";

    /// <summary>The outcome of a rerun that failed.</summary>
    public static string FailedOutcome(string check, int exitCode, string tail) =>
        $"The rerun of your leg's check `{check}` failed ({exitCode}); the leg is still flying. Last of its output:\n{tail}\nFix what it shows, then run `leg finish done` again.";

    /// <summary>The outcome of a rerun whose leg changed while it ran, so nothing was recorded.</summary>
    public static string ChangedOutcome(string check) =>
        $"Your leg changed while its check `{check}` was rerun, so nothing was recorded and the leg is still flying. Look at it, then run `leg finish done` again.";

    /// <summary>The outcome of a rerun that threw instead of passing or failing.</summary>
    public static string ThrewOutcome(string check, string error) =>
        $"The rerun of your leg's check `{check}` could not be run ({error}); the leg is still flying. Run `leg finish done` again.";
}

/// <summary>One go-around of a leg: what the next worker was told, who sent it and when.</summary>
public sealed record GoAroundReason
{
    public required string Why { get; init; }

    public required string By { get; init; }

    public required DateTimeOffset At { get; init; }
}

/// <summary>A leg's worker waiting on a file or a time, with no job: what it waits for, why, and since when.</summary>
public sealed record LegWait
{
    /// <summary>The file whose appearance wakes the worker; null for a wait on a time alone.</summary>
    public string? Path { get; init; }

    /// <summary>How long a file wait with no <c>--until</c> lasts before the worker is woken.</summary>
    public static readonly TimeSpan DefaultFileWait = TimeSpan.FromHours(2);

    /// <summary>How far out an <c>--until</c> may be; a later one is refused.</summary>
    public static readonly TimeSpan MaxUntilAhead = TimeSpan.FromHours(24);

    /// <summary>
    /// The time that wakes the worker, with or without a <see cref="Path"/>. Null only on a stored older file wait with no limit,
    /// which <see cref="WakeAt"/> reads as <see cref="Since"/> plus <see cref="DefaultFileWait"/>.
    /// </summary>
    public DateTimeOffset? Until { get; init; }

    /// <summary>When the worker is woken whatever happens: <see cref="Until"/>, or for an older row without one <see cref="Since"/> plus <see cref="DefaultFileWait"/>.</summary>
    [JsonIgnore]
    public DateTimeOffset WakeAt => Until ?? Since + DefaultFileWait;

    /// <summary>Why the worker waits, in its words; empty when it said nothing.</summary>
    public string Why { get; init; } = "";

    public required DateTimeOffset Since { get; init; }

    /// <summary>Kept readable on stored rows: whether an older wait past its <see cref="Until"/> had rung already. No longer set.</summary>
    public bool Rung { get; init; }
}

/// <summary>
/// Something a worker made to be looked at: a file (a screenshot, a capture) or a page. A second one of the same title
/// replaces the first, so a leg shows each at its latest.
/// </summary>
public sealed record Artifact
{
    public required string Title { get; init; }

    /// <summary>A path on the machine it was made on, or a URL.</summary>
    public required string Location { get; init; }

    /// <summary>The node on whose machine it was made, when its flight came here from there: a path is one of that machine's then. Null for what was made on this one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MadeOn { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>
    /// The id of the copy the node keeps of an image (<see cref="NodeWire.AttachmentRoute"/> serves it), which outlives the
    /// file at <see cref="Location"/>; null for a URL, a file that is not an image, or an artifact recorded before copies.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Attachment { get; init; }

    /// <summary>The copy's extension without the dot (<c>png</c>); null when there is no <see cref="Attachment"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AttachmentExt { get; init; }

    /// <summary>The link of the picture attached to the flight's PR, so a later push shows it again without a second upload; null until it was attached.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GitHubUrl { get; init; }
}

/// <summary>One step of a leg's checklist.</summary>
public sealed record CheckItem
{
    public required string Text { get; init; }

    public bool Done { get; init; }
}

/// <summary>Where a leg is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LegState>))]
public enum LegState
{
    /// <summary>Planned, not started.</summary>
    [JsonStringEnumMemberName("planned")]
    Planned,

    /// <summary>A worker flies it.</summary>
    [JsonStringEnumMemberName("flying")]
    Flying,

    /// <summary>Its checklist is ticked and its check passed.</summary>
    [JsonStringEnumMemberName("done")]
    Done,

    /// <summary>Given up on, with why in its report; a go-around starts it again.</summary>
    [JsonStringEnumMemberName("failed")]
    Failed,
}

/// <summary>Where a leg's validation against the tree the earlier legs left is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LegValidation>))]
public enum LegValidation
{
    /// <summary>Not validated: a first leg, or one not yet started.</summary>
    [JsonStringEnumMemberName("none")]
    None,

    /// <summary>A validator is reading it against the tree.</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>Its validator found the facts it rests on true.</summary>
    [JsonStringEnumMemberName("go")]
    Go,

    /// <summary>Its validator found a fact it rests on false; the leg stays planned.</summary>
    [JsonStringEnumMemberName("no-go")]
    NoGo,
}
