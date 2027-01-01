namespace Pilot.Contracts;

/// <summary>
/// What the node says it is and a client shows live (<see cref="NodeInfo"/>'s changing part): maintenance, autopilot, whether it takes
/// fleet flights, its account and its watchtower's words. A node row on the stream, so a client never polls <c>GET /api/v1/node</c> for
/// them. The fixed fields (version, process, folders) and the traffic counts stay with the route.
/// </summary>
public sealed record NodeRow
{
    public bool Maintenance { get; init; }

    /// <summary>Whether the autopilot switch is on (PIL1285): the watchtower runs with a standing goal. Off unless the person set it; an older reader skips it and an older row reads as off.</summary>
    public bool Autopilot { get; init; }

    public bool AcceptsFleetFlights { get; init; }

    /// <summary>The node's labels (#255) as <c>key=value</c> texts, sorted; null from an older node, which a client reads as none.</summary>
    public string[]? Labels { get; init; }

    /// <summary>The node's taints (#255) as <c>key[=value]:NoSchedule</c> texts, sorted; null from an older node.</summary>
    public string[]? Taints { get; init; }

    public AccountRow? Account { get; init; }

    /// <summary>Whether the node can run GUI jobs (<see cref="NodeInfo.CanRunGui"/>); null from an older node.</summary>
    public bool? CanRunGui { get; init; }

    /// <summary>Why it cannot (<see cref="NodeInfo.GuiReason"/>); null when it can.</summary>
    public string? GuiReason { get; init; }

    /// <summary>How many landed flights the node has archived (<see cref="ArchivedFlightRow"/>), for a quiet count; null from an older node.</summary>
    public int? ArchivedFlights { get; init; }

    /// <summary>How the node's watchtower is doing; null when it keeps none.</summary>
    public WatchtowerHealth? Watchtower { get; init; }

    /// <summary>
    /// Whether the node has read its repos' ideas from GitHub since it started (#518): before that, an empty list is not yet read and a page
    /// says it is loading, not "No ideas yet". Null from an older node, which a client takes as read.
    /// </summary>
    public bool? IdeasRead { get; init; }

    /// <summary>
    /// The reboot being made ready (#916), as a row: its phase, counts, sessions and stays. Null with no request, and from an older node, which a
    /// client reads as none; a change of it is a change of the row, so every window is told live.
    /// </summary>
    public RebootRow? Reboot { get; init; }

    /// <summary>The SSH tunnels this node keeps to the nodes of <c>ssh-nodes.json</c>, each with its state and last error; null with none, and from an older node.</summary>
    public TunnelRow[]? Tunnels { get; init; }

    /// <summary>
    /// Whether <paramref name="next"/> says something the held row does not: the watchtower's context size, median lifetime and
    /// summary move with the clock and are left out, so only a state, start, count, churn, end reason or how it stands while down is a change.
    /// </summary>
    public static bool Differs(NodeRow held, NodeRow next) =>
        held.Maintenance != next.Maintenance || held.Autopilot != next.Autopilot || held.AcceptsFleetFlights != next.AcceptsFleetFlights
        || !SameTexts(held.Labels, next.Labels) || !SameTexts(held.Taints, next.Taints) || held.Account != next.Account || held.CanRunGui != next.CanRunGui || held.GuiReason != next.GuiReason || held.ArchivedFlights != next.ArchivedFlights || held.IdeasRead != next.IdeasRead || !RebootRow.Same(held.Reboot, next.Reboot) || !TunnelRow.Same(held.Tunnels, next.Tunnels) || WatchtowerDiffers(held.Watchtower, next.Watchtower);

    // None and an older node's null are the same thing said twice.
    private static bool SameTexts(string[]? held, string[]? next) => (held ?? []).AsSpan().SequenceEqual(next ?? []);

    private static bool WatchtowerDiffers(WatchtowerHealth? held, WatchtowerHealth? next) =>
        held is null || next is null
            ? (held is null) != (next is null)
            : held.State != next.State || held.Id != next.Id || held.StartedAt != next.StartedAt || held.StartsLastHour != next.StartsLastHour
              || held.StartsLast24h != next.StartsLast24h || held.Churning != next.Churning || held.LastEndedBecause != next.LastEndedBecause || !WatchtowerDown.Same(held.Down, next.Down);
}

/// <summary>The node's own settings, account or watchtower changed meaningfully: the whole row, as it is now.</summary>
public sealed record NodeChangedEvent : NodeEvent
{
    public required NodeRow Row { get; init; }
}
