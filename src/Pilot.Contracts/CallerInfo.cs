namespace Pilot.Contracts;

/// <summary>
/// Whom a node takes the program for that asks it (<c>GET /api/v1/caller</c>), told by the process as for a command of its own. A command that goes to another machine's node says there who is speaking, and that one can see no
/// process of this machine, so the program asks its own node first.
/// </summary>
public sealed record CallerInfo
{
    /// <summary>Whether an assistant is speaking (<see cref="CommandRequest.Agent"/>), whatever the program's environment says.</summary>
    public required bool Agent { get; init; }
}
