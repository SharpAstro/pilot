using System.Text.Json;
using System.Text.Json.Nodes;

namespace Pilot.Node.Sessions;

/// <summary>
/// One always-allow rule of the watchtower (PIL1857): what a person allowed for good, no wider than the prompt they answered. Stored in
/// <c>watchtower-allowed.json</c>, so every member is nullable or defaulted (PILOT.md, Stored records).
/// </summary>
public sealed record AllowRule
{
    /// <summary>The command's start: matches that command and the same command with more words, never a compound one.</summary>
    public const string Prefix = "prefix";

    /// <summary>The call's one line, exactly (a whole command, a file path, a url, a query).</summary>
    public const string Exact = "exact";

    /// <summary>A WebFetch url's host, whatever the path.</summary>
    public const string Host = "host";

    /// <summary>The tool whole, for a tool whose call names nothing.</summary>
    public const string ToolWhole = "tool";

    /// <summary>The rule's id: what a revoke names.</summary>
    public string Id { get => field ?? ""; init => field = value; } = "";

    /// <summary>The tool it covers (<c>Bash</c>, <c>WebFetch</c>).</summary>
    public string Tool { get => field ?? ""; init => field = value; } = "";

    /// <summary>What <see cref="Value"/> is: <see cref="Prefix"/>, <see cref="Exact"/>, <see cref="Host"/> or <see cref="ToolWhole"/>.</summary>
    public string Match { get => field ?? ToolWhole; init => field = value; } = ToolWhole;

    /// <summary>The command start, line, path or host the rule matches; empty for <see cref="ToolWhole"/>.</summary>
    public string Value { get => field ?? ""; init => field = value; } = "";

    /// <summary>The rule in plain words (<see cref="PermissionAsks.RuleWords"/>).</summary>
    public string Words { get => field ?? ""; init => field = value; } = "";

    /// <summary>When it was added; null when the file did not say.</summary>
    public DateTimeOffset? AddedAt { get; init; }

    /// <summary>Who added it; empty when the file did not say.</summary>
    public string AddedBy { get => field ?? ""; init => field = value; } = "";
}

/// <summary>
/// The watchtower's always-allow rules: the pure parts (forming a rule from an ask, matching an ask against one, reading and writing the
/// list) and the list itself, kept in a file. Readers take the list as one immutable array, never under a lock; the one writer path
/// (<see cref="AddAsync"/>) swaps it whole after the file is written.
/// </summary>
public sealed class AllowRules
{
    private static readonly char[] CompoundChars = [';', '&', '|', '\n', '\r', '`', '<', '>'];

    private readonly string _path;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private AllowRule[] _rules = [];

    /// <summary>Why the file could not be read; null when it was read or is absent. While set, no rule applies and none is kept.</summary>
    public string? Problem { get; }

    /// <summary>Loads <paramref name="path"/>: a missing file is no rules; one that does not read is left as it is and applies no rule (<see cref="Problem"/>).</summary>
    public AllowRules(string path)
    {
        _path = path;
        if (!File.Exists(path))
        {
            return;
        }
        try
        {
            _rules = Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            Problem = $"{path} does not read ({ex.Message}); it is left as it is and no always-allow rule applies until it is fixed or removed";
        }
    }

    /// <summary>The rules kept now, oldest first.</summary>
    public IReadOnlyList<AllowRule> Rules => Volatile.Read(ref _rules);

    /// <summary>Whether a kept rule matches <paramref name="ask"/>; never for a question, and never while the file does not read.</summary>
    public bool Allows(PendingAsk ask) => Find(ask) is not null;

    /// <summary>The first kept rule that matches <paramref name="ask"/>.</summary>
    public AllowRule? Find(PendingAsk ask) => ask.IsQuestion || Problem is not null ? null : Volatile.Read(ref _rules).FirstOrDefault(r => Matches(r, ask));

    /// <summary>
    /// Keeps <paramref name="rule"/> (written to the file first, then the list is swapped whole). Null when kept or already there; otherwise why not.
    /// </summary>
    public async Task<string?> AddAsync(AllowRule rule, CancellationToken cancellationToken)
    {
        if (Problem is { } problem)
        {
            return problem;
        }
        await _writer.WaitAsync(cancellationToken);
        try
        {
            var current = Volatile.Read(ref _rules);
            if (current.Any(r => Same(r, rule)))
            {
                return null;
            }
            AllowRule[] next = [.. current, rule];
            try
            {
                if (Path.GetDirectoryName(_path) is { Length: > 0 } folder)
                {
                    Directory.CreateDirectory(folder);
                }
                OwnerOnlyFile.WriteAllText(_path, Serialize(next));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"the rule could not be written to {_path}: {ex.Message}";
            }
            Volatile.Write(ref _rules, next);
            return null;
        }
        finally
        {
            _writer.Release();
        }
    }

    /// <summary>
    /// Drops the rule <paramref name="id"/> (the file is written first, then the list is swapped whole). Returns the dropped rule, or null with
    /// <paramref name="error"/> saying why not: an unknown id names the kept ones.
    /// </summary>
    public async Task<(AllowRule? Dropped, string? Error)> RemoveAsync(string id, CancellationToken cancellationToken)
    {
        if (Problem is { } problem)
        {
            return (null, problem);
        }
        await _writer.WaitAsync(cancellationToken);
        try
        {
            var current = Volatile.Read(ref _rules);
            if (current.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal)) is not { } found)
            {
                return (null, current.Length == 0
                    ? $"no always-allow rule '{id}': none is kept"
                    : $"no always-allow rule '{id}': the kept ones are {string.Join(", ", current.Select(r => $"{r.Id} ({r.Words})"))}");
            }
            AllowRule[] next = [.. current.Where(r => !ReferenceEquals(r, found))];
            try
            {
                OwnerOnlyFile.WriteAllText(_path, Serialize(next));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (null, $"the rule could not be dropped from {_path}: {ex.Message}");
            }
            Volatile.Write(ref _rules, next);
            return (found, null);
        }
        finally
        {
            _writer.Release();
        }
    }

    /// <summary>The file the rules are kept in.</summary>
    public string FilePath => _path;

    private static bool Same(AllowRule a, AllowRule b) =>
        a.Tool == b.Tool && a.Match == b.Match && string.Equals(a.Value, b.Value, ComparisonFor(a.Tool, a.Match));

    private static readonly HashSet<string> FileTools = new(StringComparer.Ordinal) { "Read", "Edit", "Write", "MultiEdit", "NotebookEdit", "Glob", "Grep" };

    // A path is compared ignoring case on Windows, a host always; a command never (a changed case is another command).
    private static StringComparison ComparisonFor(string tool, string match) =>
        match is AllowRule.Exact && FileTools.Contains(tool) && OperatingSystem.IsWindows() || match is AllowRule.Host ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// The rule <paramref name="ask"/> would keep, no wider than the prompt; null for a question, and for a shell call that names no command
    /// (a rule for the whole shell would allow everything).
    /// </summary>
    public static AllowRule? FormOf(PendingAsk ask, string id, DateTimeOffset at, string by)
    {
        if (ask.IsQuestion)
        {
            return null;
        }
        var summary = ask.Summary?.Trim();
        string match, value;
        switch (ask.Tool)
        {
            case "Bash" or "PowerShell":
                if (summary is not { Length: > 0 })
                {
                    return null;
                }
                if (ask.SuggestedPrefix is { Length: > 0 } prefix && !IsCompound(prefix))
                {
                    (match, value) = (AllowRule.Prefix, prefix.Trim());
                }
                else
                {
                    (match, value) = (AllowRule.Exact, summary);
                }
                break;
            case "WebFetch" when summary is { Length: > 0 } && Uri.TryCreate(summary, UriKind.Absolute, out var url) && url.Host.Length > 0:
                (match, value) = (AllowRule.Host, url.Host);
                break;
            default:
                (match, value) = summary is { Length: > 0 } ? (AllowRule.Exact, summary) : (AllowRule.ToolWhole, "");
                break;
        }
        return new AllowRule { Id = id, Tool = ask.Tool, Match = match, Value = value, Words = PermissionAsks.RuleWords(ask.Tool, match, value), AddedAt = at, AddedBy = by };
    }

    /// <summary>Whether <paramref name="rule"/> covers <paramref name="ask"/>.</summary>
    public static bool Matches(AllowRule rule, PendingAsk ask)
    {
        if (ask.IsQuestion || rule.Tool != ask.Tool)
        {
            return false;
        }
        var summary = ask.Summary?.Trim();
        switch (rule.Match)
        {
            case AllowRule.ToolWhole:
                return summary is null;
            case AllowRule.Exact:
                return summary is not null && string.Equals(summary, rule.Value, ComparisonFor(rule.Tool, AllowRule.Exact));
            case AllowRule.Host:
                return summary is not null && Uri.TryCreate(summary, UriKind.Absolute, out var url) && string.Equals(url.Host, rule.Value, StringComparison.OrdinalIgnoreCase);
            case AllowRule.Prefix:
                // A prefix is the start of one command: more words after it are fine, a second command or a redirection is not.
                return summary is not null && !IsCompound(summary) && rule.Value.Length > 0 && summary.StartsWith(rule.Value, StringComparison.Ordinal)
                    && (summary.Length == rule.Value.Length || char.IsWhiteSpace(summary[rule.Value.Length]));
            default:
                return false;
        }
    }

    /// <summary>Whether a shell line holds more than one command or a redirection: <c>; &amp; |</c>, a newline, a backtick, <c>$(</c>, <c>&lt;</c> or <c>&gt;</c>.</summary>
    public static bool IsCompound(string command) => command.IndexOfAny(CompoundChars) >= 0 || command.Contains("$(", StringComparison.Ordinal);

    private static AllowRule[] Parse(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
        {
            throw new JsonException("not a JSON object");
        }
        if (root["rules"] is not JsonArray list)
        {
            return [];
        }
        return [.. list.OfType<JsonObject>().Select(o => new AllowRule
        {
            Id = Text(o, "id"),
            Tool = Text(o, "tool"),
            Match = Text(o, "match") is { Length: > 0 } m ? m : AllowRule.ToolWhole,
            Value = Text(o, "value"),
            Words = Text(o, "words"),
            AddedAt = Text(o, "addedAt") is { Length: > 0 } at && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when : null,
            AddedBy = Text(o, "addedBy"),
        }).Where(r => r.Tool.Length > 0)];
    }

    private static string Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static string Serialize(IEnumerable<AllowRule> rules) =>
        new JsonObject
        {
            ["rules"] = new JsonArray([.. rules.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Id, ["tool"] = r.Tool, ["match"] = r.Match, ["value"] = r.Value, ["words"] = r.Words,
                ["addedAt"] = r.AddedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["addedBy"] = r.AddedBy,
            })]),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}
