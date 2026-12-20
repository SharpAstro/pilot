namespace Pilot.Contracts;

/// <summary>The states of an SSH tunnel (<see cref="TunnelRow.State"/>).</summary>
public static class TunnelStates
{
    /// <summary>ssh is starting, or waiting out its back-off before it starts again.</summary>
    public const string Connecting = "connecting";

    /// <summary>ssh runs and the node answers through the forward.</summary>
    public const string Up = "up";

    /// <summary>ssh runs but the node does not answer through the forward.</summary>
    public const string NoNode = "no-node";

    /// <summary>ssh is not running: it exited, and the reason is the row's error.</summary>
    public const string Down = "down";
}

/// <summary>One SSH port forward this node keeps to a node of <c>ssh-nodes.json</c>, as its row says it.</summary>
/// <param name="Name">The node's machine name.</param>
/// <param name="Target">What ssh is given.</param>
/// <param name="Local">The forward's loopback address, <c>127.0.0.1:&lt;port&gt;</c>.</param>
/// <param name="State">One of <see cref="TunnelStates"/>.</param>
/// <param name="Since">When it came into this state.</param>
/// <param name="Error">ssh's last stderr line or the probe's failure, with what to do for a known one; null when there is none.</param>
public sealed record TunnelRow(string Name, string Target, string Local, string State, DateTimeOffset Since, string? Error)
{
    /// <summary>Whether two sets of rows say the same: a change of a state or an error counts, <see cref="Since"/> alone does not.</summary>
    public static bool Same(TunnelRow[]? held, TunnelRow[]? next)
    {
        held ??= [];
        next ??= [];
        if (held.Length != next.Length)
        {
            return false;
        }
        for (var i = 0; i < held.Length; i++)
        {
            if (held[i].Name != next[i].Name || held[i].Target != next[i].Target || held[i].Local != next[i].Local || held[i].State != next[i].State || held[i].Error != next[i].Error)
            {
                return false;
            }
        }
        return true;
    }
}
