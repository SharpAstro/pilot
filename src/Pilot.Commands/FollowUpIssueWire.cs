using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot follow-up --issue</c> (PIL1783): the check that the node can take the argument. An older node would ignore <c>--issue</c> and open a second issue,
/// so it is refused in words before anything is sent, as <see cref="TellPicture.WireProblem"/> refuses a picture.
/// </summary>
public static class FollowUpIssueWire
{
    /// <summary>The wire that first takes <see cref="Verbs.IssueFlag"/>.</summary>
    public const int MinWire = 36;

    /// <summary>Why <paramref name="node"/> cannot take <c>--issue</c>, or null when it can.</summary>
    public static string? WireProblem(NodeInfo node) =>
        node.WireVersion >= MinWire
            ? null
            : $"that node runs an older pilot (wire {node.WireVersion}, --issue needs {MinWire}) that would ignore --issue and open a second issue: update the node first";
}
