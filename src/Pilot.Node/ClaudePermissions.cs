using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pilot.Node;

/// <summary>
/// The allow rules pilot's commands need in Claude Code's user settings (<c>permissions.allow</c>), so a session that runs
/// <c>pilot answer</c> or <c>pilot flight ...</c> is not stopped by a permission prompt nobody is there to answer. Allowing
/// a command only lets Claude Code run it: who may do what stays the node's (a caller without the role is refused by the node,
/// and merges and a person's cards are guarded by the node and the merge guard). Pure text in, text out, so the setup check
/// and its fix are testable without a node.
/// </summary>
public static class ClaudePermissions
{
    /// <summary>The <c>pilot</c> verbs a session runs; one rule per verb and shell tool.</summary>
    public static readonly IReadOnlyList<string> Verbs =
    [
        "update", "node", "answer", "dismiss", "settings", "job", "jobs", "cancel", "leg", "flight", "review", "tell", "say", "cards", "status", "sessions",
    ];

    /// <summary>
    /// pilot's MCP server tools (<c>mcp__pilot__answer</c> and the rest), allowed as the whole server: Claude Code reads
    /// <c>mcp__pilot</c> as every tool of that server. Only a session the node starts with these (the watchtower) gains them.
    /// </summary>
    public const string McpServerRule = "mcp__pilot";

    /// <summary>
    /// The verbs a watchtower session runs, each as narrow as its job: the card verbs whole, and of <c>flight</c>, <c>leg</c> only the
    /// sub-verbs a press of a card takes (merge, clear, fold, connect, allow-round; plan, start), so <c>update</c>, <c>node</c> and
    /// <c>flight withdraw</c> stay with the auto-mode classifier. <c>flight allow-round</c> is the review-loop card's own button and the
    /// watchtower's brief gives it that word when the points left are small; left to the classifier it was refused as undermining
    /// oversight, and PIL1347 sat held in its review loop for a day (c30387, 2026-11-25; the loop now holds on no progress, not at a third round, pilot #1371). The owner put it here.
    /// </summary>
    public static readonly IReadOnlyList<string> SessionVerbs =
    [
        "answer", "dismiss", "cards", "status", "tell", "say", "sessions", "review",
        "flight merge", "flight clear", "flight fold", "flight connect", "flight allow-round", "flight note-end", "leg plan", "leg start",
    ];

    /// <summary>
    /// The rules a watchtower session starts with (<c>--allowedTools</c>), one per verb of <see cref="SessionVerbs"/> and form, never a
    /// path-wide rule: <c>pilot &lt;verb&gt;</c> and <c>pilot.exe &lt;verb&gt;</c> as a session may write them (SE1's watchtower wrote
    /// <c>pilot.exe answer c12854 ...</c>, matched no rule and was denied, #1269), and the CLI by full path bare, in double quotes, in single quotes
    /// (the watchtower's press was refused as <c>'&lt;path&gt;' answer</c>, #1691) and (PowerShell) behind <c>&amp;</c> with each; each again with the node's <c>--node-socket</c> when it has one; plus pilot's MCP tools. They ride
    /// on the session's start, so they hold on any machine whatever its settings hold. A path-wide rule would allow every verb (update,
    /// node restart, flight withdraw).
    /// </summary>
    public static string[] SessionRules(string cliPath, string? socket = null)
    {
        var suffixes = socket is null ? new[] { "" } : ["", $" --node-socket \"{socket}\""];
        var forms = new List<string>();
        foreach (var verb in SessionVerbs)
        {
            foreach (var suffix in suffixes)
            {
                foreach (var name in new[] { "pilot", "pilot.exe", cliPath, $"\"{cliPath}\"", $"'{cliPath}'" })
                {
                    forms.Add(Rule("Bash", $"{name}{suffix} {verb}"));
                    forms.Add(Rule("PowerShell", $"{name}{suffix} {verb}"));
                    forms.Add(Rule("PowerShell", $"& {name}{suffix} {verb}"));
                }
                // The path as Git Bash writes it (/c/Users/.../pilot.exe), bare and quoted: the watchtower's allow-round written so matched no rule
                // and was refused by auto mode (pilot #1434).
                if (GitBashPath(cliPath) is { } bash)
                {
                    forms.Add(Rule("Bash", $"{bash}{suffix} {verb}"));
                    forms.Add(Rule("Bash", $"\"{bash}\"{suffix} {verb}"));
                    forms.Add(Rule("Bash", $"'{bash}'{suffix} {verb}"));
                }
            }
        }
        return [.. forms.Distinct(), McpServerRule];
    }

    /// <summary>A Windows path as Git Bash writes it (<c>C:\Users\a\pilot.exe</c> is <c>/c/Users/a/pilot.exe</c>); null for any other path.</summary>
    internal static string? GitBashPath(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/'
            ? $"/{char.ToLowerInvariant(path[0])}/{path[3..].Replace('\\', '/')}"
            : null;

    /// <summary>The shell tools Claude Code runs commands through; each rule is written for both.</summary>
    public static readonly IReadOnlyList<string> Tools = ["Bash", "PowerShell"];

    /// <summary>A rule's text: <c>Bash(pilot update:*)</c>.</summary>
    public static string Rule(string tool, string command) => $"{tool}({command}:*)";

    /// <summary>
    /// Every rule pilot wants: each of <see cref="Verbs"/> as <c>pilot &lt;verb&gt;</c>, then the node's own binary and the
    /// <c>pilot</c> CLI beside it by full path (a restart is run by path), then those paths again in double quotes, each for both
    /// <see cref="Tools"/>, in that order.
    /// </summary>
    public static IReadOnlyList<string> Rules(string nodePath)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(nodePath)) ?? "";
        var cli = Path.Combine(folder, "pilot" + Path.GetExtension(nodePath));
        // No "pilot.exe <verb>" rules here: the watchtower, the session that wrote that form (#1269), carries its own (SessionRules) on its
        // start, so the settings check reads no new rules missing after an update.
        var commands = Verbs.Select(v => $"pilot {v}").Append(nodePath);
        // The node's own binary may be the pilot CLI itself.
        if (!Path.GetFullPath(nodePath).Equals(cli, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            commands = commands.Append(cli);
        }
        // A path is also ruled in quotes, as a shell writes it ("C:\…\pilot.exe" answer …): a rule matches the command's text as
        // written, so the unquoted rule misses the quoted call and it goes to the auto-mode classifier, which denies it (#896).
        var paths = commands.Where(c => !c.StartsWith("pilot ", StringComparison.Ordinal)).ToList();
        commands = commands.Concat(paths.Select(p => $"\"{p}\""));
        return commands.SelectMany(c => Tools.Select(t => Rule(t, c))).ToList();
    }

    /// <summary>The rules of <paramref name="rules"/> that <paramref name="settings"/> does not allow yet; all of them for an empty text. Throws <see cref="JsonException"/> when the text is not a settings object.</summary>
    public static IReadOnlyList<string> Missing(string settings, IReadOnlyList<string> rules)
    {
        var allowed = Allowed(HookCommands.Parse(settings));
        return rules.Where(r => !Covered(allowed, r)).ToList();
    }

    /// <summary>
    /// The <c>permissions.deny</c> rules of <paramref name="settings"/> that remove a tool the watchtower uses (PIL1862): an exact
    /// <c>mcp__pilot__&lt;tool&gt;</c> its rules name, the whole server (<c>mcp__pilot</c>), a glob over either (<see cref="RemovesTool"/>), or a Bash or PowerShell rule of a
    /// <see cref="SessionVerbs"/> pilot verb (or of every pilot verb). Claude Code drops a denied tool from every session, the watchtower's too.
    /// In the order the file has them; empty for no deny. Throws <see cref="JsonException"/> when the text is not a settings object.
    /// Read-only: the person's deny is theirs, and nothing here removes one.
    /// </summary>
    public static IReadOnlyList<string> Shadowed(string settings)
    {
        var root = HookCommands.Parse(settings);
        if (root["permissions"] is { } permissions && permissions is not JsonObject)
        {
            throw new JsonException("permissions is not a JSON object");
        }
        var deny = (root["permissions"] as JsonObject)?["deny"];
        if (deny is null)
        {
            return [];
        }
        if (deny is not JsonArray list)
        {
            throw new JsonException("permissions.deny is not a list");
        }
        return [.. list.Where(e => e?.GetValueKind() == JsonValueKind.String).Select(e => e?.GetValue<string>().Trim() ?? "").Where(IsShadowing).Distinct(StringComparer.Ordinal)];
    }

    // The pilot MCP tools the watchtower's rules name (with the autopilot goal, the widest), read from the rules text so a new rule line is covered.
    private static readonly Lazy<IReadOnlyList<string>> WatchtowerToolsLazy = new(() => Flights.Watchtower.ToolsNamedBy(Flights.Briefs.WatchtowerRules("wt", "pilot", stream: true, autopilot: true)));

    private static IReadOnlyList<string> WatchtowerTools => WatchtowerToolsLazy.Value;

    /// <summary>
    /// Whether the deny rule <paramref name="rule"/> removes pilot's MCP tool <paramref name="tool"/> (<c>mcp__pilot__answer</c>): the tool itself, the
    /// whole server (<c>mcp__pilot</c>), or a glob over tool names (<c>mcp__pilot__*</c>, <c>mcp__pilot__flight_*</c>, <c>mcp__*</c>). Another server's
    /// name that starts the same (<c>mcp__pilot2</c>) is not it. The one answer for the setup check and the watchtower's missing-tools card.
    /// </summary>
    internal static bool RemovesTool(string rule, string tool) =>
        rule == tool
        || (rule == McpServerRule && tool.StartsWith(McpServerRule + "__", StringComparison.Ordinal))
        || (rule.Contains('*') && System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(rule, tool, ignoreCase: false));

    /// <summary>Whether one deny rule removes a tool the watchtower uses.</summary>
    private static bool IsShadowing(string rule)
    {
        if (rule.Length == 0)
        {
            return false;
        }
        if (WatchtowerTools.Any(t => RemovesTool(rule, t)))
        {
            return true;
        }
        var (tool, command) = Split(rule);
        if (!Tools.Contains(tool, StringComparer.Ordinal))
        {
            return false;
        }
        command = command.Trim();
        // A bare Bash or PowerShell denies every command, pilot's included.
        if (command.Length == 0)
        {
            return true;
        }
        if (command.EndsWith(" *", StringComparison.Ordinal))
        {
            command = command[..^2].TrimEnd();
        }
        if (command.StartsWith('&'))
        {
            command = command[1..].TrimStart();
        }
        // The command's first word is the CLI (pilot, pilot.exe or a path to it, in quotes or not); what follows is its verb.
        var space = command.Length > 0 && command[0] is '"' or '\'' ? command.IndexOf(command[0], 1) + 1 : command.IndexOf(' ');
        var exe = space <= 0 ? command : command[..space];
        var after = space <= 0 ? "" : command[space..].Trim();
        var name = Path.GetFileNameWithoutExtension(exe.Trim('"', '\'').Replace('\\', '/').Split('/')[^1]);
        if (!name.Equals("pilot", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        // Every pilot verb (Bash(pilot:*)), or one the watchtower runs, or a rule narrower than it (pilot flight merge PIL1): the verb starts the rule; or a broader one (pilot flight) that starts a verb.
        return after.Length == 0 || SessionVerbs.Any(v => after.Equals(v, StringComparison.Ordinal) || after.StartsWith(v + " ", StringComparison.Ordinal) || v.StartsWith(after + " ", StringComparison.Ordinal));
    }

    /// <summary>
    /// <paramref name="settings"/> with the missing <paramref name="rules"/> appended to <c>permissions.allow</c> (created when
    /// absent), everything else as it was and in its order. The same text back when none is missing, so a second install
    /// changes nothing. Throws <see cref="JsonException"/> on text that is not a settings object, or an <c>allow</c> that
    /// is not a list, and then there is nothing to write.
    /// </summary>
    public static string Install(string settings, IReadOnlyList<string> rules)
    {
        var root = HookCommands.Parse(settings);
        var allowed = Allowed(root);
        var missing = rules.Where(r => !Covered(allowed, r)).ToList();
        if (missing.Count == 0)
        {
            return settings;
        }

        var permissions = root["permissions"] as JsonObject ?? new JsonObject();
        root["permissions"] = permissions;
        var allow = permissions["allow"] as JsonArray ?? new JsonArray();
        permissions["allow"] = allow;
        foreach (var rule in missing)
        {
            allow.Add((JsonNode)JsonValue.Create(rule));
        }
        return HookCommands.Write(root);
    }

    /// <summary>
    /// Missing rules for a line, the commands that miss the same tools together: <c>pilot update, answer (Bash, PowerShell); C:/bin/pilot-node.exe (PowerShell)</c>.
    /// A <c>pilot &lt;verb&gt;</c> command is written as its verb after the first of the group.
    /// </summary>
    public static string Describe(IReadOnlyList<string> missing) =>
        string.Join("; ", missing
            .Select(r => Split(r))
            .GroupBy(r => r.Command)
            .Select(g => (Command: g.Key, Tools: string.Join(", ", g.Select(r => r.Tool))))
            .GroupBy(c => c.Tools)
            .Select(g =>
            {
                var commands = g.Select(c => c.Command).ToList();
                var verbs = commands.Where(c => c.StartsWith("pilot ", StringComparison.Ordinal)).Select(c => c[6..]).ToList();
                var others = commands.Where(c => !c.StartsWith("pilot ", StringComparison.Ordinal));
                var named = (verbs.Count > 0 ? [$"pilot {string.Join(", ", verbs)}"] : Array.Empty<string>()).Concat(others);
                return $"{string.Join(", ", named)} ({g.Key})";
            }));

    private static HashSet<string> Allowed(JsonObject root)
    {
        if (root["permissions"] is { } permissions && permissions is not JsonObject)
        {
            throw new JsonException("permissions is not a JSON object");
        }
        var allow = (root["permissions"] as JsonObject)?["allow"];
        if (allow is null)
        {
            return [];
        }
        return allow is JsonArray list
            ? list.Select(e => e is JsonValue v && v.TryGetValue<string>(out var entry) ? entry.Trim() : null).OfType<string>().ToHashSet(StringComparer.Ordinal)
            : throw new JsonException("permissions.allow is not a list");
    }

    /// <summary>Whether the allow list has the rule itself, or one that covers it: the whole tool (<c>Bash</c>), or every pilot verb (<c>Bash(pilot:*)</c>).</summary>
    private static bool Covered(HashSet<string> allowed, string rule)
    {
        if (allowed.Contains(rule))
        {
            return true;
        }
        var (tool, command) = Split(rule);
        return allowed.Contains(tool) || (command.StartsWith("pilot ", StringComparison.Ordinal) && allowed.Contains(Rule(tool, "pilot")));
    }

    private static (string Tool, string Command) Split(string rule)
    {
        var open = rule.IndexOf('(');
        var close = rule.EndsWith(":*)", StringComparison.Ordinal) ? rule.Length - 3 : rule.Length - 1;
        return open < 0 ? (rule, "") : (rule[..open], rule[(open + 1)..close]);
    }
}
