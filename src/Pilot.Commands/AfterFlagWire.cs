using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot flight create --after</c> (PIL1853): the check that the node can take the argument. An older node would read <c>--after=&lt;code&gt;</c> as title words
/// and make a flight that waits for nothing, so it is refused in words before anything is sent, as <see cref="FollowUpIssueWire"/> refuses <c>--issue</c>.
/// </summary>
public static class AfterFlagWire
{
    /// <summary>The wire that first takes <see cref="Verbs.AfterFlag"/>.</summary>
    public const int MinWire = 41;

    /// <summary>Why <paramref name="node"/> cannot take <c>--after</c>, or null when it can.</summary>
    public static string? WireProblem(NodeInfo node) =>
        node.WireVersion >= MinWire
            ? null
            : $"that node runs an older pilot (wire {node.WireVersion}, --after needs {MinWire}) that would take --after as title words and make a flight that waits for nothing: update the node first";
}
