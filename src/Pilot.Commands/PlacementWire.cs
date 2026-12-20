using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// <c>pilot flight create --on</c> and <c>--needs</c> (#255): the check that the node can take the arguments. An older node would read <c>--on=DE1</c> as title words and
/// place the flight nowhere in particular, so it is refused in words before anything is sent, as <see cref="AfterFlagWire"/> refuses <c>--after</c>. The arguments land
/// in the same release as the labels they judge, so they share its wire.
/// </summary>
public static class PlacementWire
{
    /// <summary>The wire that first takes <see cref="Verbs.OnFlag"/> and <see cref="Verbs.NeedsFlag"/>.</summary>
    public const int MinWire = NodeLabelsWire.MinWire;

    /// <summary>Why <paramref name="node"/> cannot take <c>--on</c> and <c>--needs</c>, or null when it can.</summary>
    public static string? WireProblem(NodeInfo node) =>
        node.WireVersion >= MinWire
            ? null
            : $"that node runs an older pilot (wire {node.WireVersion}, --on and --needs need {MinWire}) that would take them as title words and place the flight nowhere in particular: update the node first";

    /// <summary>Why <paramref name="node"/> cannot take <c>pilot flight move &lt;code&gt; &lt;node&gt;</c>, or null when it can: an older node ignores <c>--to</c> and picks another node.</summary>
    public static string? MoveWireProblem(NodeInfo node) =>
        node.WireVersion >= MinWire
            ? null
            : $"that node runs an older pilot (wire {node.WireVersion}, naming the node to move to needs {MinWire}) that would ignore it and move the flight to another node: update the node first";
}
