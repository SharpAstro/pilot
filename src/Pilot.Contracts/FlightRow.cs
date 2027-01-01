using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// One flight: a piece of work on one issue of one repo, flown on its plane, one worktree and one branch, and landing as
/// one PR. What the Flights page and the CLI show, and what a session in its worktree belongs to.
/// </summary>
public sealed record FlightRow
{
    /// <summary>
    /// The head and removal time (<c>head@time</c>) of the merge-queue drop for its check timeout the node answered by queueing the PR again
    /// (pilot #867); a second timeout drop at that head rings instead. Null while there was none.
    /// </summary>
    public string? QueueTimeoutRequeued { get; init; }

    /// <summary>
    /// The tests the PR's failed run named when the node sent the flight round for its failed checks (pilot #1168), until the next finish's rerun has
    /// taken them into the leg's check (<c>InvariantChecks.WithTests</c>); null when there are none.
    /// </summary>
    public string[]? FailedTests { get; init; }

    /// <summary>
    /// The flight's code: the repo's prefix and the issue number (<c>TIA1611</c>), and a suffix a to e for a further
    /// flight on the same issue (<c>TIA1611a</c>). Unique on the machine for good: a landed flight keeps its code, so a
    /// code in a log or a PR always names one flight.
    /// </summary>
    public required string Code { get; init; }

    /// <summary>The repo's folder name (<c>tianwen</c>).</summary>
    public required string Repo { get; init; }

    /// <summary>The repo's main checkout, where the plane's worktree is made from.</summary>
    public required string RepoPath { get; init; }

    /// <summary>The number of the work item it flies: the issue's, or the Shortcut story's when <see cref="Tracker"/> says so.</summary>
    public required int Issue { get; init; }

    /// <summary>Where the work item lives. State journaled before trackers existed has none, and reads as GitHub.</summary>
    public TrackerKind Tracker { get; init; }

    /// <summary>The work item: <see cref="Tracker"/> and <see cref="Issue"/> together.</summary>
    [JsonIgnore]
    public WorkItem Item => new(Tracker, Issue);

    /// <summary>The id of the idea (<c>I381</c>) it was planned from, when it was (<c>plan-idea</c>); null for any other flight.</summary>
    public string? FromIdea { get; init; }

    /// <summary>The design (<c>DSN-&lt;n&gt;</c>) it was built from; read only since PIL1185 (older releases wrote it): <see cref="Designs"/> holds every design.</summary>
    public string? FromDesign { get; init; }

    /// <summary>The version of <see cref="FromDesign"/> it builds to; read only, see <see cref="Designs"/>.</summary>
    public int? FromDesignVersion { get; init; }

    /// <summary>The SHA-256 (hex) of that version's <c>prototype.json</c>; read only, see <see cref="Designs"/>.</summary>
    public string? FromDesignSha256 { get; init; }

    /// <summary>
    /// The designs the flight is built to (PIL1185), each at the version and prototype hash recorded when it was planned or built; none for a flight with no
    /// design. A row an older release wrote with only <see cref="FromDesign"/> reads as a one-item list.
    /// </summary>
    public FlightDesignRow[] Designs
    {
        get => field ?? (FromDesign is { Length: > 0 } id && FromDesignVersion is { } v ? [new FlightDesignRow { Id = id, Version = v, Sha256 = FromDesignSha256 }] : []);
        init => field = value is { Length: > 0 } ? value : null;
    }

    /// <summary>What it is for, in a line: the issue's title, or what the controller called it.</summary>
    public string? Title { get; init; }

    /// <summary>The plane's branch, <c>flight/&lt;code&gt;</c> in lower case. Every leg flies on it, in order.</summary>
    public required string Branch { get; init; }

    /// <summary>The plane's worktree, <c>&lt;repo&gt;/.claude/worktrees/&lt;code&gt;</c>; a session working in it belongs to the flight.</summary>
    public required string Worktree { get; init; }

    /// <summary>What the branch was made from and lands on (<c>origin/main</c>).</summary>
    public required string Base { get; init; }

    public required FlightState State { get; init; }

    /// <summary>The flights it waits for: it holds until each of them has landed. Across repos.</summary>
    public string[] Connections { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The flights of other nodes it waits for (<c>connect</c> to a flight a peer flies): it holds until that node says each has
    /// landed, or its PR merged. Null-safe for the reason <see cref="Overlaps"/> is.
    /// </summary>
    public PeerConnection[] PeerConnections
    {
        get => _peerConnections ?? [];
        init => _peerConnections = value;
    }

    private readonly PeerConnection[]? _peerConnections;

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>
    /// The tokens its sessions have spent so far, summed from the node's spend ledger; null when the ledger holds none for it. The node
    /// fills it in the snapshot it sends (never in the row it keeps), so the status line and the Flights page read it with no route
    /// call per flight. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? Tokens { get; init; }

    /// <summary>Its PR's number, once <c>open-pr</c> opened it; null before.</summary>
    public int? PullRequest { get; init; }

    /// <summary>Its PR's page.</summary>
    public string? PullRequestUrl { get; init; }

    /// <summary>
    /// The one follow-up issue of the flight (pilot #1107): every point its reviews left with a reason, filed before the merge. Null until
    /// there is a point to file; no points left means no issue.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FollowUpIssue { get; init; }

    /// <summary>The keys of the points <see cref="FollowUpIssue"/> holds, so a point left later is added to the same issue and none is filed twice.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? FollowUpPoints { get; init; }

    /// <summary>The flight created on <see cref="FollowUpIssue"/> when its points are larger than the flight (pilot #1226), so the issue names its flight from the start; null while none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FollowUpFlight { get; init; }

    /// <summary>
    /// Where each deferred point went (pilot #1226), one line per point as <c>reason|repo|issue|key</c>: another repo's issue (repo named, issue number), or an
    /// owner-decision card (no repo, issue 0). So a point is acted on once and one issue serves a reason and repo.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? DeferredFilings { get; init; }

    /// <summary>
    /// The follow-ups this flight recorded in other repos (<c>pilot follow-up</c>, PIL1340): each an issue opened there, kept here so status and the PR body list it and
    /// the flight made for it is known. Defaulted in its setter, since a store written before it has none.
    /// </summary>
    public CrossRepoFollowUp[] RepoFollowUps { get; init => field = value ?? []; } = [];

    /// <summary>
    /// The leg of a flying flight this one was made to unblock (<c>flight create --unblocks &lt;code&gt;/&lt;leg&gt;</c>, #1721), as <c>PIL9/parser</c>; null for any other flight.
    /// Nullable, since a store written before it has none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unblocks { get; init; }

    /// <summary>When it landed; null until then.</summary>
    public DateTimeOffset? LandedAt { get; init; }

    /// <summary>
    /// When it was brought back from the archive (PIL1083); null if it never was. The archive sweep counts a landed flight's age from the
    /// later of this and <see cref="LandedAt"/>, so a flight brought back stays live for the whole archive-landed-after period.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RestoredAt { get; init; }

    /// <summary>
    /// The head its PR merged at while a leg was planned or flying (#342): the merge went without that leg's work, so the flight
    /// is not landed as merged, and when its legs are done the base, which holds this head, is merged into the plane and it goes up
    /// as a new PR. Null otherwise.
    /// </summary>
    public string? MergedHead { get; init; }

    /// <summary>The head the landed PR merged at (PIL1101): the tip its branch must still have for the node to delete it; null when not recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LandedHead { get; init; }

    /// <summary>When the node deleted the flight's branch, locally and on origin (PIL1101); null until then.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? BranchDeletedAt { get; init; }

    /// <summary>Why the node kept the flight's branch (PIL1101), a short reason; null once deleted or before a look.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchKept { get; init; }

    /// <summary>
    /// What git said when the push that deletes the flight's branch on origin was refused (PIL1265); null when it was not or the failure was answered.
    /// While set, no sweep or landing pushes for the branch: a person's answer on the card (retry) clears it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BranchDeleteFailed { get; init; }

    /// <summary>When the refused delete was recorded in <see cref="BranchDeleteFailed"/>; null with it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? BranchDeleteFailedAt { get; init; }

    /// <summary>The number of the PR that merged without the new leg, while <see cref="MergedHead"/> says so.</summary>
    public int? MergedPullRequest { get; init; }

    /// <summary>Its review: a fresh session reading the branch before the merge is offered; null before its PR opens.</summary>
    public ReviewRow? Review { get; init; }

    /// <summary>Every round of its review so far, oldest first; kept when a fresh review replaces <see cref="Review"/>. Null before the first verdict.</summary>
    public ReviewRound[]? ReviewRounds { get; init; }

    /// <summary>How many review rounds the watchtower (or the person) has allowed in all, past the one at which a loop was held; null until one is allowed.</summary>
    public int? ReviewRoundsAllowed { get; init; }

    /// <summary>
    /// The flight's lifetime count of review-notes legs at its last review pass with no notes (#1560); null before one, which counts every
    /// review-notes leg as an earlier release did. Optional and additive, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ReviewNotesLegsAtCleanPass { get; init; }

    /// <summary>
    /// Where its PR waits in its base's merge queue while it does (<c>in the merge queue, position 2</c>), as the node last
    /// read it; null while it is in none. A merge through a queue is not a merge yet: it lands once the queue's checks pass.
    /// It also carries the note of an armed merge that waits for its checks (<c>merges once its checks pass</c>, with <c>: the merge queue
    /// builds it on the latest main</c> on a base with a merge queue); that note never reads "in the merge queue".
    /// </summary>
    public string? MergeQueue { get; init; }

    /// <summary>
    /// Set while a leg flies on a flight whose PR is mergeable but not rebaseable on a base that merges by rebase (pilot #1299): the node
    /// does not reshape a plane a worker is changing, so it says here that this is known and handled (it lands squashed, or laid as one
    /// commit). Null otherwise; cleared once the next look has reshaped the branch.
    /// </summary>
    public string? RebaseOnly { get; init; }

    /// <summary>Where and why the flight was placed (#255): set when it was made with <c>--on</c> or needs; null for a flight made with neither.</summary>
    public FlightPlacement? Placement { get; init; }

    /// <summary>The PR's head as GitHub had it at the node's last look at it (#222); null before a look.</summary>
    public string? GitHubHead { get; init; }

    /// <summary>
    /// The head the node last pushed to the flight's branch (#1407). With <see cref="PushedAt"/> it says that a merge-queue removal at or
    /// before that time is an earlier head's, not a drop of the PR's current head. Null before the node's first push, and on a store written before it.
    /// </summary>
    public string? PushedHead { get; init; }

    /// <summary>The time taken just before the push that first put <see cref="PushedHead"/> up (#1407); a later push of the same head leaves it. Null as that is.</summary>
    public DateTimeOffset? PushedAt { get; init; }

    /// <summary>
    /// Whether the PR is a draft as GitHub had it at the node's last look at it, which it keeps for a flight with a review (the
    /// pages' PR state: draft, open, queued, merged); null before a look, where the pages say open.
    /// </summary>
    public bool? GitHubDraft { get; init; }

    /// <summary>
    /// The <c>pilot:</c> label GitHub has on the PR as of the node's last look (several, joined by a comma, if someone added
    /// more); null when it has none, or before a look. Compare with <see cref="ReviewRow.Label"/>, which the node set.
    /// </summary>
    public string? GitHubLabel { get; init; }

    /// <summary>
    /// The human checks the node has filed as issues for this flight, oldest first: a reviewer that restates one in a later round files nothing
    /// again. Optional and additive, so the wire version does not move; null before the first is filed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HumanCheck[]? HumanChecks { get; init; }

    /// <summary>The issue's GitHub Priority field as of the node's last start of the flight; null when unset or not read.</summary>
    public IssuePriority? IssuePriority { get; init; }

    /// <summary>
    /// The person's place among this node's flights of one level (pilot #260, <c>flight-order</c>); null when never placed. It counts only while the
    /// flight's level still equals <see cref="QueuePlace.Level"/> (<see cref="QueueOrder.LiveRank"/>). Nullable and additive.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QueuePlace? QueuePlace { get; init; }

    /// <summary>
    /// Whether the flight's issue carries the <c>pilot: human verification</c> label as of the node's last start of the flight: its briefs then
    /// say how to note checks only a person can make. Optional and additive, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HumanVerification { get; init; }

    /// <summary>
    /// Whether the flight's issue carries the <c>pilot: sibling source</c> label as of the node's last start of the flight: the exception
    /// to the rule that a flight builds on the published packages, as CI does (PIL802). Its node jobs in a plane run with
    /// <c>UseLocalSiblings=true</c>, so they compile the sibling clones and hold them. Optional and additive, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SiblingSource { get; init; }

    /// <summary>Whether the issue's repo has the Priority field (and the token can read it): where it does, it alone says priority and the <c>pilot: priority</c> label is ignored.</summary>
    public bool HasPriorityField { get; init; }

    /// <summary>
    /// Why its planner or reviewer waits for admission (the Opus cap, the one-flight-per-repo mode); a leg's own wait is on
    /// <see cref="LegRow.Queued"/>. Not a stall and no ring: the node asks again on its sweep. Null when it waits for nothing.
    /// </summary>
    public string? Queued { get; init; }

    /// <summary>
    /// PIL1321: when the flight's admission wait (its own or a leg's <see cref="Queued"/>) last ended, so the CI red clock counts again from then.
    /// Null before any wait ended. Nullable, so a store written before it reads as no wait.
    /// </summary>
    public DateTimeOffset? AdmittedAt { get; init; }

    /// <summary>
    /// PIL1458: when the flight last went from Held to Flying (the flights it connects from landed, a disconnect, its package waits met, a peer said its flight landed),
    /// so the stale clock counts from then. Null for a flight never held, or a row written before it. Nullable, so a store written before it reads as never released;
    /// optional, so the wire version does not move.
    /// </summary>
    public DateTimeOffset? ReleasedAt { get; init; }

    /// <summary>
    /// #1940: when the owner's hold (<see cref="OnHold"/>) last ended (unground, the hold label taken off on GitHub, a reopened issue), so a holding flight's
    /// quiet time counts from then, as it does from <see cref="ReleasedAt"/>. Null for a flight never released from an owner's hold, or a row written before it.
    /// Nullable, so a store written before it reads as never released from one; optional, so the wire version does not move.
    /// </summary>
    public DateTimeOffset? OffHoldAt { get; init; }

    /// <summary>
    /// PIL1190: when the flight's own admission wait (<see cref="Queued"/>) began; kept while it goes on, though its text changes between
    /// sweeps, and cleared when it ends. Null when it waits for nothing. Nullable, so a store written before it reads as no wait.
    /// </summary>
    public DateTimeOffset? QueuedSince { get; init; }

    /// <summary>
    /// PIL1749: when the node last asked admission for the wait <see cref="Queued"/> holds; written on a change of words or of who it is behind,
    /// and again once <see cref="FlightPhases.QueuedRefresh"/> has passed, so a client can say how old the figure in the words is. Cleared with
    /// <see cref="Queued"/>. Nullable, so a store written before it reads as no time; optional, so the wire version does not move.
    /// </summary>
    public DateTimeOffset? QueuedAt { get; init; }

    /// <summary>PIL1190: who the flight's own wait is behind (<c>TIA1</c>, <c>TIA1 on SE1</c>, the flights of the Opus sessions counted); null when the wait names no one or there is none.</summary>
    public string? QueuedBehind { get; init; }

    /// <summary>
    /// Where GitHub disagrees with what the node set or read (<c>pilot: passed was removed on GitHub</c>, <c>the head moved to
    /// beef1111 since the review read cafe0000</c>), as of the last look; null when they agree. Clients show it; the node
    /// puts nothing right by itself, since the person who changed it may have meant to.
    /// </summary>
    public string? GitHubDisagrees { get; init; }

    /// <summary>
    /// A merge asked for while its PR's checks still ran: the head reviewed and the method, which the node merges (or queues)
    /// once the checks pass on that head, and drops, saying why, when they fail or the head moves. Null while none waits. A
    /// merge queue takes no PR whose required checks have not passed, so a Merge pressed early was refused (TIA1818's #1826,
    /// DE1 2026-10-25). A third element says who waits: <c>github</c> when GitHub's own auto-merge is armed (it merges even
    /// with the node down, and the node only keeps the card's progress and disarms it on a failed check or a moved head),
    /// <c>node</c> when the node polls for a reason that needs no word (a merge queue base, or GitHub would not arm); with
    /// none the node polls because the repo has auto-merge off, and the card says how to switch it on (an empty third element
    /// stands in for none when a fourth follows). A last element, <c>autopilot</c>, says the node asked for the merge itself:
    /// its failed checks then send the leg round as changes rather than ring a card for a person who never pressed Merge.
    /// </summary>
    public string[]? MergeWhenGreen { get; init; }

    /// <summary>
    /// The work item's sub-tasks that are no leg's (a sub-issue or a task a person added in the tracker), as the node read them at
    /// its last sync of the legs, for the flight's page to list under the legs; they change no leg. Null before a sync, in a repo
    /// that has sub-tasks off, and in a journal written before them.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SubTaskItem[]? OtherSubTasks { get; init; }

    /// <summary>
    /// The other flights the planner found this one overlapping, each with the answer to it: a pair is asked once, so
    /// a recorded answer is never asked about again. Not required, and null-safe: a flight journaled before overlaps has
    /// no such property, and the generated reader leaves a missing property's initialiser out, so the getter stands in
    /// for it (as <see cref="SnapshotEvent.Flights"/> does). With an initialiser alone the node read such a flight back
    /// with null here and died writing its next snapshot (SE1, 2026-10-24).
    /// </summary>
    public OverlapRow[] Overlaps
    {
        get => _overlaps ?? [];
        init => _overlaps = value;
    }

    private readonly OverlapRow[]? _overlaps;

    /// <summary>
    /// The files the planner told <c>touches</c> its legs will change, kept normalised (forward slashes, each once): what a finished leg's
    /// diff is compared against, so only a file nobody foresaw rings the overlap card (#564). Null when the planner never asked, which
    /// compares every file of the diff. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? PlannedFiles { get; init; }

    /// <summary>
    /// How many legs the flight had when its planner said <c>planned</c> (PIL795): a later <c>leg plan</c> may take it one past this
    /// without a word, and a leg beyond that raises a card to the owner. Null until the plan is said, so a flight journaled before
    /// it has no cap. Null again from a fold into the flight until that fold's plan is said (pilot #1453), so the legs the fold adds
    /// ring no card. Optional and additive, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PlannedLegs { get; init; }

    /// <summary>
    /// When the flight's planner last said <c>planned</c> (#1521). <see cref="PlannedLegs"/> alone cannot say whether a planner started
    /// again later (a design replan, an overlap answer, <c>plan-flight</c> on a flight with legs) is still planning, as it stays set
    /// from the first plan: admission holds the repo for a planner session that started after this. Null until a plan is said on a build
    /// that records it; optional and additive, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? PlanSaidAt { get; init; }

    /// <summary>
    /// A stable signature of the legs the plan was said with (#1656): their order, name, goal, done-when, check and items. A second
    /// <c>planned</c> with the same signature while its planned card is still open repeats the plan, and is refused instead of closing
    /// and raising that card again. Null until a plan is said on a build that records it; optional and additive, so the wire version
    /// does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlanSaidLegs { get; init; }

    /// <summary>
    /// The issues of other flights folded into this one (<c>fold</c>): its planner plans their points as legs after its own,
    /// and its PR closes each beside <see cref="Issue"/>. Null-safe for the reason <see cref="Overlaps"/> is.
    /// </summary>
    public FoldedIssue[] FoldedIn
    {
        get => _foldedIn ?? [];
        init => _foldedIn = value;
    }

    private readonly FoldedIssue[]? _foldedIn;

    /// <summary>
    /// The code of the flight this one was folded into, when it was retired that way: it is <see cref="FlightState.Landed"/>
    /// with no work of its own, keeping its code and branch. Null for a flight that flew or is flying.
    /// </summary>
    public string? FoldedInto { get; init; }

    /// <summary>
    /// The packages it still waits for after the flights it connects from have landed: a flight that lands with a release
    /// is not done for its consumers until the release's package can be fetched from nuget.org. The flight stays
    /// <see cref="FlightState.Held"/> while any is here; the node drops each as its package appears. Null-safe for the
    /// reason <see cref="Overlaps"/> is.
    /// </summary>
    public PackageWait[] PackageWaits
    {
        get => _packageWaits ?? [];
        init => _packageWaits = value;
    }

    private readonly PackageWait[]? _packageWaits;

    /// <summary>
    /// The producers' packages that met this flight's waits, each with the version found on nuget.org: the consumer's leg bumps its
    /// pin to it (PIL802). Optional and additive, so the wire version does not move; null-safe as <see cref="PackageWaits"/>.
    /// </summary>
    public PackagePin[] PackagePins
    {
        get => _packagePins ?? [];
        init => _packagePins = value;
    }

    private readonly PackagePin[]? _packagePins;

    /// <summary>
    /// Where the flight came from when another node handed it over (<c>receive-flight</c>, #376): which node, after which leg,
    /// when. Null for a flight made on this node.
    /// </summary>
    public FlightMoved? MovedFrom { get; init; }

    /// <summary>
    /// Where the flight went when this node handed it to another (<c>move-flight</c>, #376): the node flies it now, and this one
    /// does not. Such a flight is <see cref="FlightState.Landed"/> here, as a folded one is, with its plane gone and its code and
    /// branch kept; every client says <see cref="FlightMovedTo.Text"/> in place of "landed". Null for a flight that stayed.
    /// </summary>
    public FlightMovedTo? MovedTo { get; init; }

    /// <summary>
    /// Why the last attempt to move the flight failed, as a person reads it (what happened, what to do); null when none failed or
    /// the flight moved since. The flight stays here and no new leg starts while the node is in maintenance, until it is moved
    /// again (the card's Retry move, <c>pilot flight move</c>).
    /// </summary>
    public string? MoveFailure { get; init; }

    /// <summary>
    /// Set while it is not known whether the other node took the flight: the hand-over was sent and its answer was slow, lost or only
    /// "still running". The flight stays here but is flown by nobody (no leg, PR or review starts) until the node has asked that node and
    /// it says it holds the flight (then it moved) or, past the settling time, says it does not (then <see cref="MoveFailure"/>). Null otherwise.
    /// </summary>
    public FlightMoveUnknown? MoveUnknown { get; init; }

    /// <summary>
    /// Set while the flight circles in a holding pattern: its review passed with not blocking notes, and the review-notes leg is making
    /// the small fixes. The node's merge and the PR-ready card's Merge are held until the watchtower (or the person) clears it
    /// (<c>flight clear</c>) or pushes (<c>flight pr</c>). Null otherwise. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlightHolding? Holding { get; init; }

    /// <summary>
    /// The owner's hold (<c>flight ground</c>, #771): while it stands the node starts nothing for the flight and takes no outward
    /// step (no leg, worker, planner, reviewer, go-around, base merge, push, PR open or merge), from the node's own press, the sweeps, the
    /// watchtower or a card's button alike, until <c>flight unground</c>. Not <see cref="Holding"/> (the review-notes holding pattern, which
    /// only holds the merge) and not <see cref="LegRow.Hold"/> (a leg's wait for a package). Null while the flight is not held.
    /// Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlightOnHold? OnHold { get; init; }

    /// <summary>
    /// The question the flight's planner reported blocked with while the flight had no legs (#1929), and the person's answer once given. While it is set
    /// with no answer the planner ladder does nothing to the flight (no tell, no fresh planner, no ring): the question waits for the person, on the asking
    /// session's own card while it lives and on one card of its own once it has ended. Null when no planner asks. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlannerQuestion? PlannerAsks { get; init; }

    /// <summary>
    /// Why an investigator holds the flight (PIL1699): a card bound for the ring is held for an investigator, and that hold is the flight's status,
    /// not a card, so nothing reaches the person unless the investigator fails. The title of the held card; null while no investigator holds one.
    /// Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InvestigatorHold { get; init; }

    /// <summary>
    /// When the sweep first found GitHub unreachable for this flight's next step or review start (#1934); null while it answers. The flight waits and
    /// the sweep asks again by itself, counting no miss. Nullable, and an older reader that drops it only loses the wait's line, so the store contract
    /// does not move. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? GitHubAwaySince { get; init; }

    /// <summary>
    /// When a push of this flight first waited for room in the fleet's CI share (PIL987), and why (<see cref="CiWaitWhy"/>: <c>CI full (16 of 16 in use)</c>); null while
    /// nothing waits. The sweep asks again by itself, counting no miss and ringing no one. Nullable, and an older reader that drops them only loses the line.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? CiWaitSince { get; init; }

    /// <summary>Why the push waits (<see cref="CiWaitSince"/>), in the words the keeper's verdict gave.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CiWaitWhy { get; init; }

    /// <summary>
    /// What the node says went stale about the flight (#736): the timeline since it last moved and the one-line cause, kept
    /// until it moves or its cause changes. Null while nothing is stale. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StaleSummary { get; init; }

    /// <summary>What the stale summary was made for (the kind and what it waited on), so it is refreshed only when this changes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StaleCause { get; init; }

    /// <summary>When the flight was first read as stale for the cause in <see cref="StaleCause"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? StaleSince { get; init; }

    /// <summary>
    /// When the flight last really moved (a leg started or finished, a card answered, the PR opened, a review verdict), kept current on every
    /// stale watch tick. Unlike <see cref="StaleSince"/>, which is when the node first read the flight as stale, this is the flight's own last
    /// activity, so a row says how long it has been still whether or not it is stale. Null before the first tick.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? LastMovedAt { get; init; }

    /// <summary>
    /// The short line Haiku wrote about what the flight is doing now (pilot #1854), with when and from what; null before the first. The node's own
    /// read, like <see cref="LastMovedAt"/>: a flight handed to another node starts with none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlightDoing? Doing { get; init; }

    /// <summary>The words of the event at <see cref="LastMovedAt"/> (<c>review passed</c>, <c>leg parser finished</c>); null with it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastMove { get; init; }

    /// <summary>The priority raises the node made (or could not make) for stale bounds, oldest first; one per bound. Null before the first.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlightStaleRaise[]? StaleRaises { get; init; }

    /// <summary>
    /// What the flight's PR has spent of GitHub Actions, as the node last counted it (PIL795): runner-minutes, runs, how many failed
    /// or were cancelled, since when it has been red, and whether the node has stopped pushing for it. Null before the first count.
    /// Optional and additive, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FlightCi? Ci { get; init; }
}

/// <summary>A flight's CI as the node counts it (<see cref="FlightRow.Ci"/>): runs and runner-hours are information, and the stop the node puts on its pushes (PIL987: no progress, red too long, a self-made trigger).</summary>
public sealed record FlightCi
{
    /// <summary>Runner-minutes the runs of its branch used, summed over their jobs (every attempt).</summary>
    public double RunnerMinutes { get; init; }

    /// <summary>How many workflow runs its branch has had.</summary>
    public int Runs { get; init; }

    /// <summary>How many of them failed (or timed out).</summary>
    public int Failed { get; init; }

    /// <summary>How many of them were cancelled.</summary>
    public int Cancelled { get; init; }

    /// <summary>When the latest run went red and nothing green has followed; null while the latest finished run is green or none finished.</summary>
    public DateTimeOffset? RedSince { get; init; }

    /// <summary>When the node last counted.</summary>
    public DateTimeOffset CountedAt { get; init; }

    /// <summary>How many times the owner said <c>continue</c>. Before PIL987 it counted extra runner-hour budgets; a store written then reads the same.</summary>
    public int Extra { get; init; }

    /// <summary>Set while the node has stopped pushing for the flight: why (the runs that made no progress and their failures, the red hours, the self-made trigger). Null while it may push.</summary>
    public string? CappedWhy { get; init; }

    /// <summary>When the owner last said <c>continue</c>: a red stop counts from the latest of this, <see cref="RedSince"/> and the end of the flight's last wait on a person (PIL1023) or for admission in the queue (PIL1321).</summary>
    public DateTimeOffset? RedAcknowledgedAt { get; init; }

    /// <summary>When it was capped.</summary>
    public DateTimeOffset? CappedAt { get; init; }

    /// <summary>The local day (<c>yyyy-MM-dd</c>) of the watchtower's last CI grant on autopilot (PIL1285); null before any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutoGrantDay { get; init; }

    /// <summary>How many CI grants the watchtower gave on <see cref="AutoGrantDay"/>; null before any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AutoGrants { get; init; }

    /// <summary>The owner's answer to the cap that was not <c>continue</c>: <c>land-green</c> or <c>split</c>, kept for the controller; null otherwise.</summary>
    public string? Answer { get; init; }

    /// <summary>
    /// The workflow files (repo-relative paths) whose self-made trigger set the stop now standing (PIL987); null when the stop is for something else or none stands.
    /// <c>continue</c> moves them to <see cref="TriggersAllowed"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? TriggersStopped { get; init; }

    /// <summary>
    /// The workflow files whose self-made trigger the owner allowed with <c>continue</c> (PIL987): their runs no longer stop the flight, so a flight that
    /// adds a <c>pull_request</c> workflow can push again after one answer. A file not in it still stops it. Null before any such answer.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? TriggersAllowed { get; init; }

    /// <summary>Runner-hours as a person reads them: <c>1.5</c>.</summary>
    [JsonIgnore]
    public double RunnerHours => RunnerMinutes / 60;
}

/// <summary>One priority raise for a stale bound (<see cref="FlightRow.StaleRaises"/>).</summary>
public sealed record FlightStaleRaise
{
    /// <summary>The bound it was for: <c>flight</c>, <c>pullrequest</c>, <c>leg</c>, <c>card</c> or <c>hold</c>.</summary>
    public required string Bound { get; init; }

    /// <summary>The level it was raised to; null when the raise could not be made.</summary>
    public IssuePriority? Level { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>What it says: <c>raised to high: open 19 h</c>, or why it could not be raised.</summary>
    public required string Note { get; init; }
}

/// <summary>A flight's holding pattern (<see cref="FlightRow.Holding"/>): why the merge is held, since when, and who put it there.</summary>
public sealed record FlightHolding
{
    /// <summary>Why the merge is held, in a line.</summary>
    public required string Reason { get; init; }

    /// <summary>When the hold began.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>Who put the flight in the hold (the node, for a pass with notes); null when not said.</summary>
    public string? By { get; init; }

    /// <summary>
    /// Never set any more (PIL1271: the node plans the review-notes leg and no longer waits for a watchtower to take the hold). Kept
    /// so a stored row that has it still loads. Optional, so the wire version does not move.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? TakenAt { get; init; }

    /// <summary>
    /// The ids of the notes unmade when the owner removed the review-notes leg during this hold (#1408): the node plans no review-notes
    /// leg for them again in this hold, and asks with the notes-unmade card instead. A new hold (a new pass) starts without it. Null
    /// when no leg was removed, and for a stored row that predates it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? RemovedNotes { get; init; }
}

/// <summary>The owner's hold on a flight (<see cref="FlightRow.OnHold"/>): why, since when, and who put it on.</summary>
public sealed record FlightOnHold
{
    /// <summary>Why the owner holds the flight, in a line.</summary>
    public required string Reason { get; init; }

    /// <summary>When the hold began (a repeat of the hold keeps it).</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>Who put the flight on hold.</summary>
    public required string By { get; init; }

    /// <summary>
    /// Whether the <c>pilot: hold</c> label is on the flight's issue: true when it is, false when the write failed (the repo sweep retries it),
    /// null when the tracker has no such label. Optional on the wire.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Labelled { get; init; }

    /// <summary>
    /// True when the owner grounded this flight on its own, with no label put for it because a sibling flight of this node shares the
    /// issue (a label would hold the sibling too, #1111). Such a hold survives the label's removal. Null (an older store) reads as today:
    /// a hold is tied to its label.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Own { get; init; }

    /// <summary>True when the <c>pilot: hold</c> label on the issue holds this flight (read by the repo sweep), alone or beside <see cref="Own"/>. Null reads as not from the label.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? FromLabel { get; init; }

    /// <summary>The reason a hold read from the label carries when no hold comment says one: a status line leaves it out, the label says as much.</summary>
    public const string LabelReason = "held on GitHub";
}

/// <summary>A move whose outcome is not known yet (<see cref="FlightRow.MoveUnknown"/>).</summary>
public sealed record FlightMoveUnknown
{
    /// <summary>The node the flight was sent to, by its machine prefix.</summary>
    public required string To { get; init; }

    /// <summary>The node's endpoint, which names it where its prefix is not known and tells which peer to ask.</summary>
    public required string Endpoint { get; init; }

    /// <summary>When the hand-over was sent; the node does not call the flight not taken before the settling time has passed since.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>True when the move was a reboot's (#916): a flight the other node turns out not to hold simply flies on here, with no failure and no card. Null otherwise; optional on the wire.</summary>
    public bool? Reboot { get; init; }
}

/// <summary>Where a flight this node handed over went (<see cref="FlightRow.MovedTo"/>).</summary>
public sealed record FlightMovedTo
{
    /// <summary>The node that took it, by its machine prefix (<c>DE1</c>).</summary>
    public required string To { get; init; }

    /// <summary>The last leg done on this node's plane, in the flight's order; null when none was done yet.</summary>
    public string? AfterLeg { get; init; }

    /// <summary>When the other node confirmed it had taken the flight.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>How a client says it, in one place: <c>moved to DE1 after leg parser</c>.</summary>
    public string Text => AfterLeg is { Length: > 0 } ? $"moved to {To} after leg {AfterLeg}" : $"moved to {To}";
}

/// <summary>Where a flight that moved between nodes came from (<see cref="FlightRow.MovedFrom"/>).</summary>
public sealed record FlightMoved
{
    /// <summary>The node that handed it over, by its machine prefix (<c>SE1</c>).</summary>
    public required string From { get; init; }

    /// <summary>The last leg done on that node's plane, in the flight's order; null when none was done yet.</summary>
    public string? AfterLeg { get; init; }

    /// <summary>When this node took the flight over.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>
    /// True when this node took the flight over from <see cref="From"/> while that node was down, without its hand-over (<c>flight adopt</c>, #894):
    /// the node that comes back can tell an adoption from a hand-over. False for a hand-over, and for a row written before the flag existed.
    /// </summary>
    public bool Adopted { get; init; }

    /// <summary>How a client says it, in one place: <c>moved from SE1 after leg parser</c>, or <c>adopted from SE1</c> for an adoption.</summary>
    public string Text => Adopted
        ? $"adopted from {From}"
        : AfterLeg is { Length: > 0 } ? $"moved from {From} after leg {AfterLeg}" : $"moved from {From}";
}

/// <summary>
/// A package a flight waits for on nuget.org, because the flight it connects from landed with a release of it: any version of
/// <see cref="Line"/> (<c>MAJOR.MINOR</c>) newer than <see cref="Above"/>, fetchable as its .nupkg.
/// </summary>
public sealed record PackageWait
{
    /// <summary>The package id, as its project names it.</summary>
    public required string Id { get; init; }

    /// <summary>The <c>MAJOR.MINOR</c> the producer releases (its <c>VersionMajorMinor</c> at the merged head).</summary>
    public required string Line { get; init; }

    /// <summary>
    /// The latest version published within <see cref="Line"/> when the producer landed, when the producer did not bump the line
    /// (so its release is the next one after it); null when it did, or when the line had no version yet: any version of the
    /// line will do.
    /// </summary>
    public string? Above { get; init; }

    /// <summary>The code of the flight whose land it is.</summary>
    public required string Producer { get; init; }

    /// <summary>When the producer landed.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>The commit the producer's PR merged as, whose publish run the node reads; null when GitHub did not say.</summary>
    public string? Commit { get; init; }

    /// <summary>
    /// The name of the producer's workflow that pushes its packages on a push to main (its <c>name:</c>, or its path when it has
    /// none: what GitHub calls its runs), whose run on <see cref="Commit"/> is the publish run; null when not known.
    /// </summary>
    public string? Workflow { get; init; }

    /// <summary>Whether a card has said the package is late: one per wait, never a second.</summary>
    public bool Escalated { get; init; }

    /// <summary>
    /// The version a restore asked for, for the wait of a leg held by one (<see cref="LegRow.Hold"/>): a version of
    /// <see cref="Line"/> at least this one is what is waited for. Null for a flight's wait, which waits for a version above
    /// <see cref="Above"/>.
    /// </summary>
    public string? Wanted { get; init; }

    /// <summary>The <see cref="Producer"/> of a leg's hold that no flight, release or sibling clone is known to publish: only nuget.org is watched.</summary>
    public const string NoProducer = "nuget.org";

    /// <summary>Whether no producer is known for this wait (<see cref="NoProducer"/>): there is no publish run to look for.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasNoProducer => string.Equals(Producer, NoProducer, StringComparison.Ordinal) && Commit is null && RepoPath is null;

    /// <summary>The producer's clone, for a producer that is a repo and no flight (<see cref="Producer"/> is then its name); null otherwise.</summary>
    public string? RepoPath { get; init; }
}

/// <summary>
/// A follow-up a flight recorded in another repo (PIL1340): the issue opened there, and the flight made for it once there is one. Stored on
/// <see cref="FlightRow.RepoFollowUps"/>.
/// </summary>
public sealed record CrossRepoFollowUp
{
    /// <summary>The repo as <c>owner/name</c>.</summary>
    public required string Repo { get; init; }

    /// <summary>The number of the issue opened in <see cref="Repo"/>.</summary>
    public required int Issue { get; init; }

    public required string Title { get; init; }

    /// <summary>Whether the filing flight waits for the other repo's release of the change as a published package (<c>--package</c>): the follow-up's flight is then made when it is recorded and the filing flight is connected to it, as its consumer. Otherwise the follow-up's flight is made when the filing flight lands.</summary>
    public bool Package { get; init; }

    /// <summary>The code of the flight made for the issue; null while none is.</summary>
    public string? Flight { get; init; }

    /// <summary>
    /// The review point it was filed for (its key, <c>R1.6</c>), given with <c>--point</c> or named alone in its title or body; null for one that is no point's.
    /// A second follow-up for the point is answered with this one, and the merge links the point here instead of filing it again (pilot #1507).
    /// </summary>
    public string? Point { get; init; }

    /// <summary>The node that flight flies on; null while there is none.</summary>
    public string? Node { get; init; }

    /// <summary>
    /// The code of the flight whose follow-up this is, for a row the node recorded itself (pilot #1718): when a flight made for a <c>--package</c> follow-up
    /// lands having follow-ups of its own, the waiting flight records each as a <c>--package</c> wait that came via it. Null for one a person or worker filed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Via { get; init; }

    /// <summary>When the issue was opened.</summary>
    public DateTimeOffset At { get; init; }

    /// <summary>Why the last try at making its flight failed; null when none failed or the flight exists.</summary>
    public string? Problem { get; init; }

    /// <summary>When the node saw the follow-up's flight landed (here, or reported by a peer, or archived); null until then. The one source of "landed" for the restart of a failed leg and the leg view (pilot #1718).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Landed { get; init; }

    /// <summary>
    /// When the node's sweep looked at the filing flight's failed legs for this landing, once every follow-up had landed; null until then. It marks
    /// the look, not a restart: it is set whether or not a leg qualified to go round, and keeps the restart to once per landing (pilot #1718). Whether
    /// a leg was in fact sent round is its own latest go-around's (<see cref="FollowUpWait.Restarted"/>).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Resumed { get; init; }

    /// <summary>
    /// Why no flight will be made for it (pilot #2089: its repo has no PILOT.md), so it is a plain issue: nothing makes, waits for or asks about its
    /// flight. Null otherwise. A row marked so stays so: once the repo has its PILOT.md, a person flies the issue.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NoFlight { get; init; }

    /// <summary>The one line status and the PR body show: the issue, its title, its flight (or that there is none yet, or will be none) and whether the package is needed.</summary>
    public string Line() => NoFlight is { Length: > 0 } never && Flight is not { Length: > 0 }
        ? $"{Repo}#{Issue}: {Title} (a plain issue, no flight will be made: {never}{(Via is { Length: > 0 } from ? $", via {from}" : "")})"
        : $"{Repo}#{Issue}: {Title} ({(Flight is { Length: > 0 } f ? $"flight {f}{(Node is { Length: > 0 } n ? $" on {n}" : "")}{(Problem is { Length: > 0 } fp ? $"; not connected: {fp}" : "")}" : $"no flight yet{(Problem is { Length: > 0 } p ? $"; last try: {p}" : "")}")}{(Package ? ", this flight waits for its package" : ", made at land")}{(Via is { Length: > 0 } via ? $", via {via}" : "")})";
}

/// <summary>A producer's package a connected consumer now takes: the version the node found on nuget.org when the consumer's wait was met.</summary>
public sealed record PackagePin
{
    /// <summary>The package id.</summary>
    public required string Id { get; init; }

    /// <summary>The version found on nuget.org, which the consumer's pin is bumped to.</summary>
    public required string Version { get; init; }

    /// <summary>The code of the producer flight (or the producer repo's name).</summary>
    public required string Producer { get; init; }
}

/// <summary>
/// Where a flight is, in one word, read from the node's answer (its <see cref="FlightRow"/> and <see cref="LegRow"/>s) by
/// <see cref="FlightPhases.Of"/>. The one model the Flights header, the map, Home and <c>pilot status</c> read, so they cannot disagree.
/// The order of precedence, first match wins, is written once on <see cref="FlightPhases.Of"/>.
/// </summary>
public enum FlightPhase
{
    /// <summary>Its work is in (<see cref="FlightState.Landed"/>).</summary>
    Landed,

    /// <summary>The owner's hold is on it (<see cref="FlightRow.OnHold"/>): nobody flies it until the release.</summary>
    OnHold,

    /// <summary>A flight it connects from has not landed yet (<see cref="FlightState.Held"/>).</summary>
    Held,

    /// <summary>Its PR conflicts with its base: the review's label override says <c>pilot: conflicts</c>.</summary>
    Conflicts,

    /// <summary>A leg failed and no leg flies now.</summary>
    Failed,

    /// <summary>It waits for admission (<see cref="FlightRow.Queued"/>, or its first planned leg's <see cref="LegRow.Queued"/> with no leg flying); not flying yet.</summary>
    Queued,

    /// <summary>
    /// Its review's verdict is in (changes, or a pass with notes) and a leg making them is under way or planned: the PR's <c>pilot: fixing</c>
    /// label (#1436).
    /// </summary>
    MakingChanges,

    /// <summary>A worker flies one of its legs.</summary>
    Flying,

    /// <summary>It is in the flying state, no leg flies and legs are left (or none is planned yet): the node picks the next one.</summary>
    BetweenLegs,
}

/// <summary>Reads a <see cref="FlightPhase"/> off a flight and its legs.</summary>
public static class FlightPhases
{
    /// <summary>
    /// The flight's phase. Precedence, first match wins: Landed, OnHold, Held, Conflicts (the review's label override says conflicts),
    /// then by its legs: a leg Flying (MakingChanges when its review has a verdict, changes or passed, else Flying), Failed (a leg Failed),
    /// Queued (see <see cref="QueuedWhy"/>), MakingChanges (a verdict with a leg Planned), else BetweenLegs. A verdict with a leg left is
    /// the review's fixes being made, which the PR's label says as <c>pilot: fixing</c> by the same rule (#1436).
    /// <paramref name="legs"/> may hold other flights' legs, or none: a flight whose row says it queues is Queued without them.
    /// </summary>
    public static FlightPhase Of(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.State == FlightState.Landed)
        {
            return FlightPhase.Landed;
        }
        if (flight.OnHold is not null)
        {
            return FlightPhase.OnHold;
        }
        if (flight.State == FlightState.Held)
        {
            return FlightPhase.Held;
        }
        if (flight.Review?.LabelOverride is { } over && over.Contains("conflict", StringComparison.OrdinalIgnoreCase))
        {
            return FlightPhase.Conflicts;
        }
        var own = legs.Where(l => l.Flight == flight.Code).ToList();
        var changes = flight.Review?.State is ReviewState.Changes or ReviewState.Passed;
        // A pass does not count a leg already flying when it was given: a PR review's approve passes the flight over a fix round under way (PIL483).
        bool Fixing(LegRow leg) => flight.Review?.State != ReviewState.Passed || flight.Review.FinishedAt is not { } verdict || leg.StartedAt is not { } started || started >= verdict;
        if (own.Any(l => l.State == LegState.Flying))
        {
            return changes && own.Any(l => l.State == LegState.Flying && Fixing(l)) ? FlightPhase.MakingChanges : FlightPhase.Flying;
        }
        // A failed leg with a go-around stored (#1993) goes round again: the flight is not failed.
        if (own.Any(l => l.State == LegState.Failed && l.PendingRound is null))
        {
            return FlightPhase.Failed;
        }
        if (QueuedWhy(flight, own) is not null)
        {
            return FlightPhase.Queued;
        }
        return changes && own.Any(l => l.State == LegState.Planned) ? FlightPhase.MakingChanges : FlightPhase.BetweenLegs;
    }

    /// <summary>
    /// Why the flight waits for admission: its own <see cref="FlightRow.Queued"/>, else the first planned leg's <see cref="LegRow.Queued"/>;
    /// null when a leg flies, the flight landed, is held or on hold, or nothing queues it. It is the reason only, not the phase: a flight
    /// in conflict or with a failed leg can have one and still not be <see cref="FlightPhase.Queued"/>, so a caller that says "queued"
    /// asks <see cref="Of"/> first (as <c>pilot status</c> does). <see cref="QueuedFlight.Of"/> is wider still (held and on-hold rows too).
    /// </summary>
    public static string? QueuedWhy(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.State is FlightState.Landed or FlightState.Held || flight.OnHold is not null)
        {
            return null;
        }
        var own = legs.Where(l => l.Flight == flight.Code).ToList();
        return own.Any(l => l.State == LegState.Flying) ? null
            : flight.Queued ?? own.Where(l => l.State == LegState.Planned && l.Queued is not null).OrderBy(l => l.Order).Select(l => l.Queued).FirstOrDefault();
    }

    /// <summary>How often the node rewrites a queued row that has not changed (PIL1749): a wait older than twice this has stopped being asked.</summary>
    public static readonly TimeSpan QueuedRefresh = TimeSpan.FromMinutes(5);

    /// <summary>PIL1749: the time of the queued reason <see cref="QueuedWhy"/> returns (the flight's own, else its first queued planned leg's); null when none.</summary>
    public static DateTimeOffset? QueuedAtOf(FlightRow flight, IEnumerable<LegRow> legs)
    {
        if (flight.Queued is not null)
        {
            return flight.QueuedAt;
        }
        return legs.Where(l => l.Flight == flight.Code && l.State == LegState.Planned && l.Queued is not null).OrderBy(l => l.Order).Select(l => l.QueuedAt).FirstOrDefault();
    }

    /// <summary>
    /// PIL1749: a queued reason with when the node last asked: <c>why (as of 08:43)</c>, the date too when it is not today, and
    /// <c>why (as of 05:46, not asked since)</c> once the time is older than twice <see cref="QueuedRefresh"/>. No time (a row from before it): the reason alone.
    /// </summary>
    public static string WithAsOf(string why, DateTimeOffset? askedAt, TimeZoneInfo zone, DateTimeOffset now) =>
        AsOfNote(askedAt, zone, now) is { } note ? $"{why} ({note})" : why;

    /// <summary>PIL1749: the time part of <see cref="WithAsOf"/> alone (<c>as of 08:43</c>, <c>as of 05:46, not asked since</c>); null when there is no time.</summary>
    public static string? AsOfNote(DateTimeOffset? askedAt, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (askedAt is not { } at)
        {
            return null;
        }
        var local = TimeZoneInfo.ConvertTime(at, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        var text = local.ToString(local.Date == today ? "HH:mm" : "yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return now - at > QueuedRefresh * 2 ? $"as of {text}, not asked since" : $"as of {text}";
    }
}

/// <summary>What a held flight waits for, in one place for every client's <c>held, waiting for …</c>.</summary>
public static class FlightWaiting
{
    /// <summary>What a landed flight's branch came to (<c>branch flight/x1 merged at 1a2b3c4d, deleted 2026-11-16</c>), for pilot status and the flight's detail; null when nothing was recorded.</summary>
    public static string? BranchText(FlightRow flight)
    {
        var merged = flight.LandedHead is { Length: > 0 } head ? $" merged at {(head.Length > 8 ? head[..8] : head)}" : "";
        var fate = flight.BranchDeletedAt is { } at ? $", deleted {at.ToUniversalTime():yyyy-MM-dd}"
            : flight.BranchKept is { Length: > 0 } kept ? $", kept: {kept}" : "";
        return merged.Length == 0 && fate.Length == 0 ? null : $"branch {flight.Branch}{merged}{fate}";
    }

    /// <summary>
    /// What a flight in a holding pattern says in place of its merge stage (<c>holding: the watchtower is making the review's small fixes</c>); null
    /// when it is not holding. A flight whose CI stop (no progress, red too long, a self-made trigger) stopped its pushes says that first, naming its card (<paramref name="capCard"/>) where the
    /// caller has it (#1529: TIA2576 read "holding: the review-notes-2 leg is making the review's fixes" for a done leg while its pushes waited on
    /// TIA2576c7, and a watcher took it for a stuck flight).
    /// </summary>
    public static string? HoldingText(FlightRow flight, string? capCard = null) =>
        flight.Ci?.CappedWhy is { } capped ? $"stopped: CI ({capped}){(capCard is null ? "" : $", card {capCard}")}: pushes wait for your answer"
        : flight.Holding is { } holding ? $"holding: {holding.Reason}"
        : flight.InvestigatorHold is { Length: > 0 } looking ? $"held: an investigator is looking at {looking}"
        : null;

    /// <summary>The longest a planner's question or evidence runs in a status line; the card and the flight's record hold it whole.</summary>
    public const int PlannerAsksCut = 140;

    /// <summary>
    /// What a flight with no legs whose planner waits on the person says (#1929): <c>its planner asks you: which API?</c>, or
    /// <c>its planner found nothing to plan: done in #12; withdraw it or plan it again</c>, or for a flight that waits for a fix PR (#2167)
    /// <c>its planner found the whole fix in the open PR #12 (commit 1a2b3c4): it waits for the merge</c>. Null when no question stands unanswered.
    /// </summary>
    public static string? PlannerAsksText(FlightRow flight)
    {
        if (flight.PlannerAsks is not { Answer: null } asks)
        {
            return null;
        }
        if (WaitsForFixPr(flight) && asks.FixPr is { } fix)
        {
            return $"its planner found the whole fix in the open {fix.Text()}: it waits for the merge";
        }
        var line = asks.Question.ReplaceLineEndings(" ");
        var cut = line.Length > PlannerAsksCut ? line[..(PlannerAsksCut - 3)] + "..." : line;
        return asks.NothingToPlan == true ? $"its planner found nothing to plan: {cut}; withdraw it or plan it again" : $"its planner asks you: {cut}";
    }

    /// <summary>Whether the flight waits for an open PR that holds its whole fix (#2167): its planner said so and the PR has not merged yet.</summary>
    public static bool WaitsForFixPr(FlightRow flight) => flight.PlannerAsks is { Answer: null, FixPr.MergedAs: null };

    /// <summary>The id of the open <see cref="CardKinds.CiCap"/> card about <paramref name="flight"/> among <paramref name="cards"/>, for <see cref="HoldingText"/>; null when none is open.</summary>
    public static string? CapCardOf(FlightRow flight, IEnumerable<CardRow> cards) =>
        cards.FirstOrDefault(c => c.State == CardState.Open && c.Kind == CardKinds.CiCap && c.Subject == Verbs.FlightTarget(flight.Code))?.Id;

    /// <summary>
    /// What a flight on the owner's hold says in a status line (<c>on hold by seb: waiting for the release</c>; from the label,
    /// <c>on hold by the label pilot: hold on #7 (seb: waiting for the release)</c>); null when it is not on hold.
    /// </summary>
    public static string? OnHoldText(FlightRow flight) => flight.OnHold is not { } hold ? null
        : hold is { FromLabel: true, Own: true } ? $"on hold by the label pilot: hold on {flight.Item.Display} and by {hold.By}: {hold.Reason}"
        // The label read from GitHub keeps who and why its newest hold comment named (#1130: they were on the row, not in the line).
        : hold.FromLabel == true ? $"on hold by the label pilot: hold on {flight.Item.Display}{(hold.Reason is { Length: > 0 } why && why != FlightOnHold.LabelReason ? $" ({hold.By}: {why})" : "")}"
        : hold.Own == true ? $"on hold by {hold.By} (this flight only): {hold.Reason}"
        : $"on hold by {hold.By}: {hold.Reason}";

    /// <summary>A wait as a status line says it: <c>Drawboard.Core 1.2 on nuget.org</c>.</summary>
    public static string Text(PackageWait wait) => $"{wait.Id} {wait.Line} on nuget.org";

    /// <summary>What a leg held for a package says: <c>holding: Drawboard.Core 1.2.7 not on nuget.org yet</c>.</summary>
    public static string HoldText(PackageWait wait) => $"holding: {wait.Id} {wait.Wanted ?? wait.Line} not on nuget.org yet";

    /// <summary>Where a leg is in a line of words: its state, or what it holds for (<c>holding for Drawboard.Core 1.2.7</c>).</summary>
    public static string LegState(LegRow leg) =>
        leg.PendingRound is not null ? "goes round again"
        : leg.Hold is { } hold ? $"holding for {hold.Id} {hold.Wanted ?? hold.Line}"
        : leg.Queued is { } queued && leg.State == Pilot.Contracts.LegState.Planned ? AdmissionReasons.Short(queued)
        : leg.HeldFinish is { } held && leg.State == Pilot.Contracts.LegState.Flying ? $"finish held until {held.Until.ToLocalTime():yyyy-MM-dd HH:mm}"
        : leg.Recheck is { Outcome: null } recheck && leg.State == Pilot.Contracts.LegState.Flying ? RecheckText(recheck)
        : leg.Wait is { } wait && leg.State == Pilot.Contracts.LegState.Flying ? WaitText(wait)
        : leg.State.ToString().ToLowerInvariant();

    /// <summary>What a leg whose finish reruns its check says: <c>rechecking since 14:30</c>.</summary>
    public static string RecheckText(LegRecheck recheck) =>
        recheck.Queued is { Length: > 0 } queued ? $"recheck queued ({queued})" : $"rechecking since {recheck.Since.ToLocalTime():HH:mm}";

    /// <summary>What a leg's worker waits on: <c>waiting for C:\x\done.txt</c>, or <c>waiting until 14:30</c> for a time alone.</summary>
    public static string WaitText(LegWait wait) =>
        wait.Path is { } path ? $"waiting for {path}, or until {wait.WakeAt.ToLocalTime():yyyy-MM-dd HH:mm}" : $"waiting until {wait.WakeAt.ToLocalTime():yyyy-MM-dd HH:mm}";

    /// <summary>
    /// Its connections, then its packages (each once), joined by a comma. A flight that has landed and left packages to wait
    /// for is no longer waited for itself: the package is what is awaited.
    /// </summary>
    public static string For(FlightRow flight) =>
        string.Join(", ", flight.Connections.Where(c => !flight.PackageWaits.Any(w => w.Producer == c))
            .Concat(flight.PeerConnections.Select(Text))
            .Concat(flight.PackageWaits.Select(Text).Distinct(StringComparer.Ordinal)));

    /// <summary>A wait for a flight of another node as a status line says it: <c>PIL294 on DE1</c>, with why that node could not be asked when it could not.</summary>
    public static string Text(PeerConnection wait) => wait.Note is { Length: > 0 } note ? $"{wait.Code} on {wait.Node} ({note})" : $"{wait.Code} on {wait.Node}";
}

/// <summary>A flight of another node a flight waits for: held until that node says it landed (or its PR merged).</summary>
public sealed record PeerConnection
{
    /// <summary>The code of the flight the other node flies.</summary>
    public required string Code { get; init; }

    /// <summary>The node that flies it, by its machine prefix.</summary>
    public required string Node { get; init; }

    /// <summary>When the wait began.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>
    /// Why the node's answer is not known, as of the last look (<c>it did not answer: connection refused</c>, <c>it lists no flight
    /// PIL294</c>); null while its answer is that the flight has not landed.
    /// </summary>
    public string? Note { get; init; }

    /// <summary>The waited-for flight's branch, so GitHub can be asked when its node cannot be (#753); null in a wait recorded before it was known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Branch { get; init; }

    /// <summary>The waited-for flight's PR number, when its node last said it had one (#753).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PullRequest { get; init; }

    /// <summary>The waited-for flight's issue number, when its node last said it had one (#753).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Issue { get; init; }

    /// <summary>
    /// The waited-for flight's repo as its row names it (<see cref="FlightRow.Repo"/>, the repo's folder name), so GitHub is asked in that repo and not in the held
    /// flight's (#1978); null in a wait recorded before it was known, which is asked in the held flight's repo.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Repo { get; init; }

    /// <summary>
    /// When the node of the waited-for flight was first found unreachable, kept on later failing looks and cleared when it answers (#753);
    /// null while it answers.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? UnreachableSince { get; init; }
}

/// <summary>An issue folded into a flight, and the flight it came from.</summary>
public sealed record FoldedIssue
{
    /// <summary>The issue's number, in the repo of the flight it was folded into.</summary>
    public required int Number { get; init; }

    /// <summary>The code of the flight that carried it before it was folded (now landed, marked folded into this one).</summary>
    public required string From { get; init; }
}

/// <summary>
/// A flight found to overlap another (<c>overlap flight/&lt;this&gt; &lt;other&gt; &lt;why…&gt;</c>), and what became of
/// it: pending while a card asks the controller, then <see cref="OverlapAnswer.Fold"/>, <see cref="OverlapAnswer.Connect"/> or
/// <see cref="OverlapAnswer.Separate"/> (planned in parallel).
/// </summary>
public sealed record OverlapRow
{
    /// <summary>The code of the flight it overlaps.</summary>
    public required string Other { get; init; }

    /// <summary>The node that flies the other flight when it is not this one (by machine prefix); null for a flight of this node.</summary>
    public string? Node { get; init; }

    /// <summary>The files both change, as the planner's <c>touches</c> said them; null when it did not say.</summary>
    public string[]? Files { get; init; }

    /// <summary>The leg whose end rang this overlap, because its diff changed a file the other does; null for a planner's ask.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AfterLeg { get; init; }

    /// <summary>
    /// The choice the planner leans to, as <c>touches</c> picked it (<c>fold</c> or <c>connect</c>): what the card's title says. Null
    /// when it did not say, which reads as connect.
    /// </summary>
    public string? Pick { get; init; }

    /// <summary>Why it looks like part of the other, as the planner said it.</summary>
    public required string Why { get; init; }

    public required OverlapAnswer Answer { get; init; }

    /// <summary>
    /// Set when the node answered the overlap itself and not the controller: <see cref="AnsweredByNodeConnected"/> (it connected the flight at a
    /// leg's end), <see cref="AnsweredByNodeLanded"/> (the other had landed, so there was nothing to wait for) or
    /// <see cref="AnsweredByNodeDismissed"/> (the card was dismissed without a choice). Null for the controller's answer,
    /// which is what the planner's brief says of every row that has no mark.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnsweredByNode { get; init; }

    /// <summary>The node connected the flight to the other itself, for an unforeseen overlap found at a leg's end.</summary>
    public const string AnsweredByNodeConnected = "connected";

    /// <summary>The node answered connect itself because the other flight had landed: there was nothing to wait for.</summary>
    public const string AnsweredByNodeLanded = "landed";

    /// <summary>The node answered plan in parallel itself because the controller dismissed the card of a planner's ask without choosing (#2083).</summary>
    public const string AnsweredByNodeDismissed = "dismissed";

    /// <summary>When it was asked, then when it was answered.</summary>
    public required DateTimeOffset At { get; init; }
}

/// <summary>What the controller answered to an overlap.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OverlapAnswer>))]
public enum OverlapAnswer
{
    /// <summary>A card asks; the flight's leg planning waits.</summary>
    [JsonStringEnumMemberName("pending")]
    Pending,

    /// <summary>The flight folds into the other.</summary>
    [JsonStringEnumMemberName("fold")]
    Fold,

    /// <summary>The flight is planned on its own, in parallel with the other; it connects to the other if it still depends on it.</summary>
    [JsonStringEnumMemberName("separate")]
    Separate,

    /// <summary>The flight is connected to the other (which may fly on another node): it holds until the other has landed.</summary>
    [JsonStringEnumMemberName("connect")]
    Connect,
}

/// <summary>
/// A flight's review: a fresh reviewer, <c>&lt;machine&gt;-&lt;flight&gt;-review</c>, reads the branch against every leg's
/// Done-when in the plane and says pass or changes. Only a pass offers the merge.
/// </summary>
public sealed record ReviewRow
{
    public required ReviewState State { get; init; }

    /// <summary>The reviewer's session name.</summary>
    public required string Reviewer { get; init; }

    /// <summary>
    /// Whether <paramref name="who"/> is this review's reviewer. Never for a row that reads <c>node</c>: the node once wrote its own
    /// name there for a review it recorded itself, so rows stored then name no session (PIL2154).
    /// </summary>
    public bool IsReviewer(string who) => Reviewer != FollowUpWait.NodeWho && string.Equals(Reviewer, who, StringComparison.Ordinal);

    /// <summary>Its background job, the first eight of its session id.</summary>
    public string? ReviewerJob { get; init; }

    /// <summary>What it found: its report on a pass, the changes it asks for otherwise.</summary>
    public string? Report { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? FinishedAt { get; init; }

    /// <summary>How deep the node chose to review (#74); null on a review started before it chose.</summary>
    public ReviewDepth? Depth { get; init; }

    /// <summary>The model the reviewer was started on; null on a review started before the node said.</summary>
    public string? Model { get; init; }

    /// <summary>Why that depth, in a few words ("usage at 88%"); said in the reviewer's brief and on the PR-ready card.</summary>
    public string? DepthWhy { get; init; }

    /// <summary>How many go-arounds the flight had flown when this review started (0 for the first); said in its pending status.</summary>
    public int GoAround { get; init; }

    /// <summary>
    /// The PR head the reviewer reads, as GitHub had it when the review started, and the commit the node's <c>pilot/review</c>
    /// status goes on whatever the branch has moved to since: a pass never carries over to code the reviewer never saw. Null
    /// on a review started before the node marked PRs.
    /// </summary>
    public string? ReviewedHead { get; init; }

    /// <summary>The state the node last set on the <c>pilot/review</c> status of <see cref="ReviewedHead"/>: pending, success or failure; null while none is set.</summary>
    public string? StatusState { get; init; }

    /// <summary>The <c>pilot:</c> label the node last set on the PR (<c>pilot: passed</c>); null while none is set.</summary>
    public string? Label { get; init; }

    /// <summary>
    /// The <c>pilot:</c> label the PR's own state calls for in place of the review's (<c>pilot: conflicts</c> while it conflicts
    /// with its base, <c>pilot: queued</c> in the merge queue), as the node's look at the PR last found it; null while the
    /// review's own label stands.
    /// </summary>
    public string? LabelOverride { get; init; }

    /// <summary>The page of the COMMENT review the node posted with the reviewer's report; null until it is posted.</summary>
    public string? ReviewUrl { get; init; }

    /// <summary>
    /// Why a write to GitHub is still to do (the status, the label or the review comment, as GitHub last refused it); null
    /// when what the node meant to set is set. The node tries again at its next look at the PR.
    /// </summary>
    public string? MarksWhy { get; init; }

    /// <summary>
    /// Set with a verdict that asks for changes, or passes with notes, and cleared once the worker of its fix is recorded or the node
    /// no longer brings that fix: the flight keeps its repo's turn meanwhile (pilot #2134, <see cref="QueuedFlight.FixDue"/>). Null otherwise.
    /// </summary>
    public bool? FixDue { get; init; }
}

/// <summary>How much reading a review gets: one light pass, today's standard, or a deep one with subagents checking claims.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReviewDepth>))]
public enum ReviewDepth
{
    [JsonStringEnumMemberName("light")]
    Light,

    [JsonStringEnumMemberName("standard")]
    Standard,

    [JsonStringEnumMemberName("deep")]
    Deep,
}

/// <summary>Where a review is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ReviewState>))]
public enum ReviewState
{
    [JsonStringEnumMemberName("reviewing")]
    Reviewing,

    [JsonStringEnumMemberName("passed")]
    Passed,

    /// <summary>It asks for changes: a go-around, or the controller's "ready anyway".</summary>
    [JsonStringEnumMemberName("changes")]
    Changes,
}

/// <summary>Where a flight is.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<FlightState>))]
public enum FlightState
{
    /// <summary>Its plane is ready and nothing holds it.</summary>
    [JsonStringEnumMemberName("flying")]
    Flying,

    /// <summary>A flight it connects from has not landed yet.</summary>
    [JsonStringEnumMemberName("held")]
    Held,

    /// <summary>Its work is in: its worktree is gone, its branch and code are kept.</summary>
    [JsonStringEnumMemberName("landed")]
    Landed,
}

/// <summary>One design a flight is built to (PIL1185): its id, the version recorded and the SHA-256 of that version's <c>prototype.json</c>.</summary>
public sealed record FlightDesignRow
{
    /// <summary>The design's id, <c>DSN-&lt;n&gt;</c>.</summary>
    public required string Id { get; init; }

    /// <summary>The version the flight builds to.</summary>
    public required int Version { get; init; }

    /// <summary>The SHA-256 (hex) of that version's <c>prototype.json</c>; null when it was not recorded.</summary>
    public string? Sha256 { get; init; }
}

/// <summary>A planner's question about a flight that has no legs (#1929), kept on <see cref="FlightRow.PlannerAsks"/> until it is answered or no longer stands.</summary>
public sealed record PlannerQuestion
{
    /// <summary>The row id of the planner session that asked.</summary>
    public required string Session { get; init; }

    /// <summary>What the planner said it needs.</summary>
    public required string Question { get; init; }

    /// <summary>When the planner reported it: one question is one report, so a later report is a new question.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The person's words, set by the plan-flight that answers; kept so an admission queue or a hold carries them to the planner that starts later. Null until answered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Answer { get; init; }

    /// <summary>True when this is not a question but the planner's report that the flight has nothing to plan (#1929); <see cref="Question"/> holds its evidence. Null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NothingToPlan { get; init; }

    /// <summary>
    /// The open PR a nothing-to-plan report says holds the whole fix (#2167): the flight waits for it to merge, with no card, no ring and no planner.
    /// Null otherwise. See <see cref="FlightWaiting.WaitsForFixPr"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FixPrWait? FixPr { get; init; }
}

/// <summary>The PR a flight waits for because it holds the flight's whole fix (#2167), kept on <see cref="PlannerQuestion.FixPr"/>.</summary>
public sealed record FixPrWait
{
    /// <summary>The PR's number in the flight's repo.</summary>
    public required int Number { get; init; }

    /// <summary>The commit of the PR the planner named as the fix, the full SHA where GitHub could say it; null when it named none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Commit { get; init; }

    /// <summary>The PR's address on GitHub.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Url { get; init; }

    /// <summary>When the flight began to wait for it.</summary>
    public required DateTimeOffset Since { get; init; }

    /// <summary>The merge commit once the PR merged; null while the flight waits.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MergedAs { get; init; }

    /// <summary>The PR as a line names it: <c>PR #12 (commit 1a2b3c4)</c>.</summary>
    public string Text() => Commit is { } commit ? $"PR #{Number} (commit {(commit.Length > 7 ? commit[..7] : commit)})" : $"PR #{Number}";
}

/// <summary>
/// Where a flight was placed and why (#255): the node it was made on, what it needed of that node, what gave it those needs, and the node the create was asked on
/// when that was another. <see cref="Text"/> is the one line every client shows.
/// </summary>
public sealed record FlightPlacement
{
    /// <summary>The <see cref="Source"/> of a flight placed by the person's <c>--on</c>.</summary>
    public const string OnOption = "--on";

    /// <summary>The <see cref="Source"/> of needs the person gave with <c>--needs</c>.</summary>
    public const string NeedsOption = "--needs";

    /// <summary>The <see cref="Source"/> of needs the repo's org property <c>pilot-needs</c> gave.</summary>
    public const string RepoProperty = "repo property pilot-needs";

    /// <summary>The <see cref="Source"/> of needs the issue's <c>pilot needs:</c> labels gave.</summary>
    public const string IssueLabel = "issue label";

    /// <summary>Where it was placed: the machine prefix of the node that made it.</summary>
    public required string Node { get; init; }

    /// <summary>What it needed of the node, each as <c>key</c> or <c>key=value</c>; empty for a flight placed by <c>--on</c> alone.</summary>
    public string[] Needs
    {
        get => field ?? [];
        init => field = value ?? [];
    }

    /// <summary>What gave the placement: <see cref="OnOption"/>, <see cref="NeedsOption"/>, <see cref="RepoProperty"/>, <see cref="IssueLabel"/>, or two of the last two joined by a comma.</summary>
    public required string Source { get; init; }

    /// <summary>The node the create was asked on when it was not <see cref="Node"/>; null when the same.</summary>
    public string? From { get; init; }

    /// <summary>When it was placed; null on a row that did not say.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>
    /// The line for every client: <c>placed on DE1: needs data/star-removal</c>, <c>placed on DE1: needs gpu (repo property pilot-needs)</c> or <c>placed on DE1 by --on</c>.
    /// Computed, so it never disagrees with the members.
    /// </summary>
    public string Text => Source == OnOption || Needs.Length == 0
        ? $"placed on {Node} by {Source}"
        : $"placed on {Node}: needs {string.Join(", ", Needs)}{(Source == NeedsOption ? "" : $" ({Source})")}";
}

