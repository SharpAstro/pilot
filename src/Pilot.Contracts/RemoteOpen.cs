namespace Pilot.Contracts;

/// <summary>
/// What a device may ask for over a remote connection (#774), as both ends have it. The node goes by it and refuses the rest. The device knows it too, so that it does not ask in vain: each try would be a line in the
/// other computer's audit log.
/// </summary>
public static class RemoteOpen
{
    /// <summary>What may be read, each route as the node maps it. Everything else that is read there stays closed.</summary>
    public static readonly IReadOnlySet<string> Routes = new HashSet<string>(StringComparer.Ordinal)
    {
        NodeWire.NodeRoute, NodeWire.EventsRoute, NodeWire.SessionsRoute, NodeWire.ChatRoute, NodeWire.DecisionsRoute, NodeWire.JobPattern, NodeWire.JobLogPattern,
    };

    /// <summary>The commands that are looked at. Whether one of them is done, needs the person's approval or is refused is for the node to say.</summary>
    public static readonly IReadOnlySet<string> Commands = new HashSet<string>(StringComparer.Ordinal)
    {
        Verbs.Tell, Verbs.CardShow, Verbs.Answer, Verbs.Dismiss, Verbs.Run, Verbs.CancelJob, Verbs.Merge, Verbs.Land, Verbs.RerunChecks, Verbs.Update, Verbs.RestartNode,
    };

    /// <summary>
    /// The way (<see cref="CommandResult.Way"/>) of a command that is not done yet, as the person is asked about it first. <see cref="CommandResult.Waiting"/> says where and until when.
    /// </summary>
    public const string WaitsForApproval = "approval";

    /// <summary>Whether a request for <paramref name="path"/> may be made. What a command asks for is in its body, and is looked at where that is written (<see cref="Commands"/>).</summary>
    public static bool Takes(HttpMethod method, string path) =>
        method == HttpMethod.Get ? Routes.Any(route => IsOf(route, path)) : method == HttpMethod.Post && path == NodeWire.CommandsRoute;

    // A part in braces stands for any one part.
    private static bool IsOf(string route, string path)
    {
        var (parts, given) = (route.Split('/'), path.Split('/'));
        return parts.Length == given.Length && parts.Zip(given).All(p => p.First == p.Second || p.First.StartsWith('{') && p.Second.Length > 0);
    }
}

/// <summary>What was asked for is not there remotely (<see cref="RemoteOpen"/>). Whoever follows it stops: each try would be a line in the other computer's audit log.</summary>
public sealed class ClosedRemotelyException(string message) : InvalidOperationException(message);
