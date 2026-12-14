using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot run --keep</c> (PIL653): the check that the node can take the argument. An older node would take <c>--keep</c> for the folder and refuse
/// the run in words that say nothing of why, so it is refused here before anything is sent.
/// </summary>
public static class KeptJobWire
{
    /// <summary>The wire that first takes <see cref="Verbs.KeepArg"/>.</summary>
    public const int MinWire = 38;

    /// <summary>Why <paramref name="node"/> cannot take <c>--keep</c>, or null when it can.</summary>
    public static string? WireProblem(NodeInfo node) =>
        node.WireVersion >= MinWire
            ? null
            : $"that node runs an older pilot (wire {node.WireVersion}, --keep needs {MinWire}) that would take --keep for the folder: update the node first";
}
