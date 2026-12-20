using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot node label</c> and <c>pilot node taint</c> (#255): the check that the node can take the verbs. An older node refuses an unknown verb
/// in its own words, but a client says it first, naming the wire it needs.
/// </summary>
public static class NodeLabelsWire
{
    /// <summary>The wire that first takes <see cref="Verbs.LabelNode"/> and <see cref="Verbs.TaintNode"/>.</summary>
    public const int MinWire = 44;

    /// <summary>Why <paramref name="node"/> cannot take label-node or taint-node, or null when it can.</summary>
    public static string? WireProblem(NodeInfo node) =>
        node.WireVersion >= MinWire
            ? null
            : $"that node runs an older pilot (wire {node.WireVersion}, labels and taints need {MinWire}): update the node first";
}
