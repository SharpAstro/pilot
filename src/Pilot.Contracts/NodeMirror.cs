namespace Pilot.Contracts;

/// <summary>
/// A client's copy of the node's state, built from its event stream: a snapshot, then each delta in order. What a
/// client draws from, and what tells it the number to resume from after a drop.
/// </summary>
/// <remarks>Not thread-safe: one reader applies, as one connection delivers.</remarks>
public sealed class NodeMirror
{
    /// <summary>
    /// A mirror that keeps only what the desktop cat shows: sessions, flights, legs, cards, merges and the node's own health row, with the stream's
    /// position. Jobs, PR reviews, ideas, milestones, issues, summaries, notes and the usage, machine, admission, follow-up, pull-request and repo rows
    /// are read past (their events still move <see cref="Seq"/>, so the stream stays whole) and held nowhere: the cat's memory (#1381 section 11).
    /// </summary>
    public bool Slim { get; init; }

    /// <summary>
    /// A mirror that keeps only what a fleet peer's load reads (pilot #1445): sessions, flights, legs, PR reviews, the usage and pull-request
    /// rows and the node's own row, with the stream's position. Cards, notes, jobs, merges, ideas, milestones, issues, summaries and the
    /// machine, admission, follow-up and repo rows are read past (their events still move <see cref="Seq"/>) and held nowhere.
    /// </summary>
    public bool Fleet { get; init; }

    private readonly Dictionary<string, SessionRow> _sessions = new Dictionary<string, SessionRow>(StringComparer.Ordinal);
    private readonly List<NodeNote> _notes = [];
    private readonly Dictionary<string, FlightRow> _flights = new Dictionary<string, FlightRow>(StringComparer.Ordinal);
    private readonly Dictionary<(string, string), LegRow> _legs = [];
    private readonly Dictionary<string, CardRow> _cards = new Dictionary<string, CardRow>(StringComparer.Ordinal);

    /// <summary>The number of the last event applied; what to reconnect with as <c>since</c>.</summary>
    public long Seq { get; private set; } = -1;

    /// <summary>The stream the numbers belong to; what to reconnect with as <c>stream</c>. Null before a snapshot.</summary>
    public string? Stream { get; private set; }

    public IReadOnlyDictionary<string, SessionRow> Sessions => _sessions;

    public IReadOnlyList<NodeNote> Notes => _notes;

    /// <summary>The flights, by code.</summary>
    public IReadOnlyDictionary<string, FlightRow> Flights => _flights;

    /// <summary>The legs, by flight and name.</summary>
    public IReadOnlyDictionary<(string Flight, string Name), LegRow> Legs => _legs;

    /// <summary>The cards, by id.</summary>
    public IReadOnlyDictionary<string, CardRow> Cards => _cards;

    /// <summary>The account's usage as last read; null before any.</summary>
    public UsageRow? Usage { get; private set; }

    /// <summary>The node's machine as last sampled; null before any, and from an older node.</summary>
    public MachineRow? Machine { get; private set; }

    /// <summary>The admission as last said; null before any.</summary>
    public AdmissionRow? Admission { get; private set; }

    public FollowUpsRow? FollowUps { get; private set; }

    /// <summary>Every open PR of the repos pilot works in as the node last read them; null before any.</summary>
    public PullRequestsRow? PullRequests { get; private set; }

    /// <summary>Where every repo the node knows stands, as last read or marked not read yet; null before any.</summary>
    public ReposRow? Repos { get; private set; }

    /// <summary>What the node says it is (maintenance, account, watchtower); null before any.</summary>
    public NodeRow? Node { get; private set; }

    private readonly Dictionary<string, JobRow> _jobs = new Dictionary<string, JobRow>(StringComparer.Ordinal);

    /// <summary>The jobs, by id.</summary>
    public IReadOnlyDictionary<string, JobRow> Jobs => _jobs;

    private readonly Dictionary<string, MergeRow> _merges = new Dictionary<string, MergeRow>(StringComparer.Ordinal);

    /// <summary>The merge queue's entries, by flight code.</summary>
    public IReadOnlyDictionary<string, MergeRow> Merges => _merges;

    private readonly Dictionary<string, PrReviewRow> _prReviews = new Dictionary<string, PrReviewRow>(StringComparer.OrdinalIgnoreCase);

    /// <summary>The PR reviews, by target (<c>pr/owner/repo#n</c>).</summary>
    public IReadOnlyDictionary<string, PrReviewRow> PrReviews => _prReviews;

    private IdeaRow[] _ideas = [];

    private IdeaMoveRow[] _ideaMoves = [];

    /// <summary>The ideas moved to another repo: an old id finds the new one through <see cref="IdeaIds.Follow"/>.</summary>
    public IReadOnlyList<IdeaMoveRow> IdeaMoves => _ideaMoves;

    /// <summary>The ideas of every repo the node reads, newest first.</summary>
    public IReadOnlyList<IdeaRow> Ideas => _ideas;

    private MilestoneRow[] _milestones = [];

    private IssueRow[] _issues = [];

    /// <summary>The open milestones of every repo the node reads ideas for.</summary>
    public IReadOnlyList<MilestoneRow> Milestones => _milestones;

    /// <summary>The open issues of those repos, in a milestone or in none.</summary>
    public IReadOnlyList<IssueRow> Issues => _issues;

    /// <summary>How many of <see cref="Ideas"/> are noted.</summary>
    public int NotedIdeas => _ideas.Count(i => i.State == IdeaState.Noted);

    private readonly Dictionary<string, SummaryRow> _summaries = new Dictionary<string, SummaryRow>(StringComparer.Ordinal);

    /// <summary>The summaries, by scope (<see cref="SummaryRow.FleetScope"/> or a flight's code).</summary>
    public IReadOnlyDictionary<string, SummaryRow> Summaries => _summaries;

    private void ApplyHistory(SnapshotHistoryEvent history)
    {
        foreach (var row in history.Sessions)
        {
            _sessions.TryAdd(row.Id, row);
        }
        if (!Fleet)
        {
            foreach (var card in history.Cards)
            {
                _cards.TryAdd(card.Id, card);
            }
        }
        if (!Fleet && !Slim)
        {
            foreach (var job in history.Jobs)
            {
                _jobs.TryAdd(job.Id, job);
            }
        }
    }

    /// <summary>
    /// Applies one event. A snapshot replaces everything; a delta must be numbered one past the last, or the mirror
    /// has missed something and throws rather than show a state the node never had.
    /// </summary>
    public void Apply(NodeEvent nodeEvent)
    {
        if (nodeEvent is SnapshotEvent snapshot)
        {
            _sessions.Clear();
            foreach (var row in snapshot.Sessions)
            {
                _sessions[row.Id] = row;
            }
            _notes.Clear();
            if (!Slim && !Fleet)
            {
                _notes.AddRange(snapshot.Notes);
            }
            _flights.Clear();
            foreach (var flight in snapshot.Flights ?? [])
            {
                _flights[flight.Code] = flight;
            }
            _legs.Clear();
            foreach (var leg in snapshot.Legs ?? [])
            {
                _legs[(leg.Flight, leg.Name)] = leg;
            }
            _cards.Clear();
            foreach (var card in Fleet ? [] : snapshot.Cards ?? [])
            {
                _cards[card.Id] = card;
            }
            Node = snapshot.Node;
            if (Fleet)
            {
                Usage = snapshot.Usage;
                PullRequests = snapshot.PullRequests;
                _prReviews.Clear();
                foreach (var review in snapshot.PrReviews ?? [])
                {
                    _prReviews[Verbs.PrTarget(review.Repo, review.Number)] = review;
                }
                Stream = snapshot.Stream;
                Seq = snapshot.Seq;
                return;
            }
            if (Slim)
            {
                _jobs.Clear();
                _merges.Clear();
                foreach (var merge in snapshot.Merges ?? [])
                {
                    _merges[merge.Flight] = merge;
                }
                Stream = snapshot.Stream;
                Seq = snapshot.Seq;
                return;
            }
            Usage = snapshot.Usage;
            Machine = snapshot.Machine;
            Admission = snapshot.Admission;
            FollowUps = snapshot.FollowUps;
            PullRequests = snapshot.PullRequests;
            Repos = snapshot.Repos;
            _jobs.Clear();
            foreach (var job in snapshot.Jobs ?? [])
            {
                _jobs[job.Id] = job;
            }
            _merges.Clear();
            foreach (var merge in snapshot.Merges ?? [])
            {
                _merges[merge.Flight] = merge;
            }
            _prReviews.Clear();
            foreach (var review in snapshot.PrReviews ?? [])
            {
                _prReviews[Verbs.PrTarget(review.Repo, review.Number)] = review;
            }
            _ideas = snapshot.Ideas;
            _ideaMoves = snapshot.IdeaMoves;
            _milestones = snapshot.Milestones;
            _issues = snapshot.Issues;
            _summaries.Clear();
            foreach (var summary in snapshot.Summaries ?? [])
            {
                _summaries[summary.Scope] = summary;
            }
            Stream = snapshot.Stream;
            Seq = snapshot.Seq;
            return;
        }

        if (Stream is null)
        {
            throw new InvalidOperationException($"A delta ({nodeEvent.Seq}) arrived before any snapshot");
        }
        // An event with no number of its own (NodeEvent.IsNumbered) moves nothing. A chat nudge changes no state either.
        if (!NodeEvent.IsNumbered(nodeEvent))
        {
            // History only fills: a row the mirror holds came by a snapshot or a delta, both newer than anything here.
            if (nodeEvent is SnapshotHistoryEvent history)
            {
                ApplyHistory(history);
            }
            return;
        }
        if (nodeEvent.Seq != Seq + 1)
        {
            throw new InvalidOperationException($"Delta {nodeEvent.Seq} arrived after {Seq}: the stream skipped or repeated");
        }

        if (Fleet && nodeEvent is NoteAddedEvent or CardAddedEvent or CardChangedEvent or JobAddedEvent or JobChangedEvent or JobsRemovedEvent or CardsRemovedEvent or MergeAddedEvent or MergeChangedEvent
            or MergeRemovedEvent or IdeasChangedEvent or IdeaMovedEvent or MilestonesChangedEvent or IssuesChangedEvent or SummaryChangedEvent
            or AdmissionChangedEvent or FollowUpsChangedEvent or MachineChangedEvent or ReposChangedEvent)
        {
            Seq = nodeEvent.Seq;
            return;
        }

        if (Slim && nodeEvent is NoteAddedEvent or JobAddedEvent or JobChangedEvent or JobsRemovedEvent or PrReviewAddedEvent or PrReviewChangedEvent or PrReviewsRemovedEvent or IdeasChangedEvent or IdeaMovedEvent
            or MilestonesChangedEvent or IssuesChangedEvent or SummaryChangedEvent or UsageChangedEvent or AdmissionChangedEvent or FollowUpsChangedEvent
            or MachineChangedEvent or PullRequestsChangedEvent or ReposChangedEvent)
        {
            Seq = nodeEvent.Seq;
            return;
        }

        switch (nodeEvent)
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
                // The tokens ride the snapshot only; a changed row keeps what the last one said.
                _flights[changed.Flight.Code] = changed.Flight.Tokens is null && _flights.TryGetValue(changed.Flight.Code, out var before)
                    ? changed.Flight with { Tokens = before.Tokens }
                    : changed.Flight;
                break;
            case FlightArchivedEvent archived:
                _flights.Remove(archived.Code);
                foreach (var key in _legs.Keys.Where(k => string.Equals(k.Item1, archived.Code, StringComparison.Ordinal)).ToList())
                {
                    _legs.Remove(key);
                }
                foreach (var id in _cards.Values.Where(c => Archiving.IsHandledAbout(c, archived.Code)).Select(c => c.Id).ToList())
                {
                    _cards.Remove(id);
                }
                break;
            case FlightWithdrawnEvent withdrawn:
                _flights.Remove(withdrawn.Code);
                foreach (var key in _legs.Keys.Where(k => string.Equals(k.Item1, withdrawn.Code, StringComparison.Ordinal)).ToList())
                {
                    _legs.Remove(key);
                }
                foreach (var id in _cards.Values.Where(c => FlightMove.IsAbout(c, withdrawn.Code)).Select(c => c.Id).ToList())
                {
                    _cards.Remove(id);
                }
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
                _cards[added.Card.Id] = added.Card;
                break;
            case CardChangedEvent changed:
                _cards[changed.Card.Id] = changed.Card;
                break;
            case CardsRemovedEvent gone:
                foreach (var id in gone.Ids)
                {
                    _cards.Remove(id);
                }
                break;
            case JobAddedEvent added:
                _jobs[added.Job.Id] = added.Job;
                break;
            case JobChangedEvent changed:
                _jobs[changed.Job.Id] = changed.Job;
                break;
            case JobsRemovedEvent gone:
                foreach (var id in gone.Ids)
                {
                    _jobs.Remove(id);
                }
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
            case UsageChangedEvent usage:
                Usage = usage.Usage;
                break;
            case AdmissionChangedEvent admission:
                Admission = admission.Admission;
                break;
            case FollowUpsChangedEvent followUps:
                FollowUps = followUps.FollowUps;
                break;
            case MachineChangedEvent machine:
                Machine = machine.Machine;
                break;
            case PullRequestsChangedEvent pullRequests:
                PullRequests = pullRequests.Row;
                break;
            case ReposChangedEvent repos:
                Repos = repos.Row;
                break;
            case NodeChangedEvent node:
                Node = node.Row;
                break;
            case CommandResultEvent:
                // A result changes no state; the deltas the command made carry that.
                break;
            case ChatChangedEvent:
            case OthersShowCardsEvent:
                // A nudge to read the chat feed; it changes no state.
                break;
            case DecisionEvent:
                // A decision is a record, kept by the journal's decisions file; it changes no state.
                break;
        }
        Seq = nodeEvent.Seq;
    }
}
