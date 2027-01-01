using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// What every HTTP response from the node is wrapped in, the shape tianwen's node uses: the payload, or why there is
/// none. The event stream carries <see cref="NodeEvent"/>s bare, since a push has no status to report.
/// </summary>
/// <param name="Response">The payload; null when the request failed before producing one.</param>
/// <param name="Error">Why it failed; empty on success.</param>
/// <param name="StatusCode">The HTTP status code (200, 400, 404, 500).</param>
/// <param name="Success">Whether the request succeeded.</param>
public sealed record ResponseEnvelope<T>(T? Response, string Error, int StatusCode, bool Success)
{
    public static ResponseEnvelope<T> Ok(T response) => new(response, "", 200, true);

    public static ResponseEnvelope<T> Fail(string error, int statusCode = 400, T? response = default) => new(response, error, statusCode, false);
}

/// <summary>
/// What <c>GET /api/v1/node</c> answers: which node this is, and whether a client can talk to it. A machine that is not paired with the node is told only what the pairing needs
/// (<see cref="Unpaired"/>): its names, the wire it speaks and how it is paired with. The rest is empty then.
/// </summary>
public sealed record NodeInfo
{
    /// <summary>Whether the asker holds nothing that this node lets it in with, so that this says no more than whom it would pair with; null when it is let in, and from an older node, which told everybody everything.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Unpaired { get; init; }

    /// <summary>The wire the node speaks (<see cref="NodeWire.Version"/>). A client compares this, never <see cref="Version"/>.</summary>
    public required int WireVersion { get; init; }

    /// <summary>The node's build version.</summary>
    public required string Version { get; init; }

    public required string MachineName { get; init; }

    /// <summary>
    /// What the machine is called (<see cref="MachinePrefixes"/>): two letters and a number (<c>DU1</c>), so its watchtower is
    /// <c>du1-watchtower</c> and a worker <c>du1-tia1611-parser</c>. Of a node that this machine holds something for, the name it is held under, whatever it says
    /// (<see cref="NodeClient.GetNodeAsync"/>, <see cref="CallsItself"/>): it is known by its key, and the name was given when a person let it in.
    /// </summary>
    public string MachinePrefix { get; init => field = value ?? ""; } = "";

    /// <summary>What a node on another machine says itself that it is called; empty when that has not the form of a name, null for this machine's own. Never on the wire.</summary>
    [JsonIgnore]
    public string? CallsItself { get; init; }

    public required int ProcessId { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    /// <summary>The folder the node keeps its state in (<c>--data</c>).</summary>
    public required string DataFolder { get; init; }

    /// <summary>The socket it listens on.</summary>
    public required string SocketPath { get; init; }

    /// <summary>The event stream's id (<see cref="SnapshotEvent.Stream"/>).</summary>
    public required string Stream { get; init; }

    /// <summary>Whether the node is in maintenance (<c>pilot settings set maintenance on</c>): it takes no new flight, and says so to a create-flight; what is already flying carries on.</summary>
    public bool Maintenance { get; init; }

    /// <summary>The node's labels (#255) as <c>key=value</c> texts, sorted (<see cref="NodeLabels"/>); null from an older node, empty when it has none.</summary>
    public string[]? Labels { get; init; }

    /// <summary>The node's taints (#255) as <c>key[=value]:NoSchedule</c> texts, sorted; null from an older node, empty when it has none.</summary>
    public string[]? Taints { get; init; }

    /// <summary>A reboot being made ready (<c>pilot node reboot request</c>, #916), in a line ("Preparing to reboot: 2 of 5 saved"); null with none.</summary>
    public string? Reboot { get; init; }

    /// <summary>The same request as a row (<see cref="RebootRow"/>), for a window to show; null with none, and from an older node.</summary>
    public RebootRow? RebootRequest { get; init; }

    /// <summary>Whether the autopilot switch is on (<c>pilot settings set autopilot on</c>, PIL1285): the watchtower runs with a standing goal. Off unless the person set it on.</summary>
    public bool Autopilot { get; init; }

    /// <summary>Whether the node is willing to take a flight another node of the fleet routes to it (<c>accept-fleet-flights</c>); off unless set.</summary>
    public bool AcceptsFleetFlights { get; init; }

    /// <summary>The Claude account its sessions run under; null when Claude Code has no login on record.</summary>
    public AccountRow? Account { get; init; }

    /// <summary>Whether the node can run GUI jobs (<c>pilot run --gui</c>): it has an interactive desktop and its lane is on. Null from an older node.</summary>
    public bool? CanRunGui { get; init; }

    /// <summary>Why the node cannot run GUI jobs (no desktop, or the lane is off); null when it can, and from an older node.</summary>
    public string? GuiReason { get; init; }

    /// <summary>The Opus cap this node counts against (<c>opus-cap</c>); the fleet's value is the one the holder of the count publishes. Null from an older node.</summary>
    public int? OpusCap { get; init; }

    /// <summary>Whether this node holds a repo to one flight (<c>one-flight-per-repo</c>); the fleet's value is the holder of the count's. Null from an older node.</summary>
    public bool? OneFlightPerRepo { get; init; }

    /// <summary>The role ranges this node runs with, each with where it comes from (this node, the fleet or built in); null from an older node.</summary>
    public RoleRangeInfo[]? Ranges { get; init; }

    /// <summary>The sessions this node counts against the Opus cap and its start gate, as <c>label (model)</c>; null from an older node.</summary>
    public string[]? CountedSessions { get; init; }

    /// <summary>The leases this node holds as the keeper of the fleet's Opus count: who has a slot and until when; null when it keeps none or an older node did not say.</summary>
    public AdmissionLease[]? Leases { get; init; }

    /// <summary>How the node's watchtower is doing; null when it keeps none (<c>--no-watchtower</c>) or an older node did not say.</summary>
    public WatchtowerHealth? Watchtower { get; init; }

    /// <summary>The node's own network use in the last full clock hour; null when an older node did not say.</summary>
    public NodeTrafficRow? Traffic { get; init; }

    /// <summary>The gh calls of the last closed 15-minute window by kind and caller, with their GraphQL points, as one line (#1293); null when it counted none or an older node did not say.</summary>
    public string? GhCalls { get; init; }

    /// <summary>The CI capacity line (PIL987): the room flights have in GitHub's 20 CI jobs from the node's last count, with its age; null on a node whose <c>max-jobs</c> is not auto, before a first count, or on an older node.</summary>
    public string? CiCapacity { get; init; }

    /// <summary>Median and slowest of the node's session starts, resumes and relays over the last hour (PIL584); null when an older node did not say or none happened.</summary>
    public SendTimingRow[]? SendTimings { get; init; }

    /// <summary>Per verb, how long the node's commands took over the last hour (count, p50, p95); none when none ran. Optional, so older nodes and clients ignore it.</summary>
    public CommandTimingRow[]? CommandTimings { get; init; }

    /// <summary>The node's GC figures as of its last collection: pinned object heap, LOH and their free space, committed (#794). Optional, so older nodes and clients ignore it.</summary>
    public NodeHeapRow? Heap { get; init; }

    /// <summary>The SSH tunnels this node keeps to the nodes of <c>ssh-nodes.json</c>, each with its state and last error; null with none and from an older node. Optional, so older nodes and clients ignore it.</summary>
    public TunnelRow[]? Tunnels { get; init; }

    /// <summary>
    /// Whether another machine can be paired with this node (<see cref="GrantRequest"/>), after which all that is said between them is encrypted: false when it
    /// listens for none. Null from an older node.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CanPair { get; init; }

    /// <summary>
    /// The TCP port other machines reach this node on. Two nodes that say it are paired both ways at once (<see cref="GrantRequest.BothWays"/>). Null for a node that only its own
    /// machine reaches, as one over SSH, and from an older one: a pairing with it goes one way.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LanPort { get; init; }
}

/// <summary>A role's effective range on a node (<c>sonnet-high..opus-medium</c>) and where it comes from (<see cref="SettingSources"/>).</summary>
public sealed record RoleRangeInfo(string Role, string Range, string Source);

/// <summary>A slot of the fleet's Opus count: <paramref name="Node"/> runs <paramref name="Label"/> and holds it until <paramref name="ExpiresAt"/>, unless it renews it.</summary>
public sealed record AdmissionLease(string Node, string Label, string? Model, DateTimeOffset ExpiresAt);

/// <summary>How a node's watchtower is doing: its state, how often it has had to be started again, and why the last one ended.</summary>
public sealed record WatchtowerHealth
{
    /// <summary>The current watchtower's state; null when there is none.</summary>
    public SessionState? State { get; init; }

    /// <summary>The current watchtower's job id.</summary>
    public string? Id { get; init; }

    /// <summary>When the current one started.</summary>
    public DateTimeOffset? StartedAt { get; init; }

    public long ContextTokens { get; init; }

    public long ContextWindow { get; init; }

    /// <summary>Watchtowers started in the last hour.</summary>
    public int StartsLastHour { get; init; }

    /// <summary>Watchtowers started in the last 24 hours.</summary>
    public int StartsLast24h { get; init; }

    /// <summary>The median time a watchtower lived after its last reply, over those that ended in the last hour; null when none did or none had replied.</summary>
    public TimeSpan? TypicalLifetimeAfterReply { get; init; }

    /// <summary>Why the latest ended watchtower ended (<see cref="SessionRow.EndedBecause"/>).</summary>
    public string? LastEndedBecause { get; init; }

    /// <summary>Whether it keeps ending: more started in the hour than the node allows, or they end within minutes of their last reply.</summary>
    public bool Churning { get; init; }

    /// <summary>The state in a sentence, as the For-you card says it.</summary>
    public string Summary { get; init; } = "";

    /// <summary>How it stands while it does not run (#2301); null while it runs, and from an older node.</summary>
    public WatchtowerDown? Down { get; init; }
}

/// <summary>
/// A watchtower that does not run (#2301): since when, why it ended, whether a start is under way, and when the node starts it, or what it
/// waits for where that is no clock time. Said in words by <c>WatchtowerWords</c> alone.
/// </summary>
public sealed record WatchtowerDown
{
    /// <summary>When the last one ended; null when none has.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Why it ended, as the node recorded it (<see cref="SessionRow.EndedBecause"/>); null when none has.</summary>
    public string? EndedBecause { get; init; }

    /// <summary>True only while a process is being started, until it is up or has failed.</summary>
    public bool? Starting { get; init; }

    /// <summary>When the node starts it; null where no clock time says so (<see cref="WaitsFor"/>).</summary>
    public DateTimeOffset? StartsAt { get; init; }

    /// <summary>Whether <see cref="StartsAt"/> is the latest it can be: a hold on the window's pace lifts as soon as the pace drops.</summary>
    public bool? AtLatest { get; init; }

    /// <summary>Whether nothing holds it, so the node's next look starts it; <see cref="StartsAt"/> is then that look, a moment away.</summary>
    public bool? NextLook { get; init; }

    /// <summary>What it waits for where that is no clock time, as a clause of its own.</summary>
    public string? WaitsFor { get; init; }

    /// <summary>
    /// True where a message from the person starts it at once, whatever else it waits for (#2301); null where it does not (a reboot asked
    /// for, a node that keeps none, a start under way) and from an older node.
    /// </summary>
    public bool? MessageStarts { get; init; }

    /// <summary>Whether two say the same: the moment of the next look moves with every look and is left out.</summary>
    public static bool Same(WatchtowerDown? held, WatchtowerDown? next) => Fixed(held) == Fixed(next);

    private static WatchtowerDown? Fixed(WatchtowerDown? down) => down is { NextLook: true } ? down with { StartsAt = null } : down;
}
