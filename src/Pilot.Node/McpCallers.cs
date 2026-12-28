using System.Net;

using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>
/// Which session is at the other end of a connection to the MCP port, by the process that made it. A token stands in a file that every program of this user's can read, and a client gives itself its name, so both say who somebody wants to be.
/// Claude Code makes the connection itself, in the session's own process, and that one the node knows.
/// </summary>
/// <param name="table">The processes of this machine, which tell a session's own from one that has its id since.</param>
/// <param name="sessions">The live sessions' processes, each with its session's name and when it was listed.</param>
/// <param name="looks">Looks again for a process that is not among them.</param>
public sealed class McpCallers(IProcessTable table, Func<IEnumerable<ListedSession>> sessions, SessionLooks looks)
{
    /// <summary>The name that a call with the person's token goes out under where its process is no session's that the node knows: <see cref="CallerChain"/> takes it for one that nobody was seen to send.</summary>
    public const string Nobody = "mcp";

    /// <summary>The process at the client's end of a connection, those given first where the system has to look for it; null when it is not there any more. A test names one of its own.</summary>
    public Func<IPEndPoint, IPEndPoint, IEnumerable<int>, int?> ProcessOf { get; init; } = OwnUserOnly.ProcessOf;

    /// <summary>Whether the system says so. On macOS, which no release of pilot is for, it is not asked, and the token is all there is.</summary>
    public bool CanLook { get; init; } = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>The name of the session whose process sent this request, whatever it came with; null when it is no session's that the node knows. <paramref name="given"/>, what it came with, for a call of the node's own.</summary>
    public async Task<string?> SessionAtAsync(HttpContext context, string? given, CancellationToken cancellationToken)
    {
        if (context.Connection is not { RemoteIpAddress: { } from, LocalIpAddress: { } to } connection
            || ProcessOf(new IPEndPoint(from, connection.RemotePort), new IPEndPoint(to, connection.LocalPort), sessions().Select(s => s.Pid)) is not { } pid)
        {
            return null;
        }
        if (pid == Environment.ProcessId)
        {
            return given;
        }
        if (Named(pid) is { } known)
        {
            return known;
        }
        await looks.ForAsync(pid, cancellationToken);
        return Named(pid);
    }

    private string? Named(int pid) => table.EntryOf(pid) is { } entry ? SessionProcesses.Of(table, entry, sessions())?.Name : null;
}
