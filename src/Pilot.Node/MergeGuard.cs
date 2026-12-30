using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The merge guard: a <c>PreToolUse</c> hook on the tools that run a shell line (<c>Bash</c>, <c>PowerShell</c>, <c>Monitor</c>) and, for the search rule alone, on
/// <c>Grep</c>, <c>Glob</c> and <c>Read</c>, installed user-wide, that sends a node session's merges back to the node. A merge a session makes by hand (<c>gh pr merge</c>, a merge or a write of a branch over GitHub's REST or GraphQL
/// API) or a push to a default branch lands code no one reviewed on the head the node
/// would have guarded; <c>pilot flight merge</c> is the way, and the hook says so. <c>pilot-node merge-guard</c> reads the
/// hook's JSON on stdin and answers with a deny, or with nothing, and exits 0 either way: like <c>pilot-node hook</c> it runs
/// in every session on the machine, so it is fail-open, and a line it cannot read passes. It never talks to the node, and
/// the node's own processes are none of its business, since a hook sees only a Claude session's tool calls.
/// </summary>
/// <remarks>
/// What a session hands the node to run (<c>pilot run</c>, a bench, a leg's check) the node reads itself in the same way before it is queued (<see cref="DecideJob"/>), by the merge rule and the search rule. A line is read by <see cref="Reader"/>:
/// <c>MergeGuard.Shell.cs</c> splits it as its shell does, <c>MergeGuard.Reader.cs</c> follows what that shell would run, and <c>MergeGuard.Git.cs</c> and <c>MergeGuard.Gh.cs</c> know the two programs. That
/// covers the ways that come up and is never all there are: it keeps a session to the node's way of merging, and what the account may do at all is GitHub's to say.
/// </remarks>
public static partial class MergeGuard
{
    /// <summary>The command's first argument, which is also how an installed handler is told from any other.</summary>
    public const string Argument = "merge-guard";

    /// <summary>What a refusal points at.</summary>
    public const string Instead = "pilot flight merge <code> <head>";

    /// <summary>
    /// The sentence that ends every refusal of the merge guard and the test guard (one source): a deny drops the whole command line, so a file
    /// edit, a written file or a commit in the same command is gone too (tianwen #2793, #2799, #2807, #2810 and #2829 lost their edits so).
    /// </summary>
    public const string NothingRan =
        "Nothing of this command ran, its other parts included (a file edit or a file written, a commit): make those again in a command of their own, " +
        "and keep a build or a test out of any command that changes files.";

    /// <summary>The tools whose shell line the guard reads (<c>tool_name</c>); the matcher it installs names them all, and the three of the search rule. <c>Monitor</c> runs its line in the shell that <c>Bash</c> does.</summary>
    internal const string Bash = "Bash";
    internal const string PowerShell = "PowerShell";
    internal const string Monitor = "Monitor";

    /// <summary>Claude Code's own tools that search or read files, which only the search rule judges: none of them runs a line, so <see cref="ShellCall"/> knows none.</summary>
    internal const string Grep = "Grep";
    internal const string Glob = "Glob";
    internal const string Read = "Read";

    /// <summary>The <c>PreToolUse</c> matcher the guard is installed under.</summary>
    internal const string Matcher = Bash + "|" + PowerShell + "|" + Monitor + "|" + Grep + "|" + Glob + "|" + Read;

    /// <summary>Runs git in a folder and gives its trimmed output, or null when it failed; a test replaces it.</summary>
    public delegate string? GitQuery(string folder, IReadOnlyList<string> args);

    internal static readonly string[] Wrappers = ["sudo", "command", "env", "time", "nohup", "exec", "builtin", "nice", "timeout", "xargs"];

    /// <summary>The words of shell syntax that can stand in front of a command (<c>if gh pr checks 1; then gh pr merge 1; fi</c>, <c>! cmd</c>, <c>{ cmd; }</c>) and are not the program.</summary>
    private static readonly string[] Keywords = ["if", "then", "else", "elif", "while", "until", "do", "!", "{"];

    /// <summary>How many words a wrapper takes of its own after its flags and before the program (<c>timeout 60 gh ...</c>: the duration).</summary>
    private static readonly Dictionary<string, int> WrapperPositionals = new(StringComparer.Ordinal) { ["timeout"] = 1 };

    /// <summary>The flags of a wrapper that take a value in the next word, so the value is skipped with the flag.</summary>
    private static readonly Dictionary<string, string[]> WrapperValueFlags = new(StringComparer.Ordinal)
    {
        ["sudo"] = ["-u", "-g", "-h", "-p", "-C", "-D", "-R", "-T", "-U", "--user", "--group", "--host", "--prompt", "--close-from", "--chdir", "--chroot", "--command-timeout", "--other-user"],
        ["env"] = ["-u", "-C", "--unset", "--chdir"],
        ["nice"] = ["-n", "--adjustment"],
        ["timeout"] = ["-k", "-s", "--kill-after", "--signal"],
        ["xargs"] = ["-I", "-n", "-L", "-P", "-s", "-d", "-E", "-a", "--max-args", "--max-procs", "--max-lines", "--max-chars", "--delimiter", "--eof", "--arg-file"],
    };

    internal static readonly string[] Shells = ["bash", "sh", "zsh", "dash"];

    /// <summary>
    /// The hook's whole run: stdin in, the answer (if any) on <paramref name="stdout"/>, and 0. It holds three rules behind the one
    /// installed handler: the merge rule and the search rule (<see cref="Decide"/>) and the test rule (<see cref="TestGuard"/>, which refuses a direct
    /// <c>dotnet test</c> in a session the node started), so setup installs and checks one entry, not three.
    /// </summary>
    /// <param name="roster">The roster of node-started sessions; null takes the default data folder's.</param>
    /// <param name="places">The places of the search rule; null takes this machine's.</param>
    public static async Task<int> RunAsync(Stream stdin, TextWriter stdout, GitQuery? git = null, string? roster = null, SearchPlaces? places = null)
    {
        try
        {
            using var reader = new StreamReader(stdin, Encoding.UTF8);
            var json = await reader.ReadToEndAsync();
            bool OfTheNode() => TestGuard.IsNodeSession(json, rosterFile: roster);
            if ((Decide(json, git, isNodeSession: OfTheNode, places: places ?? SearchPlaces.Real()) ?? TestGuard.Decide(json, OfTheNode)) is { } reason)
            {
                await stdout.WriteAsync(Answer(reason));
                await stdout.FlushAsync();
            }
        }
        catch (Exception)
        {
            // Fail-open: see above.
        }
        return 0;
    }

    /// <summary>
    /// Whether a session in <paramref name="folder"/> is one the node started, whose merges are the node's: a worker, planner,
    /// validator or reviewer in a plane (<c>.claude/worktrees/&lt;name&gt;</c>, a flight's or a PR review's), or the watchtower in
    /// its folder. The person's own session, and one they steer, merges as they say: a reviewed, passed PR is
    /// theirs to merge from anywhere, and a guard on every session sent the night's passed PRs nowhere (SE1, 2026-10-26).
    /// A session of the node's stays one when it works in another folder: <see cref="TestGuard.IsNodeSession"/> knows it then.
    /// </summary>
    /// <param name="watchtowerFolder">The watchtower's folder when the caller is the node (from its options); null reads <c>PILOT_WATCHTOWER_FOLDER</c>, as the hook process does.</param>
    public static bool Guarded(string folder, string? watchtowerFolder = null)
    {
        var path = folder.Replace('\\', '/').TrimEnd('/');
        if (path.Contains("/.claude/worktrees/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var watchtower = (watchtowerFolder ?? Environment.GetEnvironmentVariable("PILOT_WATCHTOWER_FOLDER")) is { Length: > 0 } given
            ? given.Replace('\\', '/').TrimEnd('/')
            : null;
        return watchtower is not null
            ? string.Equals(path, watchtower, StringComparison.OrdinalIgnoreCase)
            : path.EndsWith("/pilot2/watchtower", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The deny as Claude Code reads it on stdout (code.claude.com/docs/en/hooks, PreToolUse).</summary>
    public static string Answer(string reason) =>
        HookCommands.Write(new JsonObject
        {
            ["hookSpecificOutput"] = new JsonObject
            {
                ["hookEventName"] = "PreToolUse",
                ["permissionDecision"] = "deny",
                ["permissionDecisionReason"] = reason,
            },
        });

    /// <summary>
    /// Why the PreToolUse input <paramref name="hookJson"/> is refused, or null to let it through: a shell call
    /// (<see cref="ShellCall"/>) of a node session whose command line has a part that merges, or writes to a default branch, or, given <paramref name="places"/>, a call of
    /// any session with a part that searches too widely (<c>MergeGuard.Search.cs</c>) or a <c>Grep</c>, <c>Glob</c> or <c>Read</c> that does (<c>MergeGuard.SearchTools.cs</c>).
    /// A line that is not JSON, or any other tool's call, passes.
    /// </summary>
    /// <param name="machine">The machine's prefix, when the caller knows it (a test); else it is resolved only if a <c>claude --bg</c> start needs it.</param>
    /// <param name="isNodeSession">Whether the node started the session, whatever folder it is in now; asked when its folder does not say so (<see cref="Guarded"/>).</param>
    /// <param name="ghAlias">What one of gh's aliases stands for; null reads gh's own settings (<see cref="GhAliases"/>).</param>
    public static string? Decide(string hookJson, GitQuery? git = null, string? machine = null, string? watchtowerFolder = null, Func<bool>? isNodeSession = null, Func<string, string?>? ghAlias = null, SearchPlaces? places = null)
    {
        try
        {
            if (ShellCall(hookJson) is not var (command, powershell, cwd))
            {
                return places is null ? null : SearchToolReason(hookJson, places);
            }
            var folder = cwd ?? Environment.CurrentDirectory;
            var merges = Guarded(folder, watchtowerFolder) || isNodeSession?.Invoke() == true;
            return merges || places is not null ? Reason(command, folder, powershell, git, ghAlias, machine, JobFolder(hookJson), merges, places) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The shell line in a PreToolUse input, whether PowerShell runs it (a session's main shell on Windows, with a quoting of its own), and the folder the session is in; null for any other tool's call, and for
    /// one with no line, as a <c>Monitor</c> on a socket is.
    /// </summary>
    internal static (string Command, bool PowerShell, string? Folder)? ShellCall(string hookJson) =>
        JsonNode.Parse(hookJson) is JsonObject root
        && Text(root["tool_name"]) is (Bash or PowerShell or Monitor) and var tool
        && root["tool_input"] is JsonObject input
        && Text(input["command"]) is { Length: > 0 } command
            ? (command, tool == PowerShell, Text(root["cwd"]) is { Length: > 0 } cwd ? cwd : null)
            : null;

    /// <summary>
    /// The folder that Claude Code gives the background session of a PreToolUse input for what it makes meanwhile, which its lines name as <c>CLAUDE_JOB_DIR</c>: under the config folder, by the start of the
    /// session's id. The variable is in the session's environment, not in the one the guard runs in.
    /// </summary>
    internal static string? JobFolder(string hookJson) =>
        Text((JsonNode.Parse(hookJson) as JsonObject)?["session_id"]) is { Length: >= 8 } session && session[..8].All(char.IsAsciiLetterOrDigit)
            ? Path.Combine(Flights.ClaudeProjectFolders.ConfigDir(), "jobs", session[..8])
            : null;

    internal static string? Text(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String ? node.GetValue<string>() : null;

    /// <summary>
    /// The machine's prefix as the node resolves it, without asking the node: the setting it saved in the default data folder,
    /// else <c>PILOT_MACHINE</c>, else the machine name's. A node run with <c>--machine</c> or another data folder is not seen
    /// from here, which the node's own setup avoids by saving the prefix.
    /// </summary>
    internal static string Machine()
    {
        try
        {
            if (NodeSettings.Read(NodeSettings.PathIn(NodeSocket.DefaultDataFolder)).Machine is { Length: > 0 } saved)
            {
                return saved;
            }
        }
        catch (Exception)
        {
            // Fail-open: an unreadable file is no setting.
        }
        return MachinePrefixes.Normalise(Environment.GetEnvironmentVariable("PILOT_MACHINE")) ?? MachinePrefixes.FromName(Environment.MachineName);
    }

    /// <summary>
    /// A background session a session starts itself (<c>claude --bg -n NAME</c>) is named with the machine's prefix, as the node's
    /// own are (<c>de1-&lt;flight or card&gt;-nudge</c>), so the fleet's sessions are told apart; a name without it is refused, naming the one to use.
    /// A call with no <c>--bg</c> or no name is none of the guard's business.
    /// </summary>
    private static string? ClaudeReason(List<string> args, Lazy<string> machine)
    {
        if (!args.Contains("--bg") || SessionName(args) is not { Length: > 0 } name)
        {
            return null;
        }
        var prefix = machine.Value.ToLowerInvariant() + "-";
        return name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? null
            : $"A background session's name starts with the machine's prefix, so the fleet's sessions can be told apart. Start it as `claude --bg -n {prefix}{name}` (<machine>-<flight or card>-<what>, e.g. {prefix}<flight or card>-nudge). {NothingRan}";
    }

    // -n NAME, --name NAME and --name=NAME.
    private static string? SessionName(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-n" or "--name")
            {
                return i + 1 < args.Count ? args[i + 1] : null;
            }
            if (args[i].StartsWith("--name=", StringComparison.Ordinal))
            {
                return args[i]["--name=".Length..];
            }
        }
        return null;
    }

    // bash -c's script: the word after the flag, which may be one of several in a word (-lc, -ec, -xc: login, errexit and so on, then c).
    internal static string? ShellScript(List<string> args)
    {
        var at = args.FindIndex(a => a.Length > 1 && a[0] == '-' && a[1..].All(char.IsAsciiLetter) && a.Contains('c'));
        return at >= 0 && at + 1 < args.Count ? args[at + 1] : null;
    }

    // pwsh -c / -Command's script: the word after the flag, or everything after it (-Command takes the rest of the line).
    internal static string? NestedPowerShell(List<string> args)
    {
        var at = args.FindIndex(a => a.StartsWith('-') && a.Length > 1 && ("command".StartsWith(a[1..], StringComparison.OrdinalIgnoreCase) && a.Length <= 8 || a.Equals("-c", StringComparison.OrdinalIgnoreCase)));
        return at >= 0 && at + 1 < args.Count ? string.Join(' ', args.Skip(at + 1)) : null;
    }

    internal static string Resolve(string folder, string to)
    {
        try
        {
            return Path.GetFullPath(Path.Combine(folder, ShellPath(to, OperatingSystem.IsWindows(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return folder;
        }
    }

    /// <summary>
    /// A path as the shell wrote it, as the machine reads it: <c>~</c> and <c>$HOME</c> are the user's folder, and on Windows Git Bash's
    /// <c>/c/Users/x</c> is <c>C:\Users\x</c> (the Bash tool there is Git Bash), which <see cref="Path.GetFullPath(string)"/> would read as a
    /// folder of the current drive. Any other path is as written.
    /// </summary>
    internal static string ShellPath(string path, bool windows, string home)
    {
        foreach (var prefix in new[] { "~", "$HOME", "${HOME}" })
        {
            if (home.Length > 0 && path.StartsWith(prefix, StringComparison.Ordinal) && (path.Length == prefix.Length || path[prefix.Length] is '/' or '\\'))
            {
                return home + path[prefix.Length..];
            }
        }
        if (windows && path.Length >= 2 && path[0] == '/' && char.IsAsciiLetter(path[1]) && (path.Length == 2 || path[2] == '/'))
        {
            return char.ToUpperInvariant(path[1]) + ":" + (path.Length == 2 ? "\\" : path[2..]);
        }
        return path;
    }

    private static string Merge(string what) =>
        $"{what} merges from outside the node. Merge through it instead: `{Instead}` (or the Merge button on the flight's card), which guards on the head that was reviewed and lands the flight. {NothingRan}";

    // gh's -R and --repo take a value: the group word ("pr", "api") is the first word that is neither a flag nor that value.
    private static int Group(List<string> args, out string? group)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is "-R" or "--repo")
            {
                i++;
            }
            else if (!args[i].StartsWith('-'))
            {
                group = args[i];
                return i;
            }
        }
        group = null;
        return -1;
    }

    // The word from <from> on that is not a flag; -R and --repo take a value ("gh pr -R o/r merge 1" is a merge).
    private static string? Subcommand(List<string> args, int from)
    {
        for (var i = from; i < args.Count; i++)
        {
            if (args[i] is "-R" or "--repo")
            {
                i++;
            }
            else if (!args[i].StartsWith('-'))
            {
                return args[i];
            }
        }
        return null;
    }

    private static string Push(string what) =>
        $"A push to the default branch goes through a PR, not around it ({what}). Push a flight branch and merge it through the node: `{Instead}`. For a change another repo needs, record `pilot follow-up <owner/name> --package`: the node then pushes that repo's flight and opens its PR. {NothingRan}";

    /// <summary>The program's words with leading <c>VAR=x</c> assignments, shell keywords (<c>then</c>, <c>do</c>, <c>!</c>...) and wrappers (<c>sudo</c>, <c>env</c>, <c>timeout 60</c>, <c>xargs</c>...) taken off.</summary>
    internal static List<string> Strip(List<string> segment, bool powershell = false)
    {
        var words = segment;
        var i = 0;
        while (i < words.Count)
        {
            if (powershell && PowerShellAssignment(words, i) is { } skip)
            {
                // $out = gh pr merge 1: the variable and the = are no program; "$out=gh" is one word with the program in its tail.
                if (skip.Tail.Length > 0)
                {
                    words = [.. words[..i], skip.Tail, .. words[(i + 1)..]];
                }
                else
                {
                    i += skip.Words;
                }
            }
            else if (words[i].Contains('=') && !words[i].StartsWith('=') && words[i].IndexOf('=') is var eq && words[i][..eq].All(c => char.IsLetterOrDigit(c) || c == '_'))
            {
                i++;
            }
            else if (Keywords.Contains(words[i]))
            {
                i++;
            }
            else if (Wrappers.Contains(Name(words[i])))
            {
                var wrapper = Name(words[i]);
                var valued = WrapperValueFlags.GetValueOrDefault(wrapper, []);
                i++;
                while (i < words.Count && words[i].StartsWith('-'))
                {
                    // A flag that takes a value (sudo -u root, env -u NAME, nice -n 5) takes the next word too: it is not the program.
                    i += valued.Contains(words[i]) ? 2 : 1;
                }
                i += WrapperPositionals.GetValueOrDefault(wrapper);
            }
            else
            {
                break;
            }
        }
        // A wrapper's flag or positional may be missing (a bare `timeout`), so the count can pass the end.
        return words[Math.Min(i, words.Count)..];
    }

    // $name =, $name=, $env:NAME += and the like at <i>: how many words the assignment's variable and operator take (the text after the = in the same word is the program's, in Tail).
    private static (int Words, string Tail)? PowerShellAssignment(List<string> words, int i)
    {
        if (!words[i].StartsWith('$'))
        {
            return null;
        }
        if (AssignmentTarget().Match(words[i]) is { Success: true } same)
        {
            return (1, same.Groups["rest"].Value);
        }
        return i + 1 < words.Count && AssignmentVariable().IsMatch(words[i]) && AssignmentOperator().IsMatch(words[i + 1]) ? (2, "") : null;
    }

    [GeneratedRegex(@"^\$\{?[\w:.]+\}?(\[[^\]]*\])?[+\-*/%]?=(?<rest>.*)$", RegexOptions.Singleline)]
    private static partial Regex AssignmentTarget();

    [GeneratedRegex(@"^\$\{?[\w:.]+\}?(\[[^\]]*\])?$")]
    private static partial Regex AssignmentVariable();

    [GeneratedRegex(@"^[+\-*/%]?=$")]
    private static partial Regex AssignmentOperator();

    /// <summary>A program's name: no folder, no <c>.exe</c>.</summary>
    internal static string Name(string program)
    {
        var name = program[(program.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    internal static string? RunGit(string folder, IReadOnlyList<string> args)
    {
        try
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = folder, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            // The node never reads LFS content, so none is fetched (see GitCli: 59 git-lfs runs in 30 minutes on DE1, 2026-10-29).
            start.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"{start.FileName} did not start");
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(2)))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }
            return process.ExitCode == 0 ? output.Result.Trim() : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// The handler pilot installs. With a hooks port and token, an HTTP hook to the node's guard route (#1811), so a Bash call
    /// starts no process. The timeout is 5 s, above the guard's 2 s per git call, because a deny that arrives after the timeout is
    /// lost and the call runs. <c>X-Pilot-Session</c> is the env witness the route reads (<c>$PILOT_SESSION</c>, allowed below). Else the
    /// node binary run as <c>merge-guard</c>, exec-form, in step with the session (a deny is never read from an async hook).
    /// </summary>
    private static JsonObject Handler(string nodePath, int port, string? token) =>
        port > 0 && token is { Length: > 0 }
            ? new JsonObject
            {
                ["type"] = "http",
                ["url"] = HookCommands.HooksUrl(port, NodeWire.HooksGuardRoute),
                // Literal token, not through settings' env: see HookCommands.Entry.
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + token, ["X-Pilot-Session"] = "$PILOT_SESSION" },
                ["allowedEnvVars"] = new JsonArray("PILOT_SESSION"),
                ["timeout"] = 5,
            }
            : new JsonObject
            {
                ["type"] = "command",
                ["command"] = nodePath,
                ["args"] = new JsonArray(Argument),
                ["timeout"] = 10,
            };

    private static JsonObject Entry(string nodePath, int port, string? token) => new() { ["matcher"] = Matcher, ["hooks"] = new JsonArray(Handler(nodePath, port, token)) };

    /// <summary>A handler this installs: a <c>pilot-node</c> binary run with <c>merge-guard</c> first, or an HTTP hook to the guard route on loopback.</summary>
    internal static bool IsOurs(JsonNode? handler) => IsCommand(handler) || HookCommands.IsLoopbackHttp(handler, NodeWire.HooksGuardRoute);

    /// <summary>A <c>pilot-node merge-guard</c> command handler.</summary>
    internal static bool IsCommand(JsonNode? handler) =>
        handler is JsonObject h
        && h["command"] is JsonValue { } commandValue && commandValue.TryGetValue<string>(out var command)
        && HookCommands.BinaryName(command).Equals("pilot-node", StringComparison.OrdinalIgnoreCase)
        && h["args"] is JsonArray { Count: > 0 } args
        && args[0] is JsonValue { } first && first.TryGetValue<string>(out var firstArg)
        && firstArg == Argument;

    /// <summary>Whether <paramref name="settings"/> holds the guard as a command, which starts pilot-node on every Bash call.</summary>
    internal static bool HasCommand(string settings) =>
        settings.Trim().Length > 0 && HookCommands.Parse(settings)["hooks"] is JsonObject { } hooks && hooks["PreToolUse"] is JsonArray entries
        && entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Any(IsCommand);

    /// <summary>
    /// <paramref name="settings"/> with the guard on <c>PreToolUse</c> for every tool that <see cref="Matcher"/> names, running
    /// <paramref name="nodePath"/>: added when missing and replaced when it is another path's or an older entry for fewer tools
    /// (so the fix of a stale guard widens it), and nothing else touched (the entry stays where it is,
    /// so it does not trade places with pilot's own PreToolUse hook on each install). The same text back when it is in
    /// already, so a second install changes nothing.
    /// </summary>
    public static string Install(string settings, string nodePath, int port = 0, string? token = null)
    {
        var root = HookCommands.Parse(settings);
        var hooks = root["hooks"] as JsonObject ?? new JsonObject();
        root["hooks"] = hooks;
        var entries = hooks["PreToolUse"] as JsonArray ?? new JsonArray();
        hooks["PreToolUse"] = entries;

        var desired = Entry(nodePath, port, token);
        var ours = entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Count(IsOurs);
        if (ours == 1 && entries.Any(e => JsonNode.DeepEquals(e, desired)))
        {
            return settings;
        }
        // One entry of the guard alone is widened where it stands; anything else is taken out and added anew.
        var at = -1;
        for (var i = 0; i < entries.Count; i++)
        {
            if (ours == 1 && entries[i] is JsonObject { } entry && entry["hooks"] is JsonArray { Count: 1 } handlers && IsOurs(handlers[0]))
            {
                at = i;
            }
        }
        if (at >= 0)
        {
            entries[at] = desired;
        }
        else
        {
            HookCommands.RemoveOurs(entries, IsOurs);
            entries.Add((JsonNode)desired);
        }
        return HookCommands.Write(root);
    }

    /// <summary>Whether <paramref name="settings"/> holds the guard under a matcher that leaves out <c>Grep</c>, <c>Glob</c> or <c>Read</c>, as an earlier pilot installed it.</summary>
    internal static bool HasOlderMatcher(string settings) =>
        settings.Trim().Length > 0 && HookCommands.Parse(settings)["hooks"] is JsonObject { } hooks && hooks["PreToolUse"] is JsonArray entries
        && entries.OfType<JsonObject>().Any(e => e["hooks"] is JsonArray handlers && handlers.Any(IsOurs)
            && Text(e["matcher"]) is { Length: > 0 } matcher && matcher != "*" && new[] { Grep, Glob, Read }.Except(matcher.Split('|')).Any());

    /// <summary>Whether <paramref name="settings"/> has exactly this guard for <paramref name="nodePath"/>, as <see cref="Install"/> writes it.</summary>
    public static bool Installed(string settings, string nodePath, int port = 0, string? token = null) =>
        settings.Trim().Length > 0 && ReferenceEquals(Install(settings, nodePath, port, token), settings);

    /// <summary><paramref name="settings"/> without the guard, an event left with none dropped, and nothing else touched.</summary>
    public static string Remove(string settings)
    {
        if (settings.Trim().Length == 0 || HookCommands.Parse(settings) is not { } root || root["hooks"] is not JsonObject hooks
            || hooks["PreToolUse"] is not JsonArray entries || !HookCommands.RemoveOurs(entries, IsOurs))
        {
            return settings;
        }
        if (entries.Count == 0)
        {
            hooks.Remove("PreToolUse");
        }
        if (hooks.Count == 0)
        {
            root.Remove("hooks");
        }
        return HookCommands.Write(root);
    }
}
