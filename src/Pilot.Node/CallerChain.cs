using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>An assistant, as the node saw one at the other end of its socket.</summary>
/// <param name="Session">The name of its session where the node knows it: the command goes out under that one, whatever name it came with. Null for one it does not know.</param>
/// <param name="Why">What the node went by, as a refusal and the log say it.</param>
/// <param name="Through">What of that session's sent the command, as a refusal says it: a job, a program that it ran, or a script. Null where the session gave it itself.</param>
/// <param name="Unlisted">The process of a Claude Code that is no session's that the node knows yet.</param>
public sealed record SeenAssistant(string? Session, string Why, string? Through = null, int? Unlisted = null);

/// <summary>
/// Whether the person or an assistant is at the other end of the node's socket, told by the calling process and by what stands above it. What a command says of itself (<see cref="CommandRequest.Agent"/>) comes
/// from the caller's environment, and a job or a shell need not have the mark that Claude Code puts there. So the mark counts where it is, and where it is not the node looks, for every command but the few that only read
/// (<see cref="Standing.AsksWhoSpeaks"/>). It reads the caller's own chain, one program after the other, and never the whole process table, which took ten times as long.
/// </summary>
/// <remarks>
/// The walk goes up from the caller, and the first of these that holds decides:
/// <list type="number">
/// <item><b>Above it is a session, a running job or any Claude Code process:</b> an assistant. The nearest one names it. What stands above that one says nothing any more, as a person started it once. What stands between the two may
/// have words of its own (<see cref="Between"/>): tests that a reviewer runs are somebody else's code.</item>
/// <item><b>Somebody can be seen there:</b> the person. That is one of pilot's own windows (<see cref="IsWindow"/>), or a shell in a place where people type (<see cref="IsTypedAt"/>). A login over SSH is one of these as any other shell
/// is, by its terminal or by having nothing given to it.</item>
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

    /// <summary>The live sessions' processes, each with its session's name and when it was listed.</summary>
    public Func<IEnumerable<ListedSession>> Sessions { get; init; } = () => [];

    /// <summary>The node's jobs; the ones that run count.</summary>
    public Func<IEnumerable<JobRow>> Jobs { get; init; } = () => [];

    /// <summary>Whether a name is one of this node's sessions', running or not: who gives it and is not seen to have it gets nothing by it.</summary>
    public Func<string, bool> IsSessions { get; init; } = _ => false;

    /// <summary>The node's own process. A call it makes over its own socket is an MCP session's, which says so.</summary>
    public int Self { get; init; } = Environment.ProcessId;

    /// <summary>The shell lines that sessions posted, for a shell that hides what was written for it. Null heard none.</summary>
    public ShellLines? Heard { get; init; }

    /// <summary>Has the node look again which sessions run, for a Claude Code that is none's yet. Null looks no further.</summary>
    public SessionLooks? Looks { get; init; }

    /// <summary>Where pilot's own programs lie, and so its windows: here, and beside the node's own program, which the system may call by another path (a folder that is a link to another).</summary>
    public string Home { get; init; } = AppContext.BaseDirectory;

    /// <summary>The process at the other end of a request's connection, as the OS says it; a test names one of a made-up table.</summary>
    public Func<HttpContext, int?> PeerOf { get; init; } = context => CallerPeer.SocketOf(context) is { } socket ? CallerPeer.PidOf(socket) : null;

    /// <summary>Whether the OS says who calls and what stands above it. On macOS, which no release of pilot is for, the node reads neither: what the environment says is all there is.</summary>
    public bool CanLook { get; init; } = OperatingSystem.IsWindows() || OperatingSystem.IsLinux();

    /// <summary>
    /// <paramref name="command"/> as the node has it once it has looked at who sent it: an assistant's where one was seen, under its session's name, whatever name it came with. One that says itself that it is an assistant's is
    /// one. Where it came in the name of a session of this node's and that one was not seen above it, the command says so (<see cref="CommandRequest.NameNotSeen"/>), and where something of that session's sent it and not the session
    /// itself, it says that (<see cref="CommandRequest.Through"/>): it keeps the limits of that name and gets nothing by it.
    /// </summary>
    public async Task<CommandRequest> AsSeenAsync(CommandRequest command, HttpContext context, CancellationToken cancellationToken)
    {
        var looked = Look(context, command);
        if (looked?.Unlisted is { } pid && Looks is not null)
        {
            await Looks.ForAsync(pid, cancellationToken);
            looked = Look(context, command);
        }
        if (looked is not { } seen)
        {
            return command;
        }
        var notSeen = seen.Session is null && (IsSessions(command.Who) || Sessions().Any(s => string.Equals(s.Name, command.Who, StringComparison.Ordinal)));
        if (!command.Agent)
        {
            logger?.LogInformation("{Verb} {Target} from {Who} counts as an assistant's: {Why}", command.Verb, command.Target, command.Who, seen.Why);
        }
        return command with
        {
            Agent = true, Who = seen.Session ?? command.Who, Unseen = seen.Session is null, NameNotSeen = notSeen, Through = seen.Through, Seen = command.Agent && !notSeen ? null : seen.Why,
        };
    }

    /// <summary>
    /// The assistant behind a request on the node's socket; null when the person is, or when the node calls itself: then it has looked who asks already (<see cref="McpCallers"/>), and the name is that session's or says that it is
    /// nobody's. With <paramref name="command"/>, what the request says, also whether its session gave it itself.
    /// </summary>
    public SeenAssistant? Look(HttpContext context, CommandRequest? command = null)
    {
        if (!CanLook)
        {
            return null;
        }
        var peer = PeerOf(context);
        return peer != Self ? Above(peer, command)
            : command?.Who == McpCallers.Nobody ? new SeenAssistant(null, "it comes from a client on the MCP port whose process is no session's that is known here") : null;
    }

    private SeenAssistant? Above(int? peer, CommandRequest? command)
    {
        try
        {
            if (peer is not { } pid || table.EntryOf(pid) is not { } caller)
            {
                return new SeenAssistant(null, "the program it came from has ended, or is another user's");
            }
            var sessions = Sessions().ToList();
            var jobs = Jobs().Where(j => j is { EndedAt: null, Pid: not null }).ToLookup(j => j.Pid);
            var (somebody, overSsh) = (false, false);
            var visited = new HashSet<int>();
            var below = new List<ProcessEntry>();
            var last = caller;
            for (ProcessEntry? next = caller; next is { } entry && entry.Pid != Self && visited.Count < MaxHops && visited.Add(entry.Pid); next = ParentOf(entry))
            {
                last = entry;
                if (SessionProcesses.Of(table, entry, sessions) is { } session)
                {
                    return new SeenAssistant(session.Name, $"it comes from the session {session.Name}", Between(below, command, session.SessionId));
                }
                if (jobs[entry.Pid].FirstOrDefault(j => ProcessIdentity.SameStart(table.StartOf(entry.Pid), j.ProcessStartedAt)) is { } job)
                {
                    return new SeenAssistant(job.OwnerName ?? job.By, $"it comes from job {job.Id}", $"job {job.Id}");
                }
                var line = table.DetailsOf(entry.Pid)?.CommandLine;
                if (SessionProcesses.IsClaudeCode(entry, line))
                {
                    return new SeenAssistant(null, $"it comes from Claude Code ({Named(entry)})", Unlisted: entry.Pid);
                }
                somebody |= entry.Pid == pid && IsWindow(entry, line) || IsTypedAt(entry, below);
                overSsh |= IsLogin(entry);
                below.Add(entry);
            }
            return somebody ? null : new SeenAssistant(null, overSsh ? "it came along with ssh, with no terminal to be seen"
                : ProcessChain.IsOpenShell(Program(last), table.DetailsOf(last.Pid)?.CommandLine) ? $"no terminal is seen above {Named(last)}, whose lines may come from anywhere (Git Bash's own window shows none; Windows Terminal does)"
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

    private static readonly HashSet<string> Pilots = new(StringComparer.OrdinalIgnoreCase) { "pilot", "pilot-gui", "pilot-tui", "pilot-buddy" };

    // A program of pilot's own, by its name and where it lies: the branch of a PR may bring one of that name along.
    private bool IsPilots(ProcessEntry entry) => Pilots.Contains(Program(entry)) && (table.PathOf(entry.Pid) is not { } path || IsHome(path));

    private bool IsHome(string path)
    {
        var folder = Folder(Path.GetDirectoryName(path));
        return folder.Length > 0 && (IsThat(Home) || IsThat(Path.GetDirectoryName(table.PathOf(Self))));

        bool IsThat(string? home) => string.Equals(folder, Folder(home), StopGate.PathComparison);
    }

    private static string Folder(string? path) => path is { Length: > 0 } ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) : "";

    // What only starts the command it is given: Git Bash's and Linux's own, a console's host (the SSH server of Windows starts a login's shell under one), and the sandbox that Claude Code can put its shell in.
    private static readonly HashSet<string> HandsOn = new(StringComparer.OrdinalIgnoreCase) { "env", "nice", "nohup", "timeout", "xargs", "winpty", "conhost", "OpenConsole", "ssh-shellhost", "bwrap" };

    // Claude Code hands its PowerShell what to run in this variable. Its Bash has it on its own line, behind an eval.
    private const string ScriptVariable = "CLAUDE_CODE_SHELL_LAUNCHER_SCRIPT";

    // A shell that Claude Code started beforehand is handed its command later: what its line or variable holds then only fetches it. The first is the PowerShell's variable, the second stands on the Bash's line.
    private const string HandoverVariable = "CLAUDE_CODE_SHELL_HANDOVER_PATH";
    private const string HandoverOnBashsLine = "__CLAUDE_MARK_PATH";

    /// <summary>
    /// What sent a session's command in the session's place, or null where the session gave it itself: pilot, started by a shell, with nothing between the session and pilot but shells and what hands a command on (<see cref="HandsOn"/>).
    /// A shell that speaks to the node without pilot does what a script says, so the caller itself is pilot.
    /// A script runs in such a shell too. So where it can be seen what the session wrote for its shell (<see cref="Written"/>), the command has to stand there; where it cannot, the lines that its guard posted say (<see cref="Unheard"/>).
    /// </summary>
    /// <param name="below">The programs under the session, the caller first.</param>
    private string? Between(List<ProcessEntry> below, CommandRequest? command, string sessionId)
    {
        foreach (var (at, entry) in below.Index())
        {
            if (!IsPilots(entry) && (at == 0 || !ProcessChain.IsShell(Program(entry)) && !HandsOn.Contains(Program(entry))))
            {
                return $"{Named(entry)}, a program that it ran";
            }
        }
        // The shell that Claude Code started is the one nearest to the session.
        var shell = below.FindLastIndex(entry => ProcessChain.IsShell(Program(entry)));
        if (command is null || shell <= 0)
        {
            return null;
        }
        var words = WordsOf(below[0], command).ToList();
        if (Written(below[shell]) is { } text)
        {
            return words.Any(word => !Says(text, word)) ? "a script that it ran" : null;
        }
        if (Unheard(sessionId, below[shell], words) is { } says)
        {
            return says ? "a script that it ran" : null;
        }
        if (Standing.ByName.Contains(command.Verb))
        {
            // Taken all the same: Claude Code may hand its shell the work in a new way. It is said, as a script is not told from the session's own words then.
            logger?.LogWarning("{Verb} {Target} from {Who}: what the session wrote is not to be seen at {Shell}, nor heard from its guard", command.Verb, command.Target, command.Who, Named(below[shell]));
        }
        return null;
    }

    /// <summary>
    /// What the lines heard from a session say of a command in a shell that hides what was written for it: false where one line has all of its words, whenever it was heard; true, a script's, where every line since the
    /// shell's start is held, at least one of them was heard after that, and none has them. Null says nothing, as a false refusal costs more than a command taken on doubt.
    /// </summary>
    private bool? Unheard(string sessionId, ProcessEntry shell, List<string> words)
    {
        if (Heard?.Of(sessionId) is not { Lines.Count: > 0 } heard)
        {
            return null;
        }
        if (heard.Lines.Any(line => words.All(word => Says(line.Text, word))))
        {
            return false;
        }
        // Linux tells a start only to about a second.
        return table.StartOf(shell.Pid) is { } start && heard.AllSince + ProcessIdentity.Tolerance < start && heard.Lines[^1].At > start + ProcessIdentity.Tolerance ? true : null;
    }

    /// <summary>What a session wrote for the shell that Claude Code started for it; null where that is not to be seen: for a hook's shell, for one started beforehand (<see cref="HandoverVariable"/>), and for any that is handed its work in a way that is not known here.</summary>
    private string? Written(ProcessEntry shell)
    {
        if (table.LineOf(shell.Pid) is not { } line)
        {
            return null;
        }
        if (line.Contains(ScriptVariable, StringComparison.Ordinal))
        {
            // The shell has the variable: what it runs clears it for itself only. A command that only names it is read as any other.
            return table.VariableOf(shell.Pid, HandoverVariable) is null ? table.VariableOf(shell.Pid, ScriptVariable) : null;
        }
        // Only what stands before the eval is Claude Code's; behind it a session may name the same.
        return line.IndexOf(" eval ", StringComparison.Ordinal) is var at and >= 0 && !line[..at].Contains(HandoverOnBashsLine, StringComparison.Ordinal) ? line[at..] : null;
    }

    // The words that make the command, which a session writes as they are: pilot's own up to what is given with it, and of a verdict that too. What follows, and what an option is given, may come out of a variable or a file.
    private IEnumerable<string> WordsOf(ProcessEntry caller, CommandRequest command)
    {
        var given = command.Args is [{ } first, ..] ? first : null;
        var args = table.LineOf(caller.Pid) is { } line ? ProcessChain.ArgumentsOf(Program(caller), line).TakeWhile(a => a != given).ToList() : [];
        return args.Where((a, i) => a.Length > 1 && a[0] != '-' && a.All(c => char.IsAsciiLetterLower(c) || c == '-') && !(i > 0 && args[i - 1].StartsWith('-')))
            .Concat(given is not null && Standing.Verdicts.Contains(command.Verb) ? [given] : []);
    }

    private static bool Says(string text, string word)
    {
        for (var at = text.IndexOf(word, StringComparison.Ordinal); at >= 0; at = text.IndexOf(word, at + 1, StringComparison.Ordinal))
        {
            var end = at + word.Length;
            if ((at == 0 || !InWord(text[at - 1])) && (end == text.Length || !InWord(text[end])))
            {
                return true;
            }
        }
        return false;

        static bool InWord(char c) => char.IsLetterOrDigit(c) || c is '_' or '-';
    }

    /// <summary>
    /// Whether the caller is one of pilot's own windows, where a person presses, however it came to be open: after an update a window starts itself again, and its parent is gone. It lies where pilot does, as a program of that name
    /// may be anybody's. One that was told what to say (<c>pilot-gui --say</c>) opens none.
    /// </summary>
    private bool IsWindow(ProcessEntry entry, string? line) =>
        Program(entry).ToLowerInvariant() is "pilot-gui" or "pilot-tui" or "pilot-buddy" && table.PathOf(entry.Pid) is { } path && IsHome(path)
        && !StrayFinder.SplitArgs(line ?? "").Any(a => a.StartsWith("--say", StringComparison.Ordinal));

    // Terminals, and editors that have one in them.
    private static readonly HashSet<string> Places = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "mintty", "alacritty", "wezterm-gui", "ConEmu", "ConEmu64", "ConEmuC", "ConEmuC64", "Tabby", "Hyper", "Warp", "rio", "Zed", "VSCodium", "Code", "Code - Insiders", "Cursor", "Windsurf", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "clion64",
    };

    private static bool IsLogin(ProcessEntry entry) => Program(entry) is "sshd" or "sshd-session";

    /// <summary>
    /// Whether somebody types at <paramref name="entry"/>: it has a terminal, or, where the OS does not say (Windows), it is where a shell for typing stands in. The desktop and a login over SSH are, for a shell that was given nothing to
    /// run. A terminal is (<see cref="Places"/>), for any shell but one that ends with what it was given, as an editor gives one something first. A shell with nothing above it is not: what runs in it may come out of a file or a pipe.
    /// </summary>
    /// <param name="below">The programs that stand below it, the caller first.</param>
    private bool IsTypedAt(ProcessEntry entry, List<ProcessEntry> below)
    {
        if (table.HasTerminal(entry.Pid) is { } terminal)
        {
            return terminal;
        }
        // The nearest below that is not there to start another: a login's shell on Windows stands under its console's host.
        var at = below.FindLastIndex(under => !HandsOn.Contains(Program(under)));
        if (at < 0)
        {
            return false;
        }
        var shell = below[at];
        var line = table.DetailsOf(shell.Pid)?.CommandLine;
        return IsLogin(entry) || Program(entry).Equals("explorer", StringComparison.OrdinalIgnoreCase) ? ProcessChain.IsOpenShell(Program(shell), line)
            : Places.Contains(Program(entry)) && (!ProcessChain.IsShell(Program(shell)) || ProcessChain.StaysOpen(Program(shell), line));
    }
}
