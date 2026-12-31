using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>Names this run of numbers (<see cref="SnapshotEvent.Stream"/>); kept across restarts by a journal that keeps it.</summary>
    public string Stream { get; }

    /// <summary>The number of the last delta.</summary>
    public long Seq
    {
        get
        {
            lock (_gate)
            {
                return _seq;
            }
        }
    }

    /// <summary>How many clients are attached to the feed now (<see cref="Subscribe"/> not yet disposed, and not dropped for lagging).</summary>
    public int ClientsAttached
    {
        get
        {
            lock (_gate)
            {
                return _sinks.Count;
            }
        }
    }

    /// <summary>Everything a client shows, as of now.</summary>
    public SnapshotEvent Snapshot()
    {
        lock (_gate)
        {
            return SnapshotLocked();
        }
    }

    /// <summary>
    /// Starts <paramref name="sink"/> on the stream: first the deltas after <paramref name="since"/> when the node still
    /// holds them all and <paramref name="stream"/> (when given) is its own, else a snapshot; then every delta as it is
    /// made. Done under the lock, so nothing made in between is missed or sent twice. A sink whose reader is on another machine
    /// (<see cref="INodeEventSink.Elsewhere"/>) gets no card that is shown on this one only, in none of the three.
    /// </summary>
    /// <param name="scope"><see cref="SnapshotScopes.InPlay"/> sends a snapshot of what is in play only (<see cref="InPlaySnapshotLocked"/>); anything else the whole of a client's.</param>
    /// <param name="kind">The client's kind (<see cref="ClientKinds"/>), named in the log line of its snapshot.</param>
    /// <returns>What stops it: disposing removes the sink.</returns>
    public IDisposable Subscribe(long? since, string? stream, INodeEventSink sink, string? scope = null, string? kind = null)
    {
        lock (_gate)
        {
            if (DeltasSince(since, stream, sink) is { } deltas)
            {
                foreach (var json in deltas)
                {
                    sink.TryWrite(json);
                }
            }
            else
            {
                // As the rows, not as bytes: the event stream serialises it while it sends, a fragment at a time, so a
                // snapshot of tens of MB is never one array on the LOH nor one write into Kestrel's pinned blocks (#794).
                // A client's snapshot holds what a client can show (ClientSnapshotLocked), not the node's whole history.
                var building = System.Diagnostics.Stopwatch.StartNew();
                var inPlay = scope == SnapshotScopes.InPlay || sink.RemoteDevice is not null;
                var snapshot = inPlay ? InPlaySnapshotLocked(sink.Elsewhere) : ClientSnapshotLocked(sink.Elsewhere);
                snapshot = sink.RemoteDevice is not null ? Remotely(snapshot, sink.Machine) : snapshot;
                var builtMs = building.Elapsed.TotalMilliseconds;
                sink.TryWriteSnapshot(snapshot);
                StageLog?.Invoke($"client snapshot built in {builtMs:0.#} ms under the lock, client {ClientKinds.Parse(kind)}, scope {(inPlay ? SnapshotScopes.InPlay : SnapshotScopes.Full)}: {snapshot.Sessions?.Length ?? 0} sessions, {snapshot.Flights?.Length ?? 0} flights, {snapshot.Cards?.Length ?? 0} cards, {snapshot.Jobs?.Length ?? 0} jobs");
            }
            _sinks.Add(sink);
        }

        return new Subscription(this, sink);
    }

    /// <summary>The held deltas after <paramref name="since"/>, or null when a snapshot is what the client needs.</summary>
    private List<byte[]>? DeltasSince(long? since, string? stream, INodeEventSink sink)
    {
        // A number from another stream, from the future, or older than the oldest delta held means nothing here.
        if (since is not { } after || stream is { Length: > 0 } && stream != Stream || after < 0 || after > _seq)
        {
            return null;
        }
        var oldestHeld = _held.TryPeek(out var oldest) ? oldest.Seq : _seq + 1;
        if (after + 1 < oldestHeld)
        {
            return null;
        }

        var deltas = new List<byte[]>();
        foreach (var (seq, json, elsewhere, remotely) in _held)
        {
            if (seq > after)
            {
                deltas.Add(For(sink, seq, json, elsewhere, remotely));
            }
        }

        // More than the client's queue holds would overflow it before its sender starts: a snapshot is smaller.
        return deltas.Count < sink.Capacity ? deltas : null;
    }

    /// <summary>
    /// What a client on another machine is sent in the place of a change that is about a card shown on this one only (<see cref="CardRow.ThisMachineOnly"/>): that the card is gone, or that none is
    /// for what was decided on it and what came of a command on it, under the same number, so that its numbers run on without a gap. Null for every other change, which all clients are sent as it is.
    /// </summary>
    private byte[]? ForElsewhere(NodeEvent delta)
    {
        string[]? gone = delta switch
        {
            CardAddedEvent { Card: { ThisMachineOnly: true } added } => [added.Id],
            CardChangedEvent { Card: { ThisMachineOnly: true } changed } => [changed.Id],
            DecisionEvent { Decision.ThisMachineOnly: true } => [],
            // A refusal names what the card offers.
            CommandResultEvent { Result.Target: var target } when CardOfThisMachineOnly(target) is not null => [],
            _ => null,
        };
        return gone is null ? null : Serialize(new CardsRemovedEvent { Seq = delta.Seq, At = delta.At, Ids = gone });
    }

    // The change as this client is sent it. In the place of one that is not for it stands a message that says nothing, under the same number, so that its numbers run on without a gap.
    private byte[] For(INodeEventSink sink, long seq, byte[] json, byte[]? elsewhere, string? remotely)
    {
        // Without a card that is for this machine only, where its reader is on another one.
        var there = sink.Elsewhere ? elsewhere ?? json : json;
        if (sink.RemoteDevice is not { } device)
        {
            return there;
        }
        var its = remotely == EveryDeviceInPart ? InPart(there) : remotely is not null && (remotely == EveryDevice || remotely == device || remotely == JobsOf(sink.Machine)) ? there : null;
        return its ?? Serialize(new CardsRemovedEvent { Seq = seq, At = _time.GetUtcNow(), Ids = [] });
    }

    // The same change without what no device is told; null for a kind that nothing is said about here. Made as it is sent, since most nodes have no device.
    private static byte[]? InPart(byte[] json) => JsonSerializer.Deserialize(json, PilotJsonContext.Default.NodeEvent) switch
    {
        NodeChangedEvent node => Serialize(node with { Row = ForDevice(node.Row) }),
        SessionAddedEvent added => Serialize(added with { Session = ForDevice(added.Session) }),
        SessionChangedEvent changed => Serialize(changed with { Session = ForDevice(changed.Session) }),
        CardAddedEvent added => Serialize(added with { Card = ForDevice(added.Card) }),
        CardChangedEvent changed => Serialize(changed with { Card = ForDevice(changed.Card) }),
        _ => null,
    };

    /// <summary>What a device that is connected remotely is told of the node's row: a list of what it is, so what is new there is not told until somebody puts it here. Not whose account it is, nor its SSH connections.</summary>
    internal static NodeRow ForDevice(NodeRow row) => new() { Maintenance = row.Maintenance, Autopilot = row.Autopilot, AcceptsFleetFlights = row.AcceptsFleetFlights, Watchtower = row.Watchtower };

    /// <summary>What it is told of a session: all but the account that it runs on.</summary>
    internal static SessionRow ForDevice(SessionRow row) => row with { Account = null };

    /// <summary>What it is told of a card: all but the key by which the node knows it again, which nobody reads and which can say whose account the card is about.</summary>
    internal static CardRow ForDevice(CardRow card) => card with { Cause = null };

    // For the device with that key, in a form that no device's name has.
    private static string JobsOf(string? machine) => $"jobs of\n{machine}";

    /// <summary>Whether a device that is connected remotely is sent <paramref name="delta"/>: a list of what it is, so a new kind of change is not until somebody puts it here.</summary>
    internal static bool IsSentRemotely(NodeEvent delta) => delta is SessionAddedEvent or SessionChangedEvent or SessionRemovedEvent
        or FlightAddedEvent or FlightChangedEvent or FlightArchivedEvent or FlightWithdrawnEvent or LegAddedEvent or LegChangedEvent or LegRemovedEvent
        or CardAddedEvent or CardChangedEvent or CardsRemovedEvent or MergeAddedEvent or MergeChangedEvent or MergeRemovedEvent or PrReviewAddedEvent or PrReviewChangedEvent
        or DecisionEvent or ChatChangedEvent or NodeChangedEvent;

    private const string EveryDevice = "*";

    // Every one too, but not all that the row says (InPart).
    private const string EveryDeviceInPart = "* in part";

    // Which device a change is for that is connected remotely: every one, none, or the one whose command it is that came to something, or whose job, as those say what was asked for.
    private static string? DeviceFor(NodeEvent delta) => delta switch
    {
        NodeChangedEvent or SessionAddedEvent { Session.Account: not null } or SessionChangedEvent { Session.Account: not null }
            or CardAddedEvent { Card.Cause: not null } or CardChangedEvent { Card.Cause: not null } => EveryDeviceInPart,
        _ when IsSentRemotely(delta) => EveryDevice,
        CommandResultEvent { Result.Who: var who } when RemoteWho.TryRead(who, out var device) => device,
        JobAddedEvent { Job.Machine: { Length: > 0 } machine } => JobsOf(machine),
        JobChangedEvent { Job.Machine: { Length: > 0 } machine } => JobsOf(machine),
        _ => null,
    };

    // The same of a snapshot: no jobs with their command lines but the device's own, no notes, no repos and their issues, nothing of the account nor of the SSH connections.
    private static SnapshotEvent Remotely(SnapshotEvent whole, string? machine) => new()
    {
        Jobs = [.. whole.Jobs.Where(job => Remote.RemoteRules.IsOf(job, machine))],
        Seq = whole.Seq, At = whole.At, Stream = whole.Stream, Notes = [], Sessions = [.. whole.Sessions.Select(ForDevice)], Flights = whole.Flights, Legs = whole.Legs, Cards = [.. whole.Cards.Select(ForDevice)], Merges = whole.Merges,
        PrReviews = whole.PrReviews, CardHighWater = whole.CardHighWater, FlightCardHighWater = whole.FlightCardHighWater, Node = whole.Node is { } node ? ForDevice(node) : null,
    };

    private static bool IsShown(CardRow card, bool elsewhere) => !elsewhere || !card.ThisMachineOnly;

    /// <summary>Numbers, journals, applies, holds and queues one delta. Under the lock.</summary>
    /// <remarks>
    /// Journalled first: a journal that cannot write (a full disk) throws before the state or any client sees the
    /// delta, so neither holds a change the store never recorded, and the number is not spent.
    /// </remarks>
    private void Publish(NodeEvent delta)
    {
        var json = Serialize(delta);
        _journal.Append(delta, json);
        var closedNow = delta is CardChangedEvent { Card.State: CardState.Closed } closing && _cards.TryGetValue(closing.Card.Id, out var before) && before.State == CardState.Open ? closing.Card : null;
        // PIL1325 (R1.4): a card a choice's predicate reads (a design question, a PR-ready or merge-failed card) that opens or closes re-marks the open cards.
        var gateMoved = delta switch
        {
            CardAddedEvent { Card: { State: CardState.Open } added } => GatesChoices(added.Kind),
            CardChangedEvent { Card: var changed } => GatesChoices(changed.Kind)
                && (_cards.TryGetValue(changed.Id, out var was) ? was.State == CardState.Open : false) != (changed.State == CardState.Open),
            _ => false,
        };
        ApplyToState(delta);
        _seq = delta.Seq;
        var (elsewhere, remotely) = (ForElsewhere(delta), DeviceFor(delta));
        Hold(delta.Seq, json, elsewhere, remotely);
        WriteToSinks(delta.Seq, json, elsewhere, remotely);
        ReportSnapshotOutcome();
        if (closedNow is not null && _deferredCloses is { } deferred)
        {
            deferred.Add(closedNow);
        }
        else if (closedNow is not null)
        {
            CloseCardsAboutClosed(closedNow);
        }
        if (gateMoved)
        {
            SyncChoiceAvailability();
        }
    }

    /// <summary>Writes one serialized event to every live client, <paramref name="elsewhere"/> instead to those on other machines when there is one; one that cannot keep up is dropped and told. Under the lock.</summary>
    private void WriteToSinks(long seq, byte[] json, byte[]? elsewhere, string? remotely)
    {
        for (var i = _sinks.Count - 1; i >= 0; i--)
        {
            var sink = _sinks[i];
            if (!sink.TryWrite(For(sink, seq, json, elsewhere, remotely)))
            {
                _sinks.RemoveAt(i);
                sink.Overflowed();
            }
        }
    }

    private void Hold(long seq, byte[] json, byte[]? elsewhere, string? remotely)
    {
        _held.Enqueue((seq, json, elsewhere, remotely));
        while (_held.Count > _retainedDeltas)
        {
            _held.Dequeue();
        }
    }

    private void ApplyToState(NodeEvent delta)
    {
        // The kept newest-first lists (Jobs(), Sessions()) go with any change of what they list.
        if (delta is SessionAddedEvent or SessionChangedEvent or SessionRemovedEvent)
        {
            _sessionsNewestFirst = null;
        }
        else if (delta is JobAddedEvent or JobChangedEvent or JobsRemovedEvent)
        {
            _jobsNewestFirst = null;
            _localJobsNewestFirst = null;
        }
        switch (delta)
        {
            case SessionAddedEvent added:
                _sessions[added.Session.Id] = added.Session;
                break;
            case SessionChangedEvent changed:
                _sessions[changed.Session.Id] = changed.Session;
                break;
            case SessionRemovedEvent removed:
                _sessions.Remove(removed.Id);
                break;
            case NoteAddedEvent note:
                if (note.Note.Id is { Length: > 0 } orderId && _notes.FindIndex(n => n.Id == orderId) is >= 0 and var at)
                {
                    _notes[at] = note.Note;
                }
                else
                {
                    _notes.Add(note.Note);
                }
                break;
            case FlightAddedEvent added:
                _flights[added.Flight.Code] = added.Flight;
                break;
            case FlightChangedEvent changed:
                _flights[changed.Flight.Code] = changed.Flight;
                break;
            case FlightArchivedEvent archived:
                RemoveArchived(archived.Code);
                break;
            case FlightWithdrawnEvent withdrawn:
                RemoveWithdrawn(withdrawn.Code);
                break;
            case LegAddedEvent added:
                _legs[(added.Leg.Flight, added.Leg.Name)] = added.Leg;
                break;
            case LegChangedEvent changed:
                _legs[(changed.Leg.Flight, changed.Leg.Name)] = changed.Leg;
                break;
            case LegRemovedEvent removed:
                _legs.Remove((removed.Flight, removed.Name));
                break;
            case CardAddedEvent added:
                PutCard(WithSummary(added.Card));
                break;
            case CardChangedEvent changed:
                PutCard(WithSummary(changed.Card));
                break;
            case UsageChangedEvent usage:
                _usage = usage.Usage;
                break;
            case AdmissionChangedEvent admission:
                _admission = admission.Admission;
                break;
            case FollowUpsChangedEvent followUps:
                _followUps = followUps.FollowUps;
                break;
            case MachineChangedEvent machine:
                _machine = machine.Machine;
                break;
            case PullRequestsChangedEvent pullRequests:
                _pullRequests = pullRequests.Row;
                break;
            case ReposChangedEvent repos:
                _repos = repos.Row;
                break;
            case NodeChangedEvent node:
                _node = node.Row;
                break;
            case JobAddedEvent added:
                _jobs[added.Job.Id] = added.Job;
                _jobHighWater = Math.Max(_jobHighWater, JobNumber(added.Job.Id));
                break;
            case JobChangedEvent changed:
                _jobs[changed.Job.Id] = changed.Job;
                break;
            case CardsRemovedEvent cardsGone:
                ApplyCardsRemoved(cardsGone);
                break;
            case JobsRemovedEvent gone:
                foreach (var id in gone.Ids)
                {
                    _jobs.Remove(id);
                }
                _jobHighWater = Math.Max(_jobHighWater, Math.Max(gone.HighestJobNumber ?? 0, gone.Ids.Select(JobNumber).DefaultIfEmpty(0).Max()));
                break;
            case MergeAddedEvent added:
                _merges[added.Merge.Flight] = added.Merge;
                break;
            case MergeChangedEvent changed:
                _merges[changed.Merge.Flight] = changed.Merge;
                break;
            case MergeRemovedEvent removed:
                _merges.Remove(removed.Flight);
                break;
            case PrReviewAddedEvent added:
                _prReviews[Verbs.PrTarget(added.Review.Repo, added.Review.Number)] = added.Review;
                break;
            case PrReviewChangedEvent changed:
                _prReviews[Verbs.PrTarget(changed.Review.Repo, changed.Review.Number)] = changed.Review;
                break;
            case PrReviewsRemovedEvent gone:
                foreach (var target in gone.Targets)
                {
                    _prReviews.Remove(target);
                }
                break;
            case IdeasChangedEvent ideas:
                _ideas = ideas.Ideas;
                break;
            case IdeaMovedEvent moved:
                _ideaMoves = [.. _ideaMoves, moved.Move];
                break;
            case MilestonesChangedEvent milestones:
                _milestones = milestones.Milestones;
                break;
            case IssuesChangedEvent issues:
                _issues = issues.Issues;
                break;
            case SummaryChangedEvent summary:
                _summaries[summary.Summary.Scope] = summary.Summary;
                break;
        }
    }

    // The same rule as a raise (CardSummaries.Resolve), so the snapshot a client loads says what the event it streamed said: a kind's
    // help line never comes back as a card's first line here (#797 rule 5), and a card with none stays with none.
    private static CardRow WithSummary(CardRow card) =>
        CardSummaries.Resolve(card.Summary, card.Detail, card.Kind, card.Subject, card.Title, card.Choices) is var summary && summary == card.Summary
            ? card
            : card with { Summary = summary };

    private void Restore(SnapshotEvent snapshot)
    {
        _sessionsNewestFirst = null;
        _jobsNewestFirst = null;
        _localJobsNewestFirst = null;
        foreach (var row in snapshot.Sessions)
        {
            _sessions[row.Id] = row;
        }
        _notes.AddRange(snapshot.Notes);
        foreach (var flight in snapshot.Flights ?? [])
        {
            _flights[flight.Code] = flight with { Tokens = null };
        }
        foreach (var leg in snapshot.Legs ?? [])
        {
            _legs[(leg.Flight, leg.Name)] = leg;
        }
        // The marks of cards taken out of the state (#2038) come first: the live cards only raise them.
        _nodeWideMax = Math.Max(_nodeWideMax, snapshot.CardHighWater ?? 0);
        foreach (var (code, number) in snapshot.FlightCardHighWater ?? [])
        {
            _flightMax[code] = Math.Max(_flightMax.GetValueOrDefault(code), number);
        }
        foreach (var card in snapshot.Cards ?? [])
        {
            // A card an older node wrote has no summary: it gets one from the same table, unless that table only describes its kind.
            PutCard(WithSummary(card));
        }
        _usage = snapshot.Usage;
        _machine = snapshot.Machine;
        _admission = snapshot.Admission;
        _followUps = snapshot.FollowUps;
        _pullRequests = snapshot.PullRequests;
        _repos = snapshot.Repos;
        _node = snapshot.Node;
        _jobHighWater = snapshot.JobHighWater ?? 0;
        foreach (var job in snapshot.Jobs ?? [])
        {
            _jobs[job.Id] = job;
            _jobHighWater = Math.Max(_jobHighWater, JobNumber(job.Id));
        }
        foreach (var merge in snapshot.Merges ?? [])
        {
            _merges[merge.Flight] = merge;
        }
        foreach (var review in snapshot.PrReviews ?? [])
        {
            _prReviews[Verbs.PrTarget(review.Repo, review.Number)] = review;
        }
        _ideas = snapshot.Ideas;
        _ideaMoves = snapshot.IdeaMoves;
        _milestones = snapshot.Milestones;
        _issues = snapshot.Issues;
        foreach (var summary in snapshot.Summaries ?? [])
        {
            _summaries[summary.Scope] = summary;
        }
        _seq = snapshot.Seq;
    }

    private SnapshotEvent SnapshotLocked() => SnapshotLocked(since: null);

    // With a since, only the cards and jobs a client shows are copied (the open and queued ones, and those ended at or after it); the rest
    // are never copied at all. Building the whole and filtering it copied every card and job there ever was under the lock, at every connect (pilot #1716).
    private SnapshotEvent SnapshotLocked(DateTimeOffset? since, bool elsewhere = false) => SnapshotLocked(
        since is { } cardsFrom ? c => IsShown(c, elsewhere) && (c.State == CardState.Open || (c.ClosedAt ?? c.At) >= cardsFrom) : null,
        since is { } jobsFrom ? j => j.State is JobState.Queued or JobState.Running || (j.EndedAt ?? j.StartedAt) >= jobsFrom : null,
        sessionKept: null);

    // The one copy of each collection: a predicate keeps only the rows a client shows, and a row it drops is never copied.
    private SnapshotEvent SnapshotLocked(Func<CardRow, bool>? cardKept, Func<JobRow, bool>? jobKept, Func<SessionRow, bool>? sessionKept) => new SnapshotEvent
    {
        Seq = _seq,
        At = _time.GetUtcNow(),
        Stream = Stream,
        JobHighWater = _jobHighWater,
        CardHighWater = _nodeWideMax,
        FlightCardHighWater = _flightMax.Count == 0 ? null : new Dictionary<string, int>(_flightMax, StringComparer.OrdinalIgnoreCase),
        Sessions = sessionKept is null ? [.. _sessions.Values] : [.. _sessions.Values.Where(sessionKept)],
        Notes = [.. _notes],
        Flights = WithTokens([.. _flights.Values]),
        Legs = [.. _legs.Values],
        Cards = cardKept is null ? [.. _cards.Values] : [.. _cards.Values.Where(cardKept)],
        Usage = WithHold(_usage),
        Machine = _machine,
        Admission = _admission,
        FollowUps = _followUps,
        PullRequests = _pullRequests,
        Repos = _repos,
        Node = _node,
        Jobs = jobKept is null ? [.. _jobs.Values] : [.. _jobs.Values.Where(jobKept)],
        Merges = [.. _merges.Values],
        PrReviews = [.. _prReviews.Values],
        Ideas = _ideas,
        IdeaMoves = _ideaMoves,
        Milestones = _milestones,
        Issues = _issues,
        Summaries = [.. _summaries.Values],
    };

    /// <summary>
    /// How far back a client's snapshot reaches for closed cards and ended jobs: the longest a window keeps its notifications
    /// (NotificationsHost.KeepChoices, 7 days). Open cards and queued or running jobs are always in it.
    /// </summary>
    public static readonly TimeSpan ClientHistory = TimeSpan.FromDays(7);

    // The snapshot a client starts from: the node's state, with the closed cards and ended jobs of the last ClientHistory only. Every
    // card and job there ever was went to every client at every connect: on DE1 (2026-11-28) 19,737 cards and 9,288 jobs, 36 of the
    // snapshot's 43 MB, which a window held in memory and a peer read whole every five seconds for its fleet view. The open
    // ones and the recent ones are what a window shows; older history stays in the store and the journal, and pilot cards --all
    // reads it from the node (pilot #1443). The journal's own snapshot is SnapshotLocked, whole.
    private SnapshotEvent ClientSnapshotLocked(bool elsewhere) => SnapshotLocked(_time.GetUtcNow() - ClientHistory, elsewhere);

    // The in-play rule, one place (the windows are InPlayWindows, which the GUI's In play reads too). A session is in play unless it ended
    // or failed, and then still when it is archived (In play keeps those), belongs to a flight not landed (the Flights page reads its
    // workers' tokens and review cost), or ended within InPlayWindows.SessionsEnded. A landed flight's sessions are history: its page (its sessions and artifacts) and Everything on the Flights page ask for them, and the rows say they are coming meanwhile. A card, when open or closed within CardsClosed; a job,
    // when queued or running or ended within JobsFinished. Every flight and leg is in play.
    private bool SessionInPlay(SessionRow row, DateTimeOffset now, HashSet<string> flights) =>
        row.Archived || row.State is not (SessionState.Ended or SessionState.Failed)
        || row.Flight is { } flight && flights.Contains(flight)
        || row.EndedAt is { } ended && ended >= now - InPlayWindows.SessionsEnded;

    private static bool CardInPlay(CardRow card, DateTimeOffset now) => card.State == CardState.Open || (card.ClosedAt ?? card.At) >= now - InPlayWindows.CardsClosed;

    private static bool JobInPlay(JobRow job, DateTimeOffset now) => job.State is JobState.Queued or JobState.Running || (job.EndedAt ?? job.StartedAt) >= now - InPlayWindows.JobsFinished;

    private HashSet<string> UnlandedFlightCodesLocked() => [.. _flights.Values.Where(f => f.State != FlightState.Landed).Select(f => f.Code)];

    /// <summary>The sessions that are in play, as a snapshot of what moves has them.</summary>
    public SessionRow[] SessionsInPlay()
    {
        lock (_gate)
        {
            var (now, flights) = (_time.GetUtcNow(), UnlandedFlightCodesLocked());
            return [.. SnapshotLocked(_ => false, _ => false, r => SessionInPlay(r, now, flights)).Sessions];
        }
    }

    // What a client shows of what moves: the default snapshot (ClientSnapshotLocked) less the history, which comes when asked (SendHistory).
    private SnapshotEvent InPlaySnapshotLocked(bool elsewhere)
    {
        var now = _time.GetUtcNow();
        var flights = UnlandedFlightCodesLocked();
        return SnapshotLocked(c => IsShown(c, elsewhere) && CardInPlay(c, now), j => JobInPlay(j, now), r => SessionInPlay(r, now, flights));
    }

    /// <summary>The rows in one page of history: a bound so no message is tens of MB (a session row is the biggest, a few KB).</summary>
    public const int HistoryPageRows = 200;

    /// <summary>
    /// Answers a client's ask for the history its in-play snapshot left out: the ended sessions, the closed cards before
    /// <see cref="InPlayWindows.CardsClosed"/> and the ended jobs before <see cref="InPlayWindows.JobsFinished"/>, the last two within
    /// <see cref="ClientHistory"/>, as unnumbered <see cref="SnapshotHistoryEvent"/>s of <see cref="HistoryPageRows"/> rows each. The rows are
    /// copied under the lock and serialised outside it; a client that cannot hold the pages is dropped as any other.
    /// </summary>
    public void SendHistory(INodeEventSink sink)
    {
        // A delta made between the copy and the write reaches the sink first (Publish writes under the lock), and a page written after it
        // would put back a row it removed (a session removed, a flight archived with its handled cards). So the pages are written under
        // the lock, and only when nothing was published since the copy; else the copy is made again. After two tries the last is made
        // wholly under the lock, so the ask always ends.
        for (var attempt = 0; ; attempt++)
        {
            var final = attempt >= 2;
            List<SnapshotHistoryEvent> pages;
            long seq;
            if (final)
            {
                lock (_gate)
                {
                    pages = HistoryPagesLocked(sink.Elsewhere, out seq);
                    WritePagesLocked(sink, pages);
                    return;
                }
            }

            lock (_gate)
            {
                var copy = HistoryRowsLocked(sink.Elsewhere, out seq, out var now);
                pages = [];
                Spool(copy, seq, now, pages);
            }
            HistoryCopied?.Invoke();
            var serialised = pages.ConvertAll(Serialize);
            lock (_gate)
            {
                if (_seq != seq)
                {
                    continue;
                }
                WriteHistory(sink, serialised);
                return;
            }
        }
    }

    /// <summary>Called between the copy of the history's rows and the write of its pages, outside the lock: where a test makes a delta that must not be undone.</summary>
    public Action? HistoryCopied { get; set; }

    private List<SnapshotHistoryEvent> HistoryPagesLocked(bool elsewhere, out long seq)
    {
        var copy = HistoryRowsLocked(elsewhere, out seq, out var now);
        var pages = new List<SnapshotHistoryEvent>();
        Spool(copy, seq, now, pages);
        return pages;
    }

    private void WritePagesLocked(INodeEventSink sink, List<SnapshotHistoryEvent> pages) => WriteHistory(sink, pages.ConvertAll(Serialize));

    private void WriteHistory(INodeEventSink sink, List<byte[]> serialised)
    {
        foreach (var json in serialised)
        {
            if (!sink.TryWrite(json))
            {
                _sinks.Remove(sink);
                sink.Overflowed();
                return;
            }
        }
        StageLog?.Invoke($"client history sent: {serialised.Count} pages");
    }

    private (SessionRow[] Sessions, CardRow[] Cards, JobRow[] Jobs) HistoryRowsLocked(bool elsewhere, out long seq, out DateTimeOffset now)
    {
        now = _time.GetUtcNow();
        seq = _seq;
        var flights = UnlandedFlightCodesLocked();
        var from = now - ClientHistory;
        var at = now;
        return ([.. _sessions.Values.Where(r => !SessionInPlay(r, at, flights))],
            [.. _cards.Values.Where(c => IsShown(c, elsewhere) && !CardInPlay(c, at) && (c.ClosedAt ?? c.At) >= from)],
            [.. _jobs.Values.Where(j => !JobInPlay(j, at) && (j.EndedAt ?? j.StartedAt) >= from)]);
    }

    private static void Spool((SessionRow[] Sessions, CardRow[] Cards, JobRow[] Jobs) rows, long seq, DateTimeOffset now, List<SnapshotHistoryEvent> pages)
    {
        void Add(SessionRow[]? s, CardRow[]? c, JobRow[]? j) => pages.Add(new SnapshotHistoryEvent { Seq = seq, At = now, Page = pages.Count, Last = false, Sessions = s ?? [], Cards = c ?? [], Jobs = j ?? [] });
        for (var i = 0; i < rows.Sessions.Length; i += HistoryPageRows)
        {
            Add(rows.Sessions[i..Math.Min(i + HistoryPageRows, rows.Sessions.Length)], null, null);
        }
        for (var i = 0; i < rows.Cards.Length; i += HistoryPageRows)
        {
            Add(null, rows.Cards[i..Math.Min(i + HistoryPageRows, rows.Cards.Length)], null);
        }
        for (var i = 0; i < rows.Jobs.Length; i += HistoryPageRows)
        {
            Add(null, null, rows.Jobs[i..Math.Min(i + HistoryPageRows, rows.Jobs.Length)]);
        }
        if (pages.Count == 0)
        {
            Add(null, null, null);
        }
        pages[^1] = pages[^1] with { Last = true };
    }

    /// <summary>Says how long a client's snapshot took to build under the lock, and how many rows it holds (the node's log, pilot #1716).</summary>
    public Action<string>? StageLog { get; set; }

    /// <summary>Where the spend ledger's tokens per flight come from; unset, no flight carries a figure.</summary>
    public Func<IReadOnlyDictionary<string, long>>? TokensByFlight { get; set; }

    // A flight's tokens so far go on the rows of a snapshot only: the rows the node keeps stay without, so a spend never makes a change.
    private FlightRow[] WithTokens(FlightRow[] flights)
    {
        var tokens = TokensByFlight?.Invoke();
        return tokens is null ? flights : [.. flights.Select(f => f with { Tokens = tokens.TryGetValue(f.Code, out var spent) && spent > 0 ? spent : null })];
    }

    private static byte[] Serialize(NodeEvent nodeEvent) => JsonSerializer.SerializeToUtf8Bytes(nodeEvent, PilotJsonContext.Default.NodeEvent);

    private void Unsubscribe(INodeEventSink sink)
    {
        lock (_gate)
        {
            _sinks.Remove(sink);
        }
    }

    private sealed class Subscription(NodeState state, INodeEventSink sink) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                state.Unsubscribe(sink);
            }
        }
    }
}
