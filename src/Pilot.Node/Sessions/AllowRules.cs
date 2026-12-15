using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// One always-allow rule of the watchtower (PIL1857): what a person allowed for good, no wider than the prompt they answered. Stored in
/// <c>watchtower-allowed.json</c>, so every member is nullable or defaulted (PILOT.md, Stored records).
/// </summary>
public sealed record AllowRule
{
    /// <summary>The command's start: matches that command and the same command with more words, never a compound one.</summary>
    public const string Prefix = "prefix";

    /// <summary>The call's one line, exactly (a whole command, a file path, a search's words): only for the tools whose line says all that matters.</summary>
    public const string Exact = "exact";

    /// <summary>A WebFetch url's host, whatever the path.</summary>
    public const string Host = "host";

    /// <summary>The whole input, exactly, as <see cref="AllowRules.InputText"/> writes it: for every other tool, whose one line says only a part of what it does.</summary>
    public const string Input = "input";

    /// <summary>The tool given nothing (an empty input): another call of it that is given something still asks.</summary>
    public const string ToolWhole = "tool";

    /// <summary>The rule's id: what a revoke names.</summary>
    public string Id { get => field ?? ""; init => field = value; } = "";

    /// <summary>The tool it covers (<c>Bash</c>, <c>WebFetch</c>).</summary>
    public string Tool { get => field ?? ""; init => field = value; } = "";

    /// <summary>What <see cref="Value"/> is: <see cref="Prefix"/>, <see cref="Exact"/>, <see cref="Host"/>, <see cref="Input"/> or <see cref="ToolWhole"/>.</summary>
    public string Match { get => field ?? ToolWhole; init => field = value; } = ToolWhole;

    /// <summary>The command start, line, path, host or input the rule matches; empty for <see cref="ToolWhole"/>.</summary>
    public string Value { get => field ?? ""; init => field = value; } = "";

    /// <summary>Whether the shell call it was kept from asked to run outside the sandbox: such a rule covers only such calls, and a rule without it never does. Null reads as no.</summary>
    public bool? Unsandboxed { get; init; }

    /// <summary>The rule in plain words, whole (<see cref="PermissionAsks.RuleWords"/>).</summary>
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
    private static readonly char[] CompoundChars = [';', '&', '|', '\n', '\r', '`', '<', '>', '(', ')', '{', '}'];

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
                Save(next);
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
    /// Drops the rule <paramref name="id"/> (the file is written first, then the list is swapped whole). Returns the dropped rule, or null with an error:
    /// why not (an unknown id names the kept ones).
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
                Save(next);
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

    // Written beside the file and moved over it, so a write that fails halfway (a full disk) leaves the rules that were there.
    private void Save(AllowRule[] rules)
    {
        var written = _path + ".new";
        try
        {
            OwnerOnlyFile.WriteAllText(written, Serialize(rules));
            AtomicFile.Replace(written, _path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(written);
            }
            catch (Exception left) when (left is IOException or UnauthorizedAccessException)
            {
                // The half-written copy stays; the next save writes over it. The first failure is the one to tell.
            }
            throw;
        }
    }

    /// <summary>The file the rules are kept in.</summary>
    public string FilePath => _path;

    private static bool Same(AllowRule a, AllowRule b) =>
        a.Tool == b.Tool && a.Match == b.Match && (a.Unsandboxed == true) == (b.Unsandboxed == true) && string.Equals(a.Value, b.Value, ComparisonFor(a.Tool, a.Match));

    private static readonly HashSet<string> FileTools = new(StringComparer.Ordinal) { "Read", "Edit", "Write", "MultiEdit", "NotebookEdit" };

    private static bool IsShell(string tool) => tool is "Bash" or "PowerShell";

    // The tools whose one line says what a rule must hold to: the command, the file, the search's words. Any other tool is held to its whole input.
    private static bool IsNamedByItsLine(string tool) => IsShell(tool) || FileTools.Contains(tool) || tool == "WebSearch";

    // A path is compared ignoring case on Windows, a host always; a command never (a changed case is another command).
    private static StringComparison ComparisonFor(string tool, string match) =>
        match is AllowRule.Exact && FileTools.Contains(tool) && OperatingSystem.IsWindows() || match is AllowRule.Host ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>
    /// The rule <paramref name="ask"/> would keep, no wider than the prompt, and always one that matches the ask itself; null for a question, and
    /// for a shell call that names no command (a rule for the whole shell would allow everything).
    /// </summary>
    public static AllowRule? FormOf(PendingAsk ask, string id, DateTimeOffset at, string by)
    {
        if (ask.IsQuestion)
        {
            return null;
        }
        var summary = ask.Summary?.Trim();
        AllowRule Rule(string match, string value)
        {
            var unsandboxed = IsShell(ask.Tool) && OutsideSandbox(ask);
            return new AllowRule
            {
                Id = id, Tool = ask.Tool, Match = match, Value = value, Unsandboxed = unsandboxed ? true : null,
                Words = PermissionAsks.RuleWords(ask.Tool, match, value, unsandboxed), AddedAt = at, AddedBy = by,
            };
        }
        if (IsShell(ask.Tool))
        {
            if (summary is not { Length: > 0 })
            {
                return null;
            }
            // Claude Code suggests a prefix for a part of a compound line too ("cd x && git push origin main" comes with "git push"): a prefix that does
            // not cover the very call it came with would be kept, said to be allowed, and ask again every time. The whole line is kept then.
            return ask.SuggestedPrefix?.Trim() is { Length: > 0 } prefix && Rule(AllowRule.Prefix, prefix) is var starting && Matches(starting, ask)
                ? starting
                : Rule(AllowRule.Exact, summary);
        }
        if (ask.Tool == "WebFetch" && HostOf(summary) is { } host)
        {
            return Rule(AllowRule.Host, host);
        }
        if (IsNamedByItsLine(ask.Tool) && summary is { Length: > 0 })
        {
            return Rule(AllowRule.Exact, summary);
        }
        return GivenNothing(ask) ? Rule(AllowRule.ToolWhole, "") : Rule(AllowRule.Input, InputText(ask.Input));
    }

    /// <summary>Whether <paramref name="rule"/> covers <paramref name="ask"/>.</summary>
    public static bool Matches(AllowRule rule, PendingAsk ask)
    {
        if (ask.IsQuestion || rule.Tool != ask.Tool || IsShell(ask.Tool) && (rule.Unsandboxed == true) != OutsideSandbox(ask))
        {
            return false;
        }
        var summary = ask.Summary?.Trim();
        switch (rule.Match)
        {
            case AllowRule.ToolWhole:
                return GivenNothing(ask);
            case AllowRule.Input:
                return string.Equals(InputText(ask.Input), rule.Value, StringComparison.Ordinal);
            case AllowRule.Exact:
                return IsNamedByItsLine(ask.Tool) && summary is not null && string.Equals(summary, rule.Value, ComparisonFor(rule.Tool, AllowRule.Exact));
            case AllowRule.Host:
                return HostOf(summary) is { } host && string.Equals(host, rule.Value, StringComparison.OrdinalIgnoreCase);
            case AllowRule.Prefix:
                // A prefix is the start of one command: more words after it are fine, a second command or a redirection is not.
                return IsShell(ask.Tool) && summary is not null && !IsCompound(summary) && rule.Value.Length > 0 && summary.StartsWith(rule.Value, StringComparison.Ordinal)
                    && (summary.Length == rule.Value.Length || char.IsWhiteSpace(summary[rule.Value.Length]));
            default:
                return false;
        }
    }

    /// <summary>
    /// Whether a shell line may hold more than one command or a redirection: <c>; &amp; |</c>, a newline, a backtick, <c>&lt;</c>, <c>&gt;</c>, or a bracket
    /// (<c>$( )</c>, and PowerShell's <c>( )</c>, <c>@( )</c> and <c>{ }</c>, which run what they hold). One rule for both shells: a line that only
    /// looks like one asks again, which is the safe side.
    /// </summary>
    public static bool IsCompound(string command) => command.IndexOfAny(CompoundChars) >= 0;

    private static string? HostOf(string? url) => url is { Length: > 0 } && Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Host.Length > 0 ? parsed.Host : null;

    // Anything but a plain false (or no such member) counts as outside: a value this does not know asks, it is never taken for the sandbox.
    private static bool OutsideSandbox(PendingAsk ask) =>
        ask.Input.ValueKind == JsonValueKind.Object && ask.Input.TryGetProperty("dangerouslyDisableSandbox", out var off) && off.ValueKind != JsonValueKind.False;

    private static bool GivenNothing(PendingAsk ask) => ask.Input.ValueKind != JsonValueKind.Object || !ask.Input.EnumerateObject().Any();

    /// <summary>A call's input as one line of JSON with each object's members in name order, so the same input written in another order or spacing reads the same.</summary>
    public static string InputText(JsonElement input)
    {
        using var stream = new MemoryStream();
        // Relaxed: the line is also the rule's words, read by a person, never put in a page.
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            Write(writer, input);
        }
        return Encoding.UTF8.GetString(stream.ToArray());

        static void Write(Utf8JsonWriter writer, JsonElement value)
        {
            switch (value.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var member in value.EnumerateObject().OrderBy(m => m.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(member.Name);
                        Write(writer, member.Value);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in value.EnumerateArray())
                    {
                        Write(writer, item);
                    }
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.Undefined:
                    writer.WriteNullValue();
                    break;
                default:
                    value.WriteTo(writer);
                    break;
            }
        }
    }

    // A rule stored without an id (a file edited by hand) gets one made from what it matches, so it can be revoked and keeps the same id over a restart.
    private static string IdOf(string tool, string match, string value, bool? unsandboxed) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{tool}\n{match}\n{value}\n{unsandboxed == true}")))[..8];

    private static AllowRule[] Parse(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
        {
            throw new JsonException("not a JSON object");
        }
        if (root["rules"] is not JsonArray list)
        {
            // Not read as no rules: the next Always allow would write over whatever the file holds.
            throw new JsonException("its \"rules\" is not a list");
        }
        return [.. list.OfType<JsonObject>().Select(RuleOf).Where(r => r.Tool.Length > 0)];
    }

    private static AllowRule RuleOf(JsonObject o)
    {
        var (tool, value) = (Text(o, "tool"), Text(o, "value"));
        var match = Text(o, "match") is { Length: > 0 } m ? m : AllowRule.ToolWhole;
        bool? unsandboxed = o["unsandboxed"] is JsonValue v && v.TryGetValue<bool>(out var off) && off ? true : null;
        return new AllowRule
        {
            Id = Text(o, "id") is { Length: > 0 } id ? id : IdOf(tool, match, value, unsandboxed),
            Tool = tool,
            Match = match,
            Value = value,
            Unsandboxed = unsandboxed,
            // Said from what the rule matches, never from the file's copy, so a file edited by hand cannot list one thing and allow another.
            Words = PermissionAsks.RuleWords(tool, match, value, unsandboxed == true),
            AddedAt = Text(o, "addedAt") is { Length: > 0 } at && DateTimeOffset.TryParse(at, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when) ? when : null,
            AddedBy = Text(o, "addedBy"),
        };
    }

    private static string Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static string Serialize(IEnumerable<AllowRule> rules) =>
        new JsonObject
        {
            ["rules"] = new JsonArray([.. rules.Select(r => (JsonNode)new JsonObject
            {
                ["id"] = r.Id, ["tool"] = r.Tool, ["match"] = r.Match, ["value"] = r.Value, ["unsandboxed"] = r.Unsandboxed == true, ["words"] = r.Words,
                ["addedAt"] = r.AddedAt?.ToString("O", System.Globalization.CultureInfo.InvariantCulture), ["addedBy"] = r.AddedBy,
            })]),
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
}
