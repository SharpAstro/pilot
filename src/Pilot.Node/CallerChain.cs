using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>An assistant, as the node saw one at the other end of its socket.</summary>
/// <param name="Session">The name of its session where the node knows it: the command goes out under that one, whatever name it came with. Null for one it does not know.</param>
/// <param name="Why">What the node went by, as a refusal and the log say it.</param>
public sealed record SeenAssistant(string? Session, string Why);

/// <summary>
/// Whether the person or an assistant is at the other end of the node's socket, told by the calling process and by what stands above it. What a command says of itself (<see cref="CommandRequest.Agent"/>) comes
/// from the caller's environment, and a job or a shell need not have the mark that Claude Code puts there. So the mark counts where it is, and where it is not the node looks, for every command but the few that only read
/// (<see cref="Standing.AsksWhoSpeaks"/>). It reads the caller's own chain, one program after the other, and never the whole process table, which took ten times as long.
/// </summary>
/// <remarks>
/// The walk goes up from the caller, and the first of these that holds decides:
/// <list type="number">
/// <item><b>Above it is a session, a running job or any Claude Code process:</b> an assistant. The nearest one names it. What stands above that one says nothing any more, as a person started it once.</item>
/// <item><b>Somebody can be seen there:</b> the person. That is one of pilot's own windows (<see cref="IsWindow"/>), or a shell that was given nothing to run, a terminal or the desktop above it (<see cref="IsTypedAt"/>). A login over SSH
/// is one of these as any other shell is, by its terminal or by having nothing given to it.</item>
/// <item><b>Neither:</b> it counts as an assistant's. Its parent has ended, or a timer started it. What a person types has a parent: the shell they typed it in waits for it, and stays when it does not. What was left behind by
/// a shell that is gone may be anybody's, and so may what came along with ssh, as whoever sent that is on another machine. A yes that is the person's is not taken on a guess. That costs little where the guess is wrong, since most of
/// what is asked runs all the same, with a Handled line, and what is refused says how the person gives it.</item>
/// </list>
/// The node itself ends the walk: what it started that is no session and no job is nobody's word, and who started the node says nothing about it.
/// This is no sandbox: what runs as this user has this user's rights. It is so that a yes of the person's is one that they gave.
/// </remarks>
public sealed class CallerChain(IProcessTable table, ILogger<CallerChain>? logger = null)
{
    private const int MaxHops = 64;

    /// <summary>The live sessions' processes, each with its session's name.</summary>
    public Func<IEnumerable<(int Pid, string Name)>> Sessions { get; init; } = () => [];

    /// <summary>The node's jobs; the ones that run count.</summary>
    public Func<IEnumerable<JobRow>> Jobs { get; init; } = () => [];

    /// <summary>The node's own process. A call it makes over its own socket is an MCP session's, which says so.</summary>
    public int Self { get; init; } = Environment.ProcessId;

    /// <summary>The process at the other end of a request's connection, as the OS says it; a test names one of a made-up table.</summary>
    public Func<HttpContext, int?> PeerOf { get; init; } = context => CallerPeer.SocketOf(context) is { } socket ? CallerPeer.PidOf(socket) : null;

    /// <summary>Whether the OS says who calls and what stands above it. On macOS, which no release of pilot is for, the node reads neither: what the environment says is all there is.</summary>
    public bool CanLook { get; init; } = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// <paramref name="command"/> as the node has it once it has looked at who sent it: an assistant's where one was seen, under its session's name, whatever name it came with. One that says itself that it is an assistant's is
    /// one; the name of a session that runs here is only that session's, so where that was not seen above the caller the name is not taken (a review's verdict, a leg's end and the watchtower's word go by it).
    /// </summary>
    public CommandRequest AsSeen(CommandRequest command, HttpContext context)
    {
        if (Look(context) is not { } seen)
        {
            return command;
        }
        if (command.Agent)
        {
            return seen.Session is { } name ? command with { Who = name }
                : command with { Unseen = true, Who = Sessions().Any(s => string.Equals(s.Name, command.Who, StringComparison.Ordinal)) ? Unseen(command.Who) : command.Who };
        }
        logger?.LogInformation("{Verb} {Target} from {Who} counts as an assistant's: {Why}", command.Verb, command.Target, command.Who, seen.Why);
        return command with { Agent = true, Who = seen.Session ?? command.Who, Seen = seen.Why, Unseen = seen.Session is null };
    }

    /// <summary>What a caller is called that gave the name of the session <paramref name="session"/> and was not seen to be it.</summary>
    internal static string Unseen(string session) => $"somebody as {session}";

    /// <summary>The assistant behind a request on the node's socket; null when the person is, or when the node calls itself.</summary>
    public SeenAssistant? Look(HttpContext context)
    {
        if (!CanLook)
        {
            return null;
        }
        var peer = PeerOf(context);
        return peer == Self ? null : Above(peer);
    }

    private SeenAssistant? Above(int? peer)
    {
        try
        {
            if (peer is not { } pid || table.EntryOf(pid) is not { } caller)
            {
                return new SeenAssistant(null, "the program it came from has ended, or is another user's");
            }
            var sessions = Sessions().GroupBy(s => s.Pid).ToDictionary(g => g.Key, g => g.First().Name);
            var jobs = Jobs().Where(j => j is { EndedAt: null, Pid: not null }).ToLookup(j => j.Pid);
            var (somebody, overSsh) = (false, false);
            var visited = new HashSet<int>();
            var last = caller;
            for (ProcessEntry? next = caller; next is { } entry && entry.Pid != Self && visited.Count < MaxHops && visited.Add(entry.Pid); next = ParentOf(entry))
            {
                last = entry;
                if (sessions.TryGetValue(entry.Pid, out var name))
                {
                    return new SeenAssistant(name, $"it comes from the session {name}");
                }
                if (jobs[entry.Pid].FirstOrDefault(j => ProcessIdentity.SameStart(table.StartOf(entry.Pid), j.ProcessStartedAt)) is { } job)
                {
                    return new SeenAssistant(job.OwnerName, $"it comes from job {job.Id}");
                }
                var line = table.DetailsOf(entry.Pid)?.CommandLine;
                if (IsClaudeCode(entry, line))
                {
                    return new SeenAssistant(null, $"it comes from Claude Code ({Named(entry)})");
                }
                somebody |= entry.Pid == pid && IsWindow(entry, line) || IsTypedAt(entry, line);
                overSsh |= Program(entry) is "sshd" or "sshd-session";
            }
            return somebody ? null : new SeenAssistant(null, overSsh ? "it came along with ssh, with no terminal to be seen"
                : $"neither a window of pilot's nor a shell that somebody types in is seen above {Named(caller)}{(last.Pid == pid ? "" : $", up to {Named(last)}")}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new SeenAssistant(null, $"the node could not read who sent it ({ex.Message})");
        }
    }

    /// <summary>
    /// What stands above <paramref name="entry"/>: its parent, else the one that opened its console. An id names an ended process's successor as soon as Windows hands it out again, so what started after <paramref name="entry"/> is
    /// not above it. One that cannot be read ends the walk: it is another user's, a service say, and neither the person's nor a session's.
    /// </summary>
    private ProcessEntry? ParentOf(ProcessEntry entry)
    {
        var start = table.StartOf(entry.Pid);
        return Older(entry.ParentPid) ?? Older(table.ConsoleOpenerOf(entry.Pid));

        ProcessEntry? Older(int? pid) => pid is { } id && id != entry.Pid && table.EntryOf(id) is { } above && !(table.StartOf(id) > start) ? above : null;
    }

    // An install that puts a new program in the place of a running one renames that: pilot-gui.exe~old-1, claude.exe.old.1766740000.
    private static string Program(ProcessEntry entry) => entry.Name.IndexOf(".exe", StringComparison.OrdinalIgnoreCase) is var at and > 0 ? entry.Name[..at] : entry.Name;

    private static string Named(ProcessEntry entry) => $"{Program(entry)} {entry.Pid}";

    // By its name, as everywhere here. On Linux its own installer names it after its version, and the one that npm installs runs as node, so what it runs counts too: the program and the script, never what follows, which can be a prompt.
    private static bool IsClaudeCode(ProcessEntry entry, string? line) =>
        entry.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
        || line is { Length: > 0 } && StrayFinder.SplitArgs(line).Take(2).Select(a => a.Replace('\\', '/'))
            .Any(a => a.Contains("/claude/versions/", StringComparison.Ordinal) || a.Contains("/@anthropic-ai/claude-code/", StringComparison.Ordinal));

    /// <summary>
    /// Whether the caller is one of pilot's own windows, where a person presses, however it came to be open: after an update a window starts itself again, and its parent is gone. One that was told what to say
    /// (<c>pilot-gui --say</c>) opens none.
    /// </summary>
    private static bool IsWindow(ProcessEntry entry, string? line) =>
        Program(entry).ToLowerInvariant() is "pilot-gui" or "pilot-tui" or "pilot-buddy" && !StrayFinder.SplitArgs(line ?? "").Any(a => a.StartsWith("--say", StringComparison.Ordinal));

    // Terminals, editors that have one in them, and the desktop.
    private static readonly HashSet<string> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "mintty", "alacritty", "wezterm-gui", "Code", "Code - Insiders", "Cursor", "Windsurf", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "clion64", "explorer",
    };

    /// <summary>
    /// Whether somebody types or clicks at <paramref name="entry"/>: it has a terminal, or, where the OS does not say (Windows), it is a shell that was given nothing to run. Or it is a place where people do
    /// (<see cref="Places"/>), for a shell that this does not know or that an editor gave something to run first.
    /// </summary>
    private bool IsTypedAt(ProcessEntry entry, string? line) => Places.Contains(Program(entry)) || (table.HasTerminal(entry.Pid) ?? ProcessChain.IsOpenShell(Program(entry), line));
}
