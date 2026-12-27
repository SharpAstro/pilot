using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The ancestors of a busy process that name its work (PIL1884): a script runner such as <c>pwsh -File chain.ps1</c> that outlives each
/// arm of a chain. A card about one arm remembers them, so a settled or dismissed card holds the next arm, which has another pid but
/// hangs under the same living runner. A terminal, an interactive shell, a Claude session or the node says nothing about the work, so
/// the walk stops there and leaves it and everything above it out.
/// </summary>
public static class ProcessChain
{
    /// <summary>The most parents a walk follows.</summary>
    internal const int MaxHops = 64;

    /// <summary>What one ancestor is to the walk.</summary>
    public enum Verdict
    {
        /// <summary>It names the work: kept, and the walk goes on.</summary>
        Counts,

        /// <summary>It says nothing, but what is above it may: left out, and the walk goes on.</summary>
        Skip,

        /// <summary>It, and everything above it, is out.</summary>
        Stop,
    }

    private static readonly HashSet<string> Shells = new(StringComparer.OrdinalIgnoreCase) { "pwsh", "powershell", "cmd", "bash", "sh", "zsh", "fish" };

    /// <summary>Whether <paramref name="program"/> (with or without <c>.exe</c>) is a shell that is known here.</summary>
    internal static bool IsShell(string program) => Shells.Contains(Bare(program));

    private static string Bare(string program) => program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? program[..^4] : program;

    private static readonly HashSet<string> Terminals = new(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsTerminal", "OpenConsole", "conhost", "mintty", "alacritty", "wezterm-gui", "wezterm", "tmux", "screen", "sshd", "login", "systemd", "launchd",
        "init", "kitty", "gnome-terminal", "konsole", "xterm", "pilot-node", "pilot",
    };

    // PowerShell options that take a value, which is not a script or a command; a prefix of two letters or more names one too.
    private static readonly string[] PowerShellValued = ["executionpolicy", "ep", "windowstyle", "w", "workingdirectory", "wd", "version", "v", "inputformat", "outputformat", "configurationname", "configurationfile", "psconsolefile", "custompipename", "settingsfile"];

    /// <summary>
    /// The ancestors of the process <paramref name="pid"/> (started <paramref name="start"/>) that count, nearest first, each with the start it
    /// has now. <paramref name="parents"/> and <paramref name="names"/> are one snapshot's; <paramref name="livePids"/> the pids of the live sessions.
    /// </summary>
    internal static CardAncestor[] Of(int pid, DateTimeOffset start, IReadOnlyDictionary<int, int> parents, IReadOnlyDictionary<int, string> names, IProcessTable table, IReadOnlySet<int> livePids, int selfPid)
    {
        var found = new List<CardAncestor>();
        var visited = new HashSet<int> { pid };
        var child = pid;
        var childStart = start;
        for (var hop = 0; hop < MaxHops; hop++)
        {
            if (!parents.TryGetValue(child, out var parent) || parent <= 4 || !visited.Add(parent) || !names.TryGetValue(parent, out var name))
            {
                break;
            }
            // A parent cannot have started after its child, with no tolerance (StrayFinder.Walk): a reused pid never matches.
            if (table.StartOf(parent) is not { } parentStart || parentStart > childStart)
            {
                break;
            }
            if (parent == selfPid || livePids.Contains(parent))
            {
                break;
            }
            var verdict = Judge(name, table.DetailsOf(parent)?.CommandLine);
            if (verdict == Verdict.Stop)
            {
                break;
            }
            if (verdict == Verdict.Counts)
            {
                found.Add(new CardAncestor { Pid = parent, Start = parentStart });
            }
            child = parent;
            childStart = parentStart;
        }
        return [.. found];
    }

    /// <summary>What an ancestor with this image <paramref name="name"/> and <paramref name="commandLine"/> (null when unreadable) is to the walk.</summary>
    internal static Verdict Judge(string name, string? commandLine)
    {
        var bare = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        if (bare.StartsWith("claude", StringComparison.OrdinalIgnoreCase) || StraySweep.NeverEnded(name) || Terminals.Contains(bare))
        {
            return Verdict.Stop;
        }
        var args = commandLine is { Length: > 0 } ? ArgumentsOf(bare, commandLine) : null;
        if (Shells.Contains(bare))
        {
            return args is { Count: > 0 } && NamesWork(bare, args) ? Verdict.Counts : Verdict.Stop;
        }
        return args is { Count: > 0 } ? Verdict.Counts : Verdict.Skip;
    }

    /// <summary>
    /// Whether it is a shell in which all that runs was typed: one that was given no script and no command. One that stays open after what it was given is none, as that may be what runs. No where its command line cannot be read.
    /// </summary>
    internal static bool IsOpenShell(string name, string? commandLine)
    {
        var bare = Bare(name);
        return Shells.Contains(bare) && commandLine is { Length: > 0 } && !NamesWork(bare, ArgumentsOf(bare, commandLine), alsoWhenItStaysOpen: true);
    }

    /// <summary>Whether it is a shell that is there for typing, also where it was given something to run first. No where its command line cannot be read.</summary>
    internal static bool StaysOpen(string name, string? commandLine)
    {
        var bare = Bare(name);
        return Shells.Contains(bare) && commandLine is { Length: > 0 } && !NamesWork(bare, ArgumentsOf(bare, commandLine));
    }

    // A shell's arguments name work when they hold a script or a command and do not keep the shell open. Only the shell's own options are
    // read: what follows the script or the command belongs to it (pwsh -File chain.ps1 -i 3).
    private static bool NamesWork(string shell, List<string> args, bool alsoWhenItStaysOpen = false)
    {
        var cmd = string.Equals(shell, "cmd", StringComparison.OrdinalIgnoreCase);
        var powerShell = shell.Equals("pwsh", StringComparison.OrdinalIgnoreCase) || shell.Equals("powershell", StringComparison.OrdinalIgnoreCase);
        var work = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var flag = arg.Length > 1 && (arg[0] == '-' || arg[0] == '/' && (cmd || powerShell)) ? arg.TrimStart('-', '/').ToLowerInvariant() : null;
            if (flag is null)
            {
                // A script path, or for PowerShell the command itself, is the first thing that is not an option.
                work = true;
                break;
            }
            if (cmd)
            {
                if (flag == "k" && !alsoWhenItStaysOpen)
                {
                    return false;
                }
                work |= flag is "c" or "r";
                continue;
            }
            if (powerShell)
            {
                if (flag.Length >= 3 && "noexit".StartsWith(flag, StringComparison.Ordinal))
                {
                    if (!alsoWhenItStaysOpen)
                    {
                        return false;
                    }
                    continue;
                }
                if ("file".StartsWith(flag, StringComparison.Ordinal) || "command".StartsWith(flag, StringComparison.Ordinal) || "encodedcommand".StartsWith(flag, StringComparison.Ordinal))
                {
                    work = true;
                    break;
                }
                if (PowerShellValued.Any(v => v == flag || flag.Length >= 2 && v.StartsWith(flag, StringComparison.Ordinal)))
                {
                    i++;
                }
                continue;
            }
            // bash, sh, zsh, fish: -i or --interactive keeps it open; -c names a command; a script path is the first plain argument.
            if (!alsoWhenItStaysOpen && (arg == "--interactive" || !arg.StartsWith("--", StringComparison.Ordinal) && arg.Contains('i')))
            {
                return false;
            }
            work |= !arg.StartsWith("--", StringComparison.Ordinal) && arg.Contains('c');
            if (TakesValue(shell, arg))
            {
                i++;
            }
        }
        return work;
    }

    // A shell option followed by its value: an rc file, an init command, a set or shopt name (also at the end of a cluster, as -euo pipefail).
    private static bool TakesValue(string shell, string arg) =>
        arg is "--rcfile" or "--init-file" or "--init-command"
        || arg == "-C" && shell.Equals("fish", StringComparison.OrdinalIgnoreCase)
        || !arg.StartsWith("--", StringComparison.Ordinal) && (arg[^1] is 'o' or 'O');

    // The arguments after the program. An unquoted program path with spaces (C:\Program Files\PowerShell\7\pwsh.exe) is several tokens:
    // it ends at the one whose file name is the image's, so its own tail is never read as a script.
    internal static List<string> ArgumentsOf(string bare, string commandLine)
    {
        var tokens = StrayFinder.SplitArgs(commandLine);
        var program = 0;
        if (tokens.Count > 1 && !commandLine.TrimStart().StartsWith('"') && tokens[0].AsSpan().IndexOfAny('/', '\\') >= 0 && !IsImage(tokens[0], bare))
        {
            for (var i = 1; i < tokens.Count && tokens[i][0] != '-'; i++)
            {
                if (IsImage(tokens[i], bare))
                {
                    program = i;
                    break;
                }
            }
        }
        return tokens.Skip(program + 1).ToList();
    }

    private static bool IsImage(string token, string bare)
    {
        var file = token[(token.LastIndexOfAny(['/', '\\']) + 1)..];
        return file.Equals(bare, StringComparison.OrdinalIgnoreCase) || file.Equals(bare + ".exe", StringComparison.OrdinalIgnoreCase);
    }
}
