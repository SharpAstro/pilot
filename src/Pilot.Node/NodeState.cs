using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// The node's state and the one writer of it: the session rows, the notes, the numbered deltas and who is listening.
/// Every change goes through here, is numbered once, journaled (<see cref="INodeJournal"/>) and queued for every
/// client in the same order, so the stream, the journal and every client agree. Commands arrive here too
/// (<see cref="Execute"/>).
/// </summary>
/// <remarks>
/// This is the seam the store leg backs with files: it gives this class a journal that writes the data folder, and
/// the flights, legs and budgets it adds become more of the state held here and more kinds of delta.
/// </remarks>
public sealed partial class NodeState
{
    /// <summary>Where this says what it would have said on stderr: the node's log (pilot #416), nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>How many of the latest deltas the node holds for a client resuming with <c>since</c>.</summary>
    public const int DefaultRetainedDeltas = 256;

    private readonly Lock _gate = new Lock();
    private readonly INodeJournal _journal;
    private readonly TimeProvider _time;

    /// <summary>When each flight PR is read next (pilot #1293): shared by the PR checks' looks and by what the node itself does to a PR, which marks it due.</summary>
    internal Flights.PrPollSchedule PrPolls { get; }

    // How often the node itself wrote an issue's Priority field, per repo and issue (#1403): a Projects v2 field edit leaves the issue's updatedAt
    // alone, so the prime key of a flight on that issue carries this count, and the node's own write is read again at the next sweep.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string Repo, int Issue), int> _priorityWrites = new();

    /// <summary>The node wrote the Priority of issue <paramref name="issue"/> of <paramref name="repo"/> (a name or owner/name): a flight on it reads its issue again.</summary>
    internal void NotePriorityWritten(string repo, int issue) =>
        _priorityWrites.AddOrUpdate((ShortRepo(repo), issue), 1, (_, n) => n + 1);

    internal int PriorityWrites(string repo, int issue) => _priorityWrites.TryGetValue((ShortRepo(repo), issue), out var n) ? n : 0;

    private static string ShortRepo(string repo) => repo[(repo.LastIndexOfAny(['/', (char)92]) + 1)..].ToLowerInvariant();
    private readonly int _retainedDeltas;
    private readonly Dictionary<string, SessionRow> _sessions = new Dictionary<string, SessionRow>(StringComparer.Ordinal);
    private readonly List<NodeNote> _notes = [];
    private readonly Dictionary<string, FlightRow> _flights = new Dictionary<string, FlightRow>(StringComparer.Ordinal);
    private readonly Dictionary<(string Flight, string Name), LegRow> _legs = [];
    private readonly Dictionary<string, CardRow> _cards = new Dictionary<string, CardRow>(StringComparer.Ordinal);
    private UsageRow? _usage;
    private MachineRow? _machine;
    private AdmissionRow? _admission;
    private FollowUpsRow? _followUps;
    private PullRequestsRow? _pullRequests;
    private ReposRow? _repos;
    private NodeRow? _node;
    private readonly Dictionary<string, MergeRow> _merges = new Dictionary<string, MergeRow>(StringComparer.Ordinal);
    private readonly Dictionary<string, JobRow> _jobs = new Dictionary<string, JobRow>(StringComparer.Ordinal);
    private readonly Dictionary<string, PrReviewRow> _prReviews = new Dictionary<string, PrReviewRow>(StringComparer.OrdinalIgnoreCase);
    private IdeaRow[] _ideas = [];
    private IdeaMoveRow[] _ideaMoves = [];
    private MilestoneRow[] _milestones = [];
    private IssueRow[] _issues = [];
    private readonly Dictionary<string, SummaryRow> _summaries = new Dictionary<string, SummaryRow>(StringComparer.Ordinal);

    // The latest deltas, oldest first, serialised once: what a resuming client is sent, and what one on another machine is sent instead when that is something else.
    private readonly Queue<(long Seq, byte[] Json, byte[]? Elsewhere, string? Remotely)> _held = new Queue<(long Seq, byte[] Json, byte[]? Elsewhere, string? Remotely)>();
    private readonly List<INodeEventSink> _sinks = [];
    private long _seq;

    public NodeState(INodeJournal journal, TimeProvider time, int retainedDeltas = DefaultRetainedDeltas, GhBudget? budget = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(retainedDeltas, 1);
        _journal = journal;
        _time = time;
        PrPolls = new Flights.PrPollSchedule(time, budget ?? new GhBudget(time));
        _retainedDeltas = retainedDeltas;

        var history = journal.Load();
        Stream = history.Stream ?? Guid.NewGuid().ToString("N");
        if (history.Snapshot is { } snapshot)
        {
            Restore(snapshot);
        }
        // Only the last _retainedDeltas are kept by the hold, so only those are serialised.
        var replayed = history.Deltas;
        var firstHeld = Math.Max(0, replayed.Count - retainedDeltas);
        for (var i = 0; i < replayed.Count; i++)
        {
            var delta = replayed[i];
            ApplyToState(delta);
            _seq = delta.Seq;
            if (i >= firstHeld)
            {
                Hold(delta.Seq, Serialize(delta), ForElsewhere(delta), DeviceFor(delta));
            }
        }
        // A suggest-milestones the node stopped in the middle of (pilot #512): Claude's answer died with the process, so the mark becomes a note saying so.
        // Turned in memory, like the rechecks below; the next delta of the issues writes it out.
        if (_issues.Any(i => i.Suggesting is not null))
        {
            _issues = [.. _issues.Select(i => i.Suggesting is { } mark
                ? i with
                {
                    Suggesting = null,
                    Suggestion = new IssueSuggestion(
                        new ItemSuggestion(i.Number, i.Title, null, null, "", i.UpdatedAt, "the node restarted before Claude answered: suggest again"),
                        "", mark.AskedBy, time.GetUtcNow(), mark.Node)
                }
                : i)];
        }
        // The strays the stored machine row names are the previous node's reading, not this one's (pilot #943: SE1's status listed 154,
        // wininit and lsass among them, for minutes after a restart, while `pilot strays` said none): none until this node's sweep names any.
        // Turned in memory, as the rechecks below are, so a status read before the first sweep shows none.
        if (_machine is { Strays.Length: > 0 } stored)
        {
            _machine = stored with { Strays = [] };
        }
        MarkStoredPlaces();
        // A check a finish was rerunning died with the node that ran it (a bare process of that node, not a job): no leg comes
        // back from a restart still rechecking. Turned here, in memory, into an outcome saying so, which the leg watch tells the
        // worker (it was left waiting on the answer), so what the journal holds is never read as running.
        foreach (var key in _legs.Where(l => l.Value.Recheck is { Outcome: null }).Select(l => l.Key).ToList())
        {
            if (_legs[key].Recheck is not { } recheck)
            {
                continue;
            }
            var check = recheck.Check;
            // A rerun whose finish named who asked for it is finished by this node itself once it is up (the leg watch resumes it, pilot #819):
            // it keeps no outcome, for there is nothing for the worker to do, and carries on as rechecking. The check's job, whether queued,
            // still running or ended by a crash, is the finish's to attach to or to run afresh, so the job's state is not read here.
            if (recheck.By is { Length: > 0 })
            {
                _legs[key] = _legs[key] with { Recheck = recheck with { Resume = true } };
                continue;
            }
            // A check job still queued carries over the restart (the job runner puts it back in its place): say so, not that the rerun was lost.
            // One running with a process to follow carried over too, unless a crash ended it (then the next finish runs it afresh).
            var open = _jobs.Values.Where(j => j is { Kind: JobKind.Check, EndedAt: null } && j.Flight == key.Flight && j.Leg == key.Name).ToList();
            var outcome = open.Any(j => j.State == JobState.Queued) ? LegRecheck.CarriedOutcome(check)
                : open.Any(j => j is { State: JobState.Running, Pid: not null, ProcessStartedAt: not null }) ? LegRecheck.RunningCarriedOutcome(check)
                : LegRecheck.RestartedOutcome(check);
            _legs[key] = _legs[key] with { Recheck = recheck with { Outcome = outcome } };
        }

        // An answer to a card that was underway died with the node that ran it: no card comes back saying one is, so its buttons are
        // offered again (the choice never ran, or ran to what the card's own state shows). Turned here, in memory, as the check above is.
        foreach (var id in _cards.Where(c => c.Value.Answering is not null).Select(c => c.Key).ToList())
        {
            PutCard(_cards[id] with { Answering = null });
        }

        journal.SnapshotOutcome += OnSnapshotOutcome;
        if (history.Stream is null)
        {
            // A starting snapshot that cannot be made or kept is no reason to stay down: the journal holds every delta
            // that follows, and the card says why there is no snapshot yet.
            try
            {
                var started = SnapshotLocked();
                // No bytes: the journal streams a snapshot to its file itself, never built whole on the LOH (#794).
                _journal.Append(started, ReadOnlyMemory<byte>.Empty);
            }
            catch (Exception e)
            {
                OnSnapshotOutcome(e);
            }
        }
        ReportSnapshotOutcome();
    }

    /// <summary>The kind and subject of the card that says the store could not write its snapshot.</summary>
    public const string StoreCardKind = "store";
    public const string StoreCardSubject = "snapshot";

    // What the journal said of its last snapshot, held until the delta being published is done: the card it calls for is
    // itself a delta, and publishing it from inside the journal's own append would re-enter Publish.
    private bool _snapshotReported;
    private Exception? _snapshotError;

    private void OnSnapshotOutcome(Exception? error)
    {
        _snapshotReported = true;
        _snapshotError = error;
    }

    private void ReportSnapshotOutcome()
    {
        if (!_snapshotReported)
        {
            return;
        }

        var error = _snapshotError;
        _snapshotReported = false;
        _snapshotError = null;
        try
        {
            if (error is null)
            {
                CloseCardsAbout(StoreCardSubject, "written", StoreCardKind);
                return;
            }

            Error.WriteLine($"store: a snapshot could not be written, the journal is kept whole: {error.GetType().Name}: {error.Message}");
            RaiseCard(CardBin.ForYou, StoreCardKind, StoreCardSubject, "The store could not write its snapshot",
                $"{error.GetType().Name}: {error.Message}. Every change is still journaled and a restart loses nothing; the node tries again later.",
                [new CardChoice { Label = "I will fix it", Verb = Verbs.Dismiss, Target = "" }],
                summary: $"Fix the store's folder or disk: {error.Message.Split('\n')[0].Trim()}. Nothing is lost meanwhile; the node tries again later.");
        }
        catch (Exception e)
        {
            // A store that cannot record the card either has nothing more to say here: the log line stands.
            Error.WriteLine($"store: the card for a snapshot outcome could not be kept: {e.Message}");
        }
    }
}
