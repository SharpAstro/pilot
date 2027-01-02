using System.Reflection;
using System.Text;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>The store was written by a node whose <see cref="FileJournal.StoreContract"/> is newer than this build's, so this build leaves it alone.</summary>
public sealed class StoreTooNewException(string writerVersion, int storeContract, int ownContract)
    : Exception($"this store is from {writerVersion}; run that or newer")
{
    /// <summary>The version that wrote the store.</summary>
    public string WriterVersion { get; } = writerVersion;

    /// <summary>The store's contract, higher than <see cref="OwnContract"/>.</summary>
    public int StoreContract { get; } = storeContract;

    /// <summary>The contract of the build that refused.</summary>
    public int OwnContract { get; } = ownContract;
}

/// <summary>
/// The node's store: its events as JSON files in the data folder, so a restart picks up every record where the last
/// run left it, and the black box, one line per command saying who did what.
/// </summary>
/// <remarks>
/// <para>Three files, the node their only writer (its lock admits one node per data folder's socket), and a record of who wrote them:</para>
/// <list type="bullet">
/// <item><description><c>store.json</c>: the writer's version and <see cref="StoreContract"/>, written atomically on load and
/// with each snapshot. <see cref="Load"/> reads it first, and a contract above this build's is refused with a
/// <see cref="StoreTooNewException"/> before any file is read or written; a store without one is an older node's.</description></item>
/// <item><description><c>snapshot.json</c>: the state as of a sequence number, replaced whole and atomically (written
/// beside, then moved over), so a crash leaves the old one or the new one, never half of either.</description></item>
/// <item><description><c>journal.jsonl</c>: the deltas after that snapshot, one per line, appended and flushed as each
/// is made. A line a crash cut short is the last one, without its newline, and is dropped on load (the journal as it
/// was is kept beside it first, as <c>.cut-&lt;seq&gt;</c>). Any other line this build cannot read is a record written
/// by another build, never a cut: the load refuses and leaves the file as it is.</description></item>
/// <item><description><c>blackbox.jsonl</c>: one line per command result, kept whole, never compacted: when, who, the
/// verb and target, and what became of it.</description></item>
/// </list>
/// <para>Compaction folds the journal into a new snapshot once it holds <c>maxDeltas</c>. It first keeps
/// <c>journal.jsonl</c> and <c>snapshot.json</c> as <c>.bak-&lt;seq&gt;</c> (the last <see cref="KeptBackups"/> of each),
/// then writes the snapshot beside, fsyncs it and moves it into place, and only then empties the journal: a failure
/// before the move leaves the journal whole, and a crash between the move and the emptying leaves deltas the load skips
/// as already in the snapshot. A compaction that fails is not the append's failure (its delta is already journaled):
/// it is tried again after another <c>maxDeltas</c>, and <see cref="CompactionError"/> says why it failed. Each attempt
/// is told to <see cref="SnapshotOutcome"/> too, which is how <see cref="NodeState"/> rings a card. A starting snapshot
/// that cannot be written goes into the journal as its first line instead, which a load takes as the snapshot.</para>
/// </remarks>
public sealed class FileJournal : INodeJournal, IDisposable
{
    /// <summary>How many deltas the journal holds after its snapshot before compacting them into a new one.</summary>
    public const int DefaultMaxDeltas = 4096;

    /// <summary>How many <c>.bak-&lt;seq&gt;</c> copies of the journal, and of the snapshot, a compaction keeps.</summary>
    public const int KeptBackups = 3;

    /// <summary>
    /// Whether a durable write waits for the disk (<c>Flush(flushToDisk: true)</c>, FlushFileBuffers on Windows) before it goes on: always
    /// on the node. The test assembly turns it off once (pilot #1566): a compaction pays six of these waits, and on a hosted Windows
    /// runner whose disk stalled they took 16.8 s of a test that runs in about 1 s, with the CPU and the thread pool idle. What a test
    /// reads back is the same either way, as the OS cache holds every write; only a power cut, which no test makes, tells them apart.
    /// </summary>
    internal static bool DiskFlush { get; set; } = true;

    public const string SnapshotFile = "snapshot.json";
    public const string JournalFile = "journal.jsonl";
    public const string BlackBoxFile = "blackbox.jsonl";
    public const string DecisionsFile = "decisions.jsonl";
    public const string RecordFile = "store.json";

    /// <summary>
    /// The version of what the store holds. Bump it whenever a stored event or row gains a field, or a kind, that an
    /// older reader would drop on load: a node refuses a store whose contract is higher than its own (see
    /// <see cref="StoreTooNewException"/>) before it reads or rewrites a file, as a newer node's records survive an older
    /// node's compaction only by it never touching them. A change an older reader reads whole (a field it ignores and
    /// loses nothing by) needs no bump.
    /// </summary>
    /// <remarks>
    /// 2: <c>decisions.jsonl</c> and the <c>decision</c> event in the journal (#583). An older node would fail on that kind
    /// in <c>journal.jsonl</c> and would not know the file, so it must leave the store alone.
    /// 3: a session row with the role <c>fixer</c> and the optional <c>pr</c> and <c>fixRound</c> (PIL1008). An older node cannot read
    /// the role, and would drop the two fields when it compacts the snapshot.
    /// 4: the <c>flightArchived</c> event in the journal and the archive store, <c>archive/flights/&lt;code&gt;.json</c> (PIL1083). An older node
    /// would fail on that kind in <c>journal.jsonl</c>, and would show a flight archived by a newer one as gone for good.
    /// 5: the <c>flightWithdrawn</c> event in the journal (PIL1111). An older node would fail on that kind in <c>journal.jsonl</c>.
    /// 6: <c>passedBy</c> on a flight's review round (PIL1140). An older node would drop it when it compacts the snapshot, and the round
    /// would then read as the reviewer's own: its repeated report numbered twice, and its open points left out of the follow-up's pass anyway.
    /// 7: <c>fromDesign</c>, <c>fromDesignVersion</c> and <c>fromDesignSha256</c> on a flight (PIL1153). An older node would lose them when it compacts the snapshot,
    /// and the review would then no longer hold the flight to its design.
    /// 8: <c>designs</c> on a flight (PIL1185), every design it is built to. An older node would lose all but the first when it compacts the snapshot.
    /// 9: the <c>followUpsChanged</c> event in the journal (PIL1226). An older node would fail on that kind in <c>journal.jsonl</c>.
    /// 10: <c>followUpFlight</c> and <c>deferredFilings</c> on a flight, <c>deferredFilings</c> on a PR review row, and <c>reason</c> on a review point answer (#1226).
    /// Rounds also store the new answer words <c>deferred</c>, <c>not work</c> and <c>node's own</c>, which an older node reads as unknown.
    /// 11: <c>branchDeleteFailed</c> and <c>branchDeleteFailedAt</c> on a flight (PIL1265). An older node would lose them when it compacts the snapshot,
    /// and would then push the refused delete again at each sweep.
    /// 12: <c>aboutCard</c> on a card (PIL1290). An older node would drop it when it compacts the snapshot, and the card would no longer close with the card it is about.
    /// 13: a session row with the role <c>investigator</c> (PIL1285). An older node cannot read the role, and would fail on the snapshot.
    /// 14: <c>repoFollowUps</c> on a flight (PIL1340). An older node would drop it when it compacts the snapshot, and a second <c>pilot follow-up</c> of the same repo and title would
    /// open the issue again.
    /// 15: <c>postRetryAt</c> on a review (PIL1390). An older node would drop it when it compacts the snapshot, and the review whose post waited for GitHub's rate limit
    /// would sit reviewed with no card and no retry, never posted.
    /// Not bumped for <c>why</c> on a card choice (PIL1353): it is nullable, and an older node that drops it when it compacts the snapshot only loses the
    /// <c>--why</c> a refused command's Run button carries; the command still runs, so there is no reason to refuse the store.
    /// Not bumped for <c>fixUntouched</c> on a review round (PIL1371): it is nullable, and an older node that drops it when it compacts the snapshot only loses the
    /// record that a fix round touched none of the files its findings name, so the loop is judged on the other facts; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>fixPushes</c> on a review (PIL1734): nullable, and an older node that drops it when it compacts the snapshot only loses the count of fix rounds that pushed, so the cap card words the rounds with no push count again; nothing breaks.
    /// Not bumped for <c>fixUntouched</c> and <c>fixUntouchedHead</c> on a PR review (PIL1936): both nullable, and an older node that drops them when it compacts the snapshot only loses the
    /// read of whether a fixer's push touched the files its findings name, for the one review in flight, so that round is judged on the other facts; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>reviewNotesLegsAtCleanPass</c> on a flight (PIL1560): nullable, and an older node that drops it only counts the flight's review-notes legs for its life again, as before; nothing breaks.
    /// Not bumped for <c>held</c> on a job row (PIL1816): nullable, and an older node that drops it only loses the lines Node.Lib reported held when the job started; nothing breaks.
    /// Not bumped for <c>sleptFor</c> on a job row (#1889): defaulted to zero, and an older node that drops it only counts a sleep in a job's run time again, as before; nothing breaks.
    /// Not bumped for <c>githubAwaySince</c> on a flight (PIL1934): nullable, and an older node that drops it only loses the line "waiting for GitHub" until the next sweep stamps it again; nothing breaks.
    /// Not bumped for <c>hasPilotMd</c> on a repo status (PIL543): nullable, and an older node that drops it only loses the flag until its next read of the repo, so Set up is not offered meanwhile; nothing breaks.
    /// Not bumped for <c>queuedAt</c> on a flight and a leg (PIL1749): nullable, and an older node that drops it only loses the as-of time of a queued reason; nothing breaks.
    /// Not bumped for <c>admittedAt</c> on a flight (PIL1321): it is nullable, and an older node that drops it when it compacts the snapshot only loses the
    /// stop of the CI red clock after a queue wait, so the clock counts as it did before; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>suggestion</c> and <c>suggesting</c> on an issue row (pilot #512): both are nullable, and an older node that drops them when it compacts the snapshot only loses the kept milestone suggestions; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>releasedAt</c> on a flight (PIL1458): it is nullable, and an older node that drops it when it compacts the snapshot only loses where a released flight's
    /// stale clock starts, so it reads that flight from its creation as before; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>queuedSince</c> and <c>queuedBehind</c> on a flight (PIL1190): both are nullable, and an older node that drops them when it compacts the snapshot only loses
    /// the "planning queued behind X since T" line of <c>pilot status</c>, which falls back to the queued reason; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for pushedHead and pushedAt on a flight (#1407): both are nullable, and an older node that drops them when it compacts the snapshot only loses the
    /// evidence that a merge-queue removal predates the PR's head, so it judges a removal as it did before; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>removedNotes</c> on a flight's holding (#1408): it is nullable, and an older node that drops it when it compacts the snapshot only forgets which notes the
    /// owner took the review-notes leg out for, so the hold would plan that leg once more for them; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>heldFinish</c> on a leg (pilot #1414): it is nullable, and an older node that drops it when it compacts the snapshot only loses the
    /// node's hold of a finish GitHub's pause refused, so that worker's finish is not run for it; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>rounds</c> and <c>grounded</c> on a leg (#2172): defaulted to empty, and an older node that drops them when it compacts the snapshot only counts a leg's time flown from its current start, a hold included; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>investigatorHold</c> on a flight and <c>notHeldPoints</c> on a review round (pilot #1699): both are nullable, and an older node that drops them when it compacts the snapshot only forgets that a hold is on, or which points a re-review raised without holding.
    /// Not bumped for <c>via</c>, <c>landed</c> and <c>resumed</c> on a flight's follow-up (pilot #1718): all three are nullable, and an older node that drops them when it compacts the snapshot only loses the
    /// record that a failed leg was already sent round for a landing, so the sweep of a newer node may send it round once more after a downgrade and upgrade; nothing breaks, so there is no reason to refuse the store.
    /// Not bumped for <c>headSha</c> and <c>fork</c> on the PR row (pilot #270): both are nullable, and an older node that drops them only loses them until the next read.
    /// Not bumped for <c>closed</c> on the PR row (pilot #1820): an optional list, and an older node that drops it only loses the PRs merged or closed in the last 7 days until the next read.
    /// Not bumped for <c>process</c> on a card (PIL1884): it is nullable, and an older node that drops it when it compacts the snapshot only rings for the next arm of a chain again, as before.
    /// Not bumped for <c>doing</c> on a flight (pilot #1854): it is nullable, and an older node that drops it when it compacts the snapshot only loses the flight's one-line summary until it is written again; nothing breaks.
    /// Bumped to 16 for <c>kept</c> on a job row (pilot #653): an older node drops it when it compacts the snapshot, and would then count a kept job in the slots and the per-repo and heavy rules, ring for it as a runaway or slot hog, and cancel it with its owner when a session ends or a flight lands, so a night's training would die with its session. The wake members of <c>kept</c> (<c>WakeWhen</c>, <c>WakeFile</c>, <c>WokeLine</c>, <c>WokeAt</c>, <c>RestartTold</c>) ride that same bump: they are optional, and an older node that drops them only wakes again for a line it already woke for.
    /// Not bumped for <c>waitingFor</c> and <c>waitingSince</c> on a PR review row (pilot #1776): both are nullable, and an older node that drops them only forgets a wait, which its next sweep sees again (the six hours start over).
    /// Not bumped for <c>conflictTriedHead</c> and <c>fixingConflict</c> on a PR review row (pilot #1776): both are nullable too, and an older node that drops them only forgets that the merge of the base was tried at that head or that a conflict fixer was started, so its next sweep tries the merge again or starts a fixer once more; nothing breaks.
    /// Not bumped for <c>designReads</c> and <c>designAskedAt</c> on a PR review row (pilot #1855): both are nullable, and an older node that drops them when it compacts the snapshot only rings for a design question a round early, without the second read; nothing breaks.
    /// Not bumped for <c>slotsAuto</c> on a queued job row (PIL986): nullable, and an older node that drops it only shows the ceiling of auto as a count of slots until the row is made again; nothing breaks.
    /// Not bumped for <c>coresAverage</c> and <c>coresPeak</c> on a job row (PIL986): both are nullable, and an older node that drops them when it compacts the snapshot only loses the CPU history of past jobs, which the estimate of cores is made from; nothing breaks.
    /// Not bumped for <c>questions</c> and <c>questionsAction</c> on a card, nor <c>consequence</c>, <c>cost</c> and <c>recommended</c> on its choices (pilot #953, #955): all are nullable or false when missing, and
    /// an older node that drops them when it compacts the snapshot only shows the card as before (its buttons, no lines under them); the next write of the choices puts the lines on again, and nothing breaks.
    /// Bumped to 17 for <c>node</c> and <c>remoteId</c> on a job row (pilot #229): an older node drops them when it compacts the snapshot, and would then read a mirror row of a job that runs on another node as its own: it would start a queued mirror in the caller's folder, count it in its slots, or end a running one as lost at its next recovery.
    /// Bumped to 18 for <c>ci</c> on a job row (PIL987): a leg's check that runs on GitHub's CI is a row with no process, no log and no slot here. An older node drops
    /// <c>ci</c> when it compacts the snapshot, and would then read the row as a running local check: it would count it in its slots, show it as a local job, and end
    /// it as lost at its next recovery while the run goes on, with nothing to cancel it.
    /// Bumped to 19 for the <c>jobsRemoved</c> event (#2038) and <c>jobHighWater</c> on the snapshot: an older node cannot read the event, and one that dropped the high-water mark
    /// would give a job id again whose folder, log and kept row are on disk.
    /// Bumped to 20 for the <c>cardsRemoved</c> event (#2038) and <c>cardHighWater</c> and <c>flightCardHighWater</c> on the snapshot: an older node cannot read the event, and one that dropped the
    /// high-water marks would give a card id again that is on disk.
    /// Not bumped for <c>side</c> on a job row, <c>checkSide</c> and <c>checkUrl</c> on a leg, nor <c>side</c> on a leg's recheck (PIL987): all nullable, and an older node
    /// that drops them only loses the words of which side a check ran on and why, and the link to its CI run; nothing breaks.
    /// Not bumped for <c>ciWaitSince</c> and <c>ciWaitWhy</c> on a flight (PIL987): nullable, and an older node that drops them only loses the line "waits for CI" until
    /// the next sweep stamps it again; it pushes without the share, as it always did.
    /// Not bumped for <c>triggersStopped</c> and <c>triggersAllowed</c> on a flight's CI (PIL987): nullable, and an older node has no self-made trigger stop to read them.
    /// Not bumped for <c>githubReadAt</c> on a repo status (pilot #1503): nullable, and an older node that drops it only loses the restart seeding of the kept
    /// GitHub reads, so it reads those repos at its first pass, as it always did.
    /// Not bumped for <c>offHoldAt</c> on a flight (#1940): nullable, and an older node that drops it only counts a released hold's quiet time from its start again, so the holding-timeout card may ring early once; nothing breaks.
    /// Not bumped for <c>repo</c> on a peer wait (#1978): nullable, and an older node that drops it asks GitHub in the held flight's repo, as it did.
    /// Not bumped for <c>plannerAsks</c> on a flight (#1929): nullable, and an older node that drops it only replaces the planner again, as it did before.
    /// Not bumped for <c>fixStatedEnd</c> on a PR review row (pilot #2100): nullable, and an older node that drops it only raises the pr-fix-ended card or starts another fixer, as it did.
    /// Not bumped for <c>fixLeftSuperseded</c>, <c>fixEndedBefore</c> and <c>fixSuperseded</c> on a PR review row (pilot #2100): nullable, and an older node that drops them treats superseded work as any fixer's left work, as it did.
    /// Not bumped for <c>fixClaim</c> on a PR review row (pilot #2100): nullable, and an older node that drops it only starts the fixer the claim held, as it did.
    /// Not bumped for <c>fixThreadsSaid</c> on a PR review row (pilot #1970): nullable, and an older node that drops it only says a reply to a live fixer once more.
    /// Not bumped for placement on a flight (#255): nullable, and an older node that drops it only loses the line saying where and why the flight was placed.
    /// Not bumped for <c>progress</c> on a job row (#262): nullable, and an older node that drops it only loses the reading until the next step write.
    /// Not bumped for <c>queuePlace</c> on a flight (pilot #260): nullable, and an older node that drops it only loses the person's order inside a level; flights then go by level and age as before.
    /// Not bumped for <c>gitHubUrl</c> on a leg's artifact: nullable, and an older node that drops it only leaves the PR's captures as they were.
    /// Not bumped for <c>failing</c> on the repos row (#2090): nullable, and an older node that drops it only loses the line saying why the repos read is old, which a failing read says again.
    /// Not bumped for <c>decoded</c> and <c>notRead</c> on a job row's script review (pilot #2127): nullable, and an older node that drops them only loses the names of the decoded files and what was not read.
    /// Not bumped for <c>files</c> on a job row's script review (pilot #2128): nullable, and an older node checks no file against it anyway, so one that drops it only loses which file the review read.
    /// Not bumped for <c>refused</c> on a job row's script review (pilot #2107): nullable, and an older node that drops it keeps the first refused line, which the row holds apart.
    /// Not bumped for <c>outsideIdleCpuPercent</c> and <c>outsideBelowNormalCpuPercent</c> on the machine row (pilot #2156): nullable, and an older node that drops the two only counts all outside load again.
    /// Not bumped for <c>machine</c> on a job row: nullable, and an older node ends no job with the machine that asked for it, as before.
    /// Not bumped for <c>madeOn</c> on a leg's artifact: nullable, and an older node that drops it when it compacts the snapshot opens every artifact as one made here, as it did before there was a name; nothing breaks.
    /// Not bumped for <c>fixPr</c> on a planner question (pilot #2167): nullable, and an older node that drops it shows the wait as a nothing-to-plan report, whose card it never raised, so Plan again or Withdraw still end it.
    /// Not bumped for <c>given</c> on a flight's queue place (pilot #2188): nullable, and an older node that drops it ranks every placed flight ahead of the unplaced ones of its level, as before, and leaves places unmarked when it compacts the snapshot, which the next start of a newer node marks again from the decisions; nothing breaks.
    /// Not bumped for <c>peerWaiters</c> on the admission (pilot #2188): defaulted, and an older node that drops it only orders its flights by its own rows.
    /// Not bumped for <c>pausedBy</c>, <c>pausedWhy</c> and <c>pauseCarded</c> on a job row (pilot #2015): nullable, and an older node that drops them only loses who paused a job and why, and may raise its job-paused card once more.
    /// Not bumped for <c>repo</c> on a peer waiter (pilot #2255): nullable, the list is rewritten by every sweep, and an older node that drops it orders the peers' waiting flights as one repo's, as before; nothing breaks.
    /// Not bumped for <c>fixDue</c> on a review (pilot #2134): nullable, and an older node that drops it only gives the repo's turn by the queue's order between a verdict and its fix, as before; nothing breaks.
    /// Not bumped for <c>noFlight</c> on a flight's follow-up (pilot #2089): nullable, and an older node that drops it reads a follow-up with no flight yet and tries to make one, as it did before the rule.
    /// Not bumped for <c>fixerAdopted</c> and <c>fixRanSince</c> on a review and <c>afterFix</c> on a review round (pilot #2022, #2297): nullable, and an older node that drops them tends a resumed fixer as one it started and counts every review as after a fix round, as before; nothing breaks.
    /// Not bumped for <c>pointsFixerHead</c> on a review (pilot #2021): nullable, and an older node that drops it only may start one more fixer for a passed review's points at that head.
    /// Not bumped for <c>markLabel</c> and <c>markHead</c> on a review (pilot #2021): nullable, and an older node that drops them shows GitHub's words for the PR, as before; nothing breaks.
    /// 21: <c>raisedBy</c>, <c>held</c> and <c>settledBy</c> on a card row (pilot #2220; <c>settledBy</c> is nullable, and an older node that drops it leaves the card open): an older node that dropped <c>held</c> would leave a held card hidden in Handled for good, and one
    /// that dropped <c>raisedBy</c> would lose whose card it was.
    /// 22: the <c>prReviewsRemoved</c> event (#2280), which an older node cannot read.
    /// </remarks>
    public const int StoreContract = 22;

    private static readonly byte[] NewLine = "\n"u8.ToArray();

    private readonly string _folder;
    private readonly int _maxDeltas;
    private readonly string _version;
    private readonly int _contract;
    private readonly NodeMirror _mirror = new();
    private FileStream? _journal;
    private FileStream? _blackBox;
    private FileStream? _decisionsFile;
    private readonly List<DecisionRow> _decisions = [];
    private int _deltas;
    private int _compactAt;

    /// <param name="version">The running version, written to the store's record; the assembly's own by default.</param>
    /// <param name="contract">The store contract this build reads and writes; <see cref="StoreContract"/> by default, lower in a test of an older node.</param>
    public FileJournal(string folder, int maxDeltas = DefaultMaxDeltas, string? version = null, int contract = StoreContract)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDeltas, 1);
        _folder = folder;
        _maxDeltas = maxDeltas;
        _compactAt = maxDeltas;
        _version = version ?? RunningVersion;
        _contract = contract;
        Directory.CreateDirectory(folder);
    }

    /// <summary>This build's version, as it says of itself.</summary>
    public static string RunningVersion { get; } =
        typeof(FileJournal).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The folder the store's files are in.</summary>
    public string Folder => _folder;

    public string RecordPath => Path.Combine(_folder, RecordFile);

    public string SnapshotPath => Path.Combine(_folder, SnapshotFile);

    public string JournalPath => Path.Combine(_folder, JournalFile);

    public string BlackBoxPath => Path.Combine(_folder, BlackBoxFile);

    public string DecisionsPath => Path.Combine(_folder, DecisionsFile);

    /// <inheritdoc />
    public IReadOnlyList<DecisionRow> Decisions() => [.. _decisions];

    /// <summary>Test seam: run once a compaction's snapshot is written beside and fsynced, before it is moved into place.</summary>
    internal Action? BeforeSnapshotMove { get; set; }

    /// <summary>Why the last compaction failed, or null when it did not; the journal is whole either way.</summary>
    public Exception? CompactionError { get; private set; }

    /// <inheritdoc />
    public event Action<Exception?>? SnapshotOutcome;

    public NodeHistory Load()
    {
        // First of all: a store from a newer node is not read, let alone rewritten (a compaction would drop what this build cannot read).
        CheckRecord();

        SnapshotEvent? snapshot = null;
        if (File.Exists(SnapshotPath))
        {
            // Read from the file, not into one array first: a snapshot of tens of MB would go whole onto the large object heap (#794).
            using var file = new FileStream(SnapshotPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024);
            snapshot = JsonSerializer.Deserialize(file, PilotJsonContext.Default.NodeEvent) as SnapshotEvent
                ?? throw new InvalidDataException($"{SnapshotPath} holds no snapshot");
        }

        var deltas = new List<NodeEvent>();
        string? journalText = null;
        string? cutTail = null;
        if (File.Exists(JournalPath))
        {
            journalText = File.ReadAllText(JournalPath);
            // Split on newlines, so the last piece is what follows the last one: empty for a journal that ends whole, else
            // a line that was never ended, which is the only kind a crash cuts short.
            var lines = journalText.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].TrimEnd('\r');
                if (line.Length == 0)
                {
                    continue;
                }

                NodeEvent? delta = null;
                var readable = true;
                try
                {
                    delta = JsonSerializer.Deserialize(line, PilotJsonContext.Default.NodeEvent);
                }
                catch (JsonException)
                {
                    readable = false;
                }

                if (!readable || delta is null)
                {
                    if (i == lines.Length - 1)
                    {
                        // The line a crash cut short: only ever the last, since each is flushed whole before the next.
                        cutTail = lines[i];
                        break;
                    }

                    // Not a cut: more follows it, or it was ended whole. Most likely a kind or a field of a newer build, and
                    // dropping it would drop every record after it, so this build stops and the file stays as it is.
                    throw new InvalidDataException(
                        $"{JournalPath} line {i + 1} (after seq {(deltas.Count > 0 ? deltas[^1].Seq : snapshot?.Seq ?? 0)}) cannot be read by this build " +
                        "and is not a line cut short by a crash; it may be from a newer build, so the journal is left as it is");
                }

                // A starting snapshot that could not be written to its file stands in for it, as the journal's first line.
                if (delta is SnapshotEvent first && snapshot is null && deltas.Count == 0)
                {
                    snapshot = first;
                    continue;
                }

                // Deltas the snapshot already holds: the journal was not emptied after a compaction that wrote it.
                if (delta is SnapshotEvent ||(snapshot is not null && delta.Seq <= snapshot.Seq))
                {
                    continue;
                }
                if (deltas.Count > 0 ? delta.Seq != deltas[^1].Seq + 1 : snapshot is not null && delta.Seq != snapshot.Seq + 1)
                {
                    throw new InvalidDataException($"{JournalPath} skips from {(deltas.Count > 0 ? deltas[^1].Seq : snapshot?.Seq ?? 0)} to {delta.Seq}");
                }
                deltas.Add(delta);
            }
        }

        if (snapshot is not null)
        {
            _mirror.Apply(snapshot);
        }
        foreach (var delta in deltas)
        {
            _mirror.Apply(delta);
        }
        _deltas = deltas.Count;

        if (cutTail is not null && journalText is not null)
        {
            // Keep the journal as it was, then drop only the cut line: every whole line stays byte for byte as written.
            File.WriteAllText($"{JournalPath}.cut-{_mirror.Seq}", journalText);
            Replace(JournalPath, journalText[..^cutTail.Length]);
        }
        else if (journalText is { Length: > 0 } && journalText[^1] != '\n')
        {
            // A whole last line that was never ended: end it, so the next append starts on a line of its own.
            File.AppendAllText(JournalPath, "\n");
        }
        LoadDecisions();
        // Read whole, so this build may write: a store with no record (an older node's) is stamped with this one's.
        StampRecord();
        return new NodeHistory(snapshot?.Stream, snapshot, deltas);
    }

    /// <summary>Reads <c>decisions.jsonl</c> back, one decision a line; a last line a crash cut short is dropped, as the journal's is.</summary>
    private void LoadDecisions()
    {
        _decisions.Clear();
        if (!File.Exists(DecisionsPath))
        {
            return;
        }

        var text = File.ReadAllText(DecisionsPath);
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            DecisionRow? row = null;
            try
            {
                row = JsonSerializer.Deserialize(line, PilotJsonContext.Default.DecisionRow);
            }
            catch (JsonException) when (i == lines.Length - 1)
            {
                // The line a crash cut short, only ever the last.
            }

            if (row is null)
            {
                if (i == lines.Length - 1)
                {
                    Replace(DecisionsPath, text[..^lines[i].Length]);
                    break;
                }
                throw new InvalidDataException($"{DecisionsPath} line {i + 1} cannot be read by this build, so the file is left as it is");
            }
            _decisions.Add(row);
        }

        if (text.Length > 0 && text[^1] != '\n' && File.Exists(DecisionsPath) && File.ReadAllText(DecisionsPath) is { Length: > 0 } now && now[^1] != '\n')
        {
            File.AppendAllText(DecisionsPath, "\n");
        }
    }

    /// <summary>Throws <see cref="StoreTooNewException"/> when the record says a newer contract wrote the store; a missing record is an older store.</summary>
    private void CheckRecord()
    {
        if (!File.Exists(RecordPath))
        {
            return;
        }

        int contract;
        string writer;
        try
        {
            using var record = JsonDocument.Parse(File.ReadAllBytes(RecordPath));
            contract = record.RootElement.GetProperty("storeContract").GetInt32();
            writer = record.RootElement.TryGetProperty("version", out var v) && v.GetString() is { Length: > 0 } text ? text : "a newer node";
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            // Not one this build wrote: it cannot tell whose it is, so it leaves the store as it is.
            throw new InvalidDataException($"{RecordPath} cannot be read, so the store is left as it is", e);
        }

        if (contract > _contract)
        {
            throw new StoreTooNewException(writer, contract, _contract);
        }
    }

    /// <summary>Writes the record of who wrote the store, atomically.</summary>
    private void StampRecord()
    {
        var temp = RecordPath + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var json = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
            {
                json.WriteStartObject();
                json.WriteString("version", _version);
                json.WriteNumber("storeContract", _contract);
                json.WriteEndObject();
            }
            file.Flush(flushToDisk: DiskFlush);
        }
        AtomicFile.Replace(temp, RecordPath);
    }

    /// <remarks>
    /// The first event appended to a new store is the starting snapshot <see cref="NodeState"/> writes. A snapshot is
    /// serialised here, streamed to its file, and <paramref name="json"/> is not read for it: the node passes none, so a
    /// snapshot of tens of MB is never built whole as one array on the large object heap (#794).
    /// </remarks>
    public void Append(NodeEvent nodeEvent, ReadOnlyMemory<byte> json)
    {
        if (nodeEvent is SnapshotEvent snapshot)
        {
            _mirror.Apply(snapshot);
            try
            {
                // A journal that holds lines the snapshot does not (a store whose snapshot was lost): keep them before they are emptied.
                Backup(snapshot.Seq);
                WriteSnapshot(snapshot);
                RewriteJournal([]);
                CompactionError = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // The journal is the store until a snapshot is written, and a restart needs a snapshot to start from:
                // the starting one goes in as the journal's first line, which Load takes as the snapshot when the file has none.
                var kept = _journal ??= Open(JournalPath);
                JsonSerializer.Serialize<NodeEvent>(kept, snapshot, PilotJsonContext.Default.NodeEvent);
                kept.Write(NewLine);
                kept.Flush(flushToDisk: DiskFlush);
                CompactionError = e;
                SnapshotOutcome?.Invoke(e);
                return;
            }
            SnapshotOutcome?.Invoke(null);
            return;
        }

        var journal = _journal ??= Open(JournalPath);
        journal.Write(json.Span);
        journal.Write(NewLine);
        journal.Flush(flushToDisk: false);
        _mirror.Apply(nodeEvent);
        _deltas++;

        if (nodeEvent is CommandResultEvent result)
        {
            Record(result);
        }
        else if (nodeEvent is DecisionEvent decided)
        {
            Record(decided.Decision);
        }

        if (_deltas >= _compactAt)
        {
            // The delta is journaled, so the append has succeeded whatever becomes of the compaction: failing it here
            // would have the state number the next event again, and the journal would hold two of one seq.
            // Any failure counts, a snapshot that cannot be serialized as much as one that cannot be written: the journal is
            // still whole, and a restart reads it.
            try
            {
                Compact(nodeEvent.At);
            }
            catch (Exception e)
            {
                CompactionError = e;
                _compactAt = _deltas + _maxDeltas;
                SnapshotOutcome?.Invoke(e);
                return;
            }
            CompactionError = null;
            _compactAt = _maxDeltas;
            SnapshotOutcome?.Invoke(null);
        }
    }

    private void Compact(DateTimeOffset at)
    {
        var snapshot = new SnapshotEvent
        {
            Seq = _mirror.Seq,
            At = at,
            Stream = _mirror.Stream ?? throw new InvalidOperationException("the journal has no stream id yet: its mirror has seen no snapshot"),
            Sessions = [.. _mirror.Sessions.Values],
            Notes = [.. _mirror.Notes],
            Flights = [.. _mirror.Flights.Values],
            Legs = [.. _mirror.Legs.Values],
            Cards = [.. _mirror.Cards.Values],
            Usage = _mirror.Usage,
            Machine = _mirror.Machine,
            Admission = _mirror.Admission,
            Repos = _mirror.Repos,
            Node = _mirror.Node,
            Jobs = [.. _mirror.Jobs.Values],
            PrReviews = [.. _mirror.PrReviews.Values],
        };
        Backup(snapshot.Seq);
        WriteSnapshot(snapshot);
        // Only now, with the snapshot in place, does it hold what the journal does, and the journal may be emptied.
        RewriteJournal([]);
    }

    /// <summary>Keeps the journal and the snapshot as they are as <c>.bak-&lt;seq&gt;</c>, and only the last <see cref="KeptBackups"/> of each.</summary>
    private void Backup(long seq)
    {
        _journal?.Flush(flushToDisk: DiskFlush);
        foreach (var path in (string[])[JournalPath, SnapshotPath])
        {
            if (!File.Exists(path) || (path == JournalPath && new FileInfo(path).Length == 0))
            {
                continue;
            }

            // Opened to share with the journal's own writer, which is still open on it.
            using (var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var copy = new FileStream($"{path}.bak-{seq}", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                source.CopyTo(copy);
                copy.Flush(flushToDisk: DiskFlush);
            }

            var prefix = path + ".bak-";
            var surplus = Directory.EnumerateFiles(_folder, Path.GetFileName(prefix) + "*")
                .Select(f => (File: f, Seq: long.TryParse(f[prefix.Length..], out var n) ? n : -1))
                .Where(b => b.Seq >= 0)
                .OrderByDescending(b => b.Seq)
                .Skip(KeptBackups);
            foreach (var (file, _) in surplus.ToList())
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>One black-box line: the command's result as the stream sent it, with when it was.</summary>
    private void Record(CommandResultEvent result)
    {
        var box = _blackBox ??= Open(BlackBoxPath);
        var line = new BlackBoxLine
        {
            At = result.At,
            Seq = result.Seq,
            Who = result.Result.Who,
            Verb = result.Result.Verb,
            Target = result.Result.Target,
            Ok = result.Result.Ok,
            Way = result.Result.Way,
            Error = result.Result.Error,
            Autopilot = result.Result.Autopilot,
            Why = result.Result.Why,
            Waiting = result.Result.Waiting,
        };
        box.Write(JsonSerializer.SerializeToUtf8Bytes(line, PilotJsonContext.Default.BlackBoxLine));
        box.Write(NewLine);
        box.Flush(flushToDisk: false);
    }

    /// <summary>One line in <c>decisions.jsonl</c>, appended and flushed to disk: a decision is not to be lost to a crash.</summary>
    private void Record(DecisionRow decision)
    {
        var file = _decisionsFile ??= Open(DecisionsPath);
        file.Write(JsonSerializer.SerializeToUtf8Bytes(decision, PilotJsonContext.Default.DecisionRow));
        file.Write(NewLine);
        file.Flush(flushToDisk: DiskFlush);
        _decisions.Add(decision);
    }

    /// <summary>Writes <paramref name="snapshot"/> beside its file, streamed through the serializer's own small buffer, then moves it into place.</summary>
    private void WriteSnapshot(SnapshotEvent snapshot)
    {
        // Before the snapshot, so the record is never older than what it describes.
        StampRecord();
        var temp = SnapshotPath + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize<NodeEvent>(file, snapshot, PilotJsonContext.Default.NodeEvent);
            file.Flush(flushToDisk: DiskFlush);
        }
        BeforeSnapshotMove?.Invoke();
        AtomicFile.Replace(temp, SnapshotPath);
    }

    /// <summary>Replaces <paramref name="path"/> with <paramref name="text"/> atomically: written beside and fsynced, then moved over.</summary>
    private void Replace(string path, string text)
    {
        _journal?.Dispose();
        _journal = null;
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(new UTF8Encoding(false).GetBytes(text));
            file.Flush(flushToDisk: DiskFlush);
        }
        AtomicFile.Replace(temp, path);
    }

    private void RewriteJournal(IReadOnlyList<NodeEvent> deltas)
    {
        _journal?.Dispose();
        _journal = null;
        var temp = JournalPath + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            foreach (var delta in deltas)
            {
                JsonSerializer.Serialize(file, delta, PilotJsonContext.Default.NodeEvent);
                file.Write(NewLine);
            }
            file.Flush(flushToDisk: DiskFlush);
        }
        AtomicFile.Replace(temp, JournalPath);
        _deltas = deltas.Count;
    }

    private static FileStream Open(string path) =>
        new(path, FileMode.Append, FileAccess.Write, FileShare.Read);

    public void Dispose()
    {
        _journal?.Dispose();
        _blackBox?.Dispose();
        _decisionsFile?.Dispose();
    }
}
