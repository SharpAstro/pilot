using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// One message on the node's event stream (<c>GET /api/v1/events</c>): a <see cref="SnapshotEvent"/> first, then
/// deltas, each numbered one past the last. A client applies them in order (<see cref="NodeMirror"/>) and, when it
/// drops, reconnects with the last number it applied.
/// </summary>
/// <remarks>
/// Polymorphic on <c>kind</c> through the source-generated <see cref="PilotJsonContext"/>, which is AOT-safe; no
/// message carries an <see cref="object"/> payload (tianwen's hosting rule). A new kind is a new derived type here,
/// and raises <see cref="NodeWire.Version"/> when an older client must not ignore it.
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(SnapshotEvent), "snapshot")]
[JsonDerivedType(typeof(SessionAddedEvent), "sessionAdded")]
[JsonDerivedType(typeof(SessionChangedEvent), "sessionChanged")]
[JsonDerivedType(typeof(SessionRemovedEvent), "sessionRemoved")]
[JsonDerivedType(typeof(NoteAddedEvent), "noteAdded")]
[JsonDerivedType(typeof(CommandResultEvent), "commandResult")]
[JsonDerivedType(typeof(FlightAddedEvent), "flightAdded")]
[JsonDerivedType(typeof(FlightChangedEvent), "flightChanged")]
[JsonDerivedType(typeof(FlightArchivedEvent), "flightArchived")]
[JsonDerivedType(typeof(FlightWithdrawnEvent), "flightWithdrawn")]
[JsonDerivedType(typeof(LegAddedEvent), "legAdded")]
[JsonDerivedType(typeof(LegChangedEvent), "legChanged")]
[JsonDerivedType(typeof(LegRemovedEvent), "legRemoved")]
[JsonDerivedType(typeof(CardAddedEvent), "cardAdded")]
[JsonDerivedType(typeof(CardChangedEvent), "cardChanged")]
[JsonDerivedType(typeof(UsageChangedEvent), "usageChanged")]
[JsonDerivedType(typeof(MachineChangedEvent), "machineChanged")]
[JsonDerivedType(typeof(AdmissionChangedEvent), "admissionChanged")]
[JsonDerivedType(typeof(FollowUpsChangedEvent), "followUpsChanged")]
[JsonDerivedType(typeof(JobAddedEvent), "jobAdded")]
[JsonDerivedType(typeof(JobChangedEvent), "jobChanged")]
[JsonDerivedType(typeof(JobsRemovedEvent), "jobsRemoved")]
[JsonDerivedType(typeof(CardsRemovedEvent), "cardsRemoved")]
[JsonDerivedType(typeof(MergeAddedEvent), "mergeAdded")]
[JsonDerivedType(typeof(MergeChangedEvent), "mergeChanged")]
[JsonDerivedType(typeof(MergeRemovedEvent), "mergeRemoved")]
[JsonDerivedType(typeof(PrReviewAddedEvent), "prReviewAdded")]
[JsonDerivedType(typeof(PrReviewChangedEvent), "prReviewChanged")]
[JsonDerivedType(typeof(PrReviewsRemovedEvent), "prReviewsRemoved")]
[JsonDerivedType(typeof(IdeasChangedEvent), "ideasChanged")]
[JsonDerivedType(typeof(IdeaMovedEvent), "ideaMoved")]
[JsonDerivedType(typeof(MilestonesChangedEvent), "milestonesChanged")]
[JsonDerivedType(typeof(IssuesChangedEvent), "issuesChanged")]
[JsonDerivedType(typeof(SummaryChangedEvent), "summaryChanged")]
[JsonDerivedType(typeof(PullRequestsChangedEvent), "pullRequestsChanged")]
[JsonDerivedType(typeof(ReposChangedEvent), "reposChanged")]
[JsonDerivedType(typeof(NodeChangedEvent), "nodeChanged")]
[JsonDerivedType(typeof(DecisionEvent), "decision")]
[JsonDerivedType(typeof(ChatChangedEvent), "chatChanged")]
[JsonDerivedType(typeof(OthersShowCardsEvent), "othersShowCards")]
[JsonDerivedType(typeof(SnapshotHistoryEvent), "snapshotHistory")]
public abstract record NodeEvent
{
    /// <summary>
    /// A delta's number: one past the previous delta's. A snapshot carries the number of the last delta it already
    /// includes, so the next delta a client sees is <c>Seq + 1</c>.
    /// </summary>
    public required long Seq { get; init; }

    /// <summary>When the node made it.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>
    /// Whether <paramref name="nodeEvent"/> takes a number of its stream, so that a reader's place moves with it: every one but the chat
    /// nudge, the word on who shows the cards and a page of history, which carry the last delta's number or none.
    /// </summary>
    public static bool IsNumbered(NodeEvent nodeEvent) => nodeEvent is not (ChatChangedEvent or OthersShowCardsEvent or SnapshotHistoryEvent);
}

/// <summary>
/// Everything a client shows, as of <see cref="NodeEvent.Seq"/>. Sent first on every connection, and again instead of
/// deltas when a reconnecting client asks for more than the node still holds.
/// </summary>
public sealed record SnapshotEvent : NodeEvent
{
    /// <summary>
    /// Names this node's run of numbers. A client reconnecting with <c>since</c> sends it back as <c>stream</c>; a node
    /// that has restarted onto a new stream answers with a snapshot rather than deltas from another numbering.
    /// </summary>
    public required string Stream { get; init; }

    /// <summary>Every session the node knows, in no particular order.</summary>
    public required SessionRow[] Sessions { get; init; }

    /// <summary>The notes posted to the node (the demo verb <c>note node</c>), oldest first.</summary>
    public required NodeNote[] Notes { get; init; }

    /// <summary>
    /// Every flight the node has, landed ones included. Not required: a snapshot written before flights (a store from
    /// before, the contract's sample) has none, and the generated reader leaves a missing property's initialiser out,
    /// so the getter stands in for it.
    /// </summary>
    public FlightRow[] Flights
    {
        get => _flights ?? [];
        init => _flights = value;
    }

    private readonly FlightRow[]? _flights;

    /// <summary>Every leg of every flight. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public LegRow[] Legs
    {
        get => _legs ?? [];
        init => _legs = value;
    }

    private readonly LegRow[]? _legs;

    /// <summary>Every card, closed ones included. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public CardRow[] Cards
    {
        get => _cards ?? [];
        init => _cards = value;
    }

    private readonly CardRow[]? _cards;

    /// <summary>The account's usage as last read; null before the node has read any.</summary>
    public UsageRow? Usage { get; init; }

    /// <summary>The machine as last sampled; null before the node has sampled it, and from an older node, whose stream has none.</summary>
    public MachineRow? Machine { get; init; }

    /// <summary>The Opus count, cap and priority flights as last said; null before the node has said, and from an older node.</summary>
    public AdmissionRow? Admission { get; init; }

    /// <summary>How many follow-up issues each repo has open, and how many of them have no flight (pilot #1226); null before the node has read, and from an older node.</summary>
    public FollowUpsRow? FollowUps { get; init; }

    /// <summary>Every job, ended ones included. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public JobRow[] Jobs
    {
        get => _jobs ?? [];
        init => _jobs = value;
    }

    private readonly JobRow[]? _jobs;

    /// <summary>Every merge queue entry, ended ones included. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public MergeRow[] Merges
    {
        get => _merges ?? [];
        init => _merges = value;
    }

    private readonly MergeRow[]? _merges;

    /// <summary>Every PR review, closed ones included. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public PrReviewRow[] PrReviews
    {
        get => _prReviews ?? [];
        init => _prReviews = value;
    }

    private readonly PrReviewRow[]? _prReviews;

    /// <summary>Every idea of every repo the node reads, as it last read them. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public IdeaRow[] Ideas
    {
        get => _ideas ?? [];
        init => _ideas = value;
    }

    private readonly IdeaRow[]? _ideas;

    /// <summary>Every idea moved to another repo, so an old id still finds it. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public IdeaMoveRow[] IdeaMoves
    {
        get => _ideaMoves ?? [];
        init => _ideaMoves = value;
    }

    private readonly IdeaMoveRow[]? _ideaMoves;

    /// <summary>The open milestones of every repo the node reads ideas for, as it last read them. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public MilestoneRow[] Milestones
    {
        get => _milestones ?? [];
        init => _milestones = value;
    }

    private readonly MilestoneRow[]? _milestones;

    /// <summary>The open issues of those repos, in a milestone or in none, as the node last read them. Not required, for the same reason as <see cref="Flights"/>.</summary>
    public IssueRow[] Issues
    {
        get => _issues ?? [];
        init => _issues = value;
    }

    private readonly IssueRow[]? _issues;

    /// <summary>
    /// Spend as a file holds it (the contract's sample, a capture): what the Spend page and a flight's page draw without a node.
    /// A live node leaves it null, and the window reads the spend routes instead.
    /// </summary>
    public SpendSnapshot? Spend { get; init; }

    /// <summary>The highest job number (<c>j&lt;n&gt;</c>) the node has given, kept in the state so a job taken out of it never lets its id come back (#2038). Null from an older node: the live rows then say it.</summary>
    public long? JobHighWater { get; init; }

    /// <summary>The highest node-wide card number (<c>c&lt;n&gt;</c>) the node has given, kept in the state so a card taken out of it never lets its id come back (#2038). Null from an older node: the live cards then say it.</summary>
    public int? CardHighWater { get; init; }

    /// <summary>The highest card number per flight code (<c>&lt;code&gt;c&lt;n&gt;</c>) the node has given, for the same reason as <see cref="CardHighWater"/>. Null from an older node.</summary>
    public Dictionary<string, int>? FlightCardHighWater { get; init; }

    /// <summary>The summary of each scope the node has made one of (<see cref="SummaryRow"/>). Not required, for the same reason as <see cref="Flights"/>.</summary>
    public SummaryRow[] Summaries
    {
        get => _summaries ?? [];
        init => _summaries = value;
    }

    private readonly SummaryRow[]? _summaries;

    /// <summary>Every open PR of the repos pilot works in as the node last read them; null before it has read any.</summary>
    public PullRequestsRow? PullRequests { get; init; }

    /// <summary>Where every repo the node knows stands, as last read (or marked not read yet); null from an older node.</summary>
    public ReposRow? Repos { get; init; }

    /// <summary>What the node says it is (maintenance, account, watchtower); null before it has said, and from an older node.</summary>
    public NodeRow? Node { get; init; }
}

/// <summary>An idea was moved to another repo: its old id now points to the new one.</summary>
public sealed record IdeaMovedEvent : NodeEvent
{
    public required IdeaMoveRow Move { get; init; }
}

/// <summary>The ideas the node reads changed (one noted, planned, dropped, or seen changed on GitHub): all of them, as they are now.</summary>
public sealed record IdeasChangedEvent : NodeEvent
{
    public required IdeaRow[] Ideas { get; init; }
}

/// <summary>The milestones the node reads changed (one made, due, counted again, or closed on GitHub): all of them, as they are now.</summary>
public sealed record MilestonesChangedEvent : NodeEvent
{
    public required MilestoneRow[] Milestones { get; init; }
}

/// <summary>The open issues the node reads changed (one opened, closed, moved to a milestone, or seen changed on GitHub): all of them, as they are now.</summary>
public sealed record IssuesChangedEvent : NodeEvent
{
    public required IssueRow[] Issues { get; init; }
}

/// <summary>A session the node had not seen.</summary>
public sealed record SessionAddedEvent : NodeEvent
{
    public required SessionRow Session { get; init; }
}

/// <summary>A session that changed: the row replaces the one with the same <see cref="SessionRow.Id"/>, whole.</summary>
public sealed record SessionChangedEvent : NodeEvent
{
    public required SessionRow Session { get; init; }
}

/// <summary>A session the node no longer shows (gone from Claude Code's list, or pruned once ended).</summary>
public sealed record SessionRemovedEvent : NodeEvent
{
    /// <summary>The <see cref="SessionRow.Id"/> of the row to remove.</summary>
    public required string Id { get; init; }
}

/// <summary>A note posted with <c>note node &lt;text&gt;</c>.</summary>
public sealed record NoteAddedEvent : NodeEvent
{
    public required NodeNote Note { get; init; }
}

/// <summary>A command's result, on the stream as well as in the response to whoever posted it.</summary>
public sealed record CommandResultEvent : NodeEvent
{
    public required CommandResult Result { get; init; }
}

/// <summary>A decision made: on the stream, and kept whole in the black box. It changes no state.</summary>
public sealed record DecisionEvent : NodeEvent
{
    public required DecisionRow Decision { get; init; }
}

/// <summary>
/// The watchtower's chat changed: partial words arrived, it started or ended a tool, a message was queued or taken, a turn ended. It
/// carries nothing: a client asks for the chat feed (<see cref="NodeWire.ChatRoute"/>) when it sees one, so it need not poll. The node
/// sends at most about ten a second while words stream, to the clients connected at the time only: it is not numbered (its
/// <see cref="NodeEvent.Seq"/> is the last delta's), journalled or held for a client that reconnects, and a mirror takes it without
/// moving its own number.
/// </summary>
public sealed record ChatChangedEvent : NodeEvent;

/// <summary>
/// Whether any OTHER client on the node's stream shows the cards (#1357's notification rule): the node says it to each client, once when
/// it connects and again each time the answer changes, from <c>PageViews</c>, so a client never polls and never guesses. The desktop
/// buddy reads it: with a GUI showing the cards a normal card only wakes the cat with a badge. Like <see cref="ChatChangedEvent"/> it is
/// not numbered, journalled or held (its <see cref="NodeEvent.Seq"/> is 0), and a mirror takes it without moving its own number.
/// </summary>
public sealed record OthersShowCardsEvent : NodeEvent
{
    /// <summary>True while some client other than the one it is sent to says it shows the cards.</summary>
    public required bool Shown { get; init; }
}

/// <summary>
/// One page of the history an in-play snapshot (<see cref="SnapshotScopes.InPlay"/>) left out, sent when the client asks
/// (<see cref="ClientPage.History"/>): the ended sessions, the older closed cards and the ended jobs within the node's client
/// history. Not numbered (its <see cref="NodeEvent.Seq"/> is the last delta's), so a mirror takes it without moving its own number,
/// and a row a mirror already holds is kept: a delta made since the first snapshot is newer than any row here.
/// </summary>
public sealed record SnapshotHistoryEvent : NodeEvent
{
    /// <summary>This page, counting from 0.</summary>
    public required int Page { get; init; }

    /// <summary>True on the last page of this answer.</summary>
    public required bool Last { get; init; }

    public SessionRow[] Sessions
    {
        get => _sessions ?? [];
        init => _sessions = value;
    }

    private readonly SessionRow[]? _sessions;

    public CardRow[] Cards
    {
        get => _cards ?? [];
        init => _cards = value;
    }

    private readonly CardRow[]? _cards;

    public JobRow[] Jobs
    {
        get => _jobs ?? [];
        init => _jobs = value;
    }

    private readonly JobRow[]? _jobs;
}

/// <summary>A note on the node: the state the demo verb <c>note node</c> changes.</summary>
public sealed record NodeNote
{
    public required DateTimeOffset At { get; init; }

    /// <summary>Who posted it: the command's <see cref="CommandRequest.Who"/>.</summary>
    public required string Who { get; init; }

    public required string Text { get; init; }

    /// <summary>
    /// Set on a standing order (<c>order node &lt;text&gt;</c>), as <c>o1</c>, <c>o2</c>: the id <c>order-done</c> retires it by. A
    /// plain note has none. A later <see cref="NoteAddedEvent"/> with the same id replaces the order (that is how it is retired).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    /// <summary>When a standing order was retired; null while it stands.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? RetiredAt { get; init; }
}

/// <summary>A flight was created.</summary>
public sealed record FlightAddedEvent : NodeEvent
{
    public required FlightRow Flight { get; init; }
}

/// <summary>A flight changed: held, cleared, connected, landed. The whole row, as it is now.</summary>
public sealed record FlightChangedEvent : NodeEvent
{
    public required FlightRow Flight { get; init; }
}

/// <summary>A leg was planned.</summary>
public sealed record LegAddedEvent : NodeEvent
{
    public required LegRow Leg { get; init; }
}

/// <summary>A leg changed: started, ticked, finished, gone around. The whole row, as it is now.</summary>
public sealed record LegChangedEvent : NodeEvent
{
    public required LegRow Leg { get; init; }
}

/// <summary>
/// A planned leg was taken out of its flight (<c>remove-leg</c>). The legs after it come as changed rows when they were
/// renumbered, so a client only drops the one named.
/// </summary>
public sealed record LegRemovedEvent : NodeEvent
{
    /// <summary>The flight's code.</summary>
    public required string Flight { get; init; }

    /// <summary>The leg's name.</summary>
    public required string Name { get; init; }
}

/// <summary>A card was raised.</summary>
public sealed record CardAddedEvent : NodeEvent
{
    public required CardRow Card { get; init; }
}

/// <summary>A card changed: answered, dismissed, closed by the node. The whole row, as it is now.</summary>
public sealed record CardChangedEvent : NodeEvent
{
    public required CardRow Card { get; init; }
}
