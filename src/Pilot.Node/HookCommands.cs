using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node;

/// <summary>
/// The node's two hook commands. <c>pilot-node hook</c> is what Claude Code runs on each hook: it forwards the hook's
/// stdin to the node, and prints the node's answer when it has one (a Stop it holds, <see cref="Flights.StopGate"/>; a permission it allows, <see cref="Flights.PermissionGate"/>).
/// <c>pilot-node hooks install|remove</c> puts those hooks in a Claude Code
/// settings file, or takes them out, leaving everything else in it as it was.
/// </summary>
public static class HookCommands
{
    /// <summary>The events the node follows a session by (code.claude.com/docs/en/hooks).</summary>
    public static readonly IReadOnlyList<string> Events =
    [
        "SessionStart", "UserPromptSubmit", "PreToolUse", "PermissionRequest", "Notification", "Stop", "StopFailure", "SessionEnd",
    ];

    /// <summary>Events that take a matcher; on the others Claude Code ignores one, so none is written.</summary>
    private static readonly HashSet<string> Matched = ["PreToolUse", "PermissionRequest", "Notification"];

    /// <summary>
    /// Events whose handler runs in step with the session rather than async: Claude Code reads an async hook's output
    /// never, so a Stop the node holds, or a permission it allows, only counts when the session waits for the answer. It waits at most
    /// <see cref="HookBudget"/>, but for a PermissionRequest (<see cref="TimeoutOf"/>).
    /// </summary>
    private static readonly HashSet<string> Answered = ["Stop", "PermissionRequest"];

    public const string HookArgument = "hook";

    /// <summary>The one event that stays a command: Claude Code's docs (code.claude.com/docs/en/hooks) say SessionStart takes only command and mcp_tool.</summary>
    public const string CommandOnly = "SessionStart";

    /// <summary>The loopback URL of one of the node's hook routes. The literal 127.0.0.1, so no IPv6 attempt comes first.</summary>
    internal static string HooksUrl(int port, string route) => $"http://127.0.0.1:{port}{route}";

    private static readonly TimeSpan HookBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long Claude Code may wait for the hook of <paramref name="name"/>: <see cref="HookBudget"/>, but for a PermissionRequest
    /// <see cref="SessionAsks.HookTimeout"/>, as the node holds it until the person answers (pilot #2243).
    /// </summary>
    private static TimeSpan TimeoutOf(string name) => name == "PermissionRequest" ? SessionAsks.HookTimeout : HookBudget;

    /// <summary>How long <c>pilot-node hook</c> waits for the node's answer to <paramref name="hook"/>: <paramref name="usual"/>, but for a PermissionRequest.</summary>
    internal static TimeSpan WaitFor(ReadOnlyMemory<byte> hook, TimeSpan usual)
    {
        try
        {
            using var read = JsonDocument.Parse(hook);
            return ClaudeAgentsJson.Text(read.RootElement, "hook_event_name") is "PermissionRequest" ? SessionAsks.HookTimeout : usual;
        }
        catch (JsonException)
        {
            return usual;
        }
    }

    /// <summary>
    /// <c>pilot-node hook [--node-socket &lt;path&gt;]</c>: posts stdin to the node and returns 0, whatever happened. A hook
    /// runs inside every session on the machine, so it is fail-open by rule: no node, a slow node or a bad payload costs
    /// the session nothing, and it prints nothing, since a SessionStart hook's output would land in the model's context.
    /// The one exception is the node's own answer (a 200 with a body, which it gives only to a Stop it holds, a permission it allows or a designer's
    /// write it denies, PIL1151), written to
    /// <paramref name="stdout"/> for Claude Code to read.
    /// </summary>
    /// <param name="budget">How long it waits for the node: <see cref="HookBudget"/> unless a test, which must not depend on how
    /// busy the machine is, gives it more (StopGateTests waited past 2 s on a loaded machine and read no decision). A
    /// PermissionRequest waits <see cref="SessionAsks.HookTimeout"/> (no node still returns at once).</param>
    public static async Task<int> HookAsync(string? socket, Stream stdin, TextWriter stdout, TimeSpan? budget = null)
    {
        var wait = budget ?? HookBudget;
        try
        {
            using var limit = new CancellationTokenSource(wait);
            using var body = new MemoryStream();
            await stdin.CopyToAsync(body, limit.Token);
            // The node holds a PermissionRequest until the person answers: that one hook waits as long as Claude Code does.
            wait = WaitFor(body.ToArray(), wait);
            limit.CancelAfter(wait);
            using var handler = NodeSocket.CreateHandler(NodeSocket.Resolve(socket));
            using var http = new HttpClient(handler) { BaseAddress = NodeSocket.BaseAddress, Timeout = wait };
            using var content = new ByteArrayContent(body.ToArray());
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            using var response = await http.PostAsync(NodeWire.HooksRoute, content, limit.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.OK
                && await response.Content.ReadAsStringAsync(limit.Token) is { Length: > 0 } answer)
            {
                await stdout.WriteAsync(answer);
                await stdout.FlushAsync(limit.Token);
            }
        }
        catch (Exception)
        {
            // Fail-open: see above.
        }
        return 0;
    }

    /// <summary>
    /// <c>pilot-node hooks install|remove [--settings &lt;file&gt;] [--node-socket &lt;path&gt;]</c>. The settings file defaults to
    /// the user's (<c>~/.claude/settings.json</c>, or under <c>CLAUDE_CONFIG_DIR</c>).
    /// </summary>
    public static int Hooks(bool install, string? settings, string? socket, string nodePath, TextWriter output, TextWriter error, int port = 0, string? token = null)
    {
        socket = socket is null ? null : Path.GetFullPath(socket);
        var verb = install ? "install" : "remove";
        settings = Path.GetFullPath(settings ?? DefaultSettings());
        try
        {
            var text = File.Exists(settings) ? File.ReadAllText(settings) : "";
            // Taking pilot's hooks out takes the merge guard with them: it is pilot-node's too, and says to use a node that is gone.
            var updated = install ? Install(text, nodePath, socket, port, token) : MergeGuard.Remove(Remove(text));
            if (updated == text)
            {
                output.WriteLine($"{settings}: {(install ? "pilot's hooks were already in" : "no pilot hooks to remove")}");
                return 0;
            }

            Directory.CreateDirectory(PathFolder.Of(settings));
            var temp = settings + ".pilot.tmp";
            File.WriteAllText(temp, updated, new UTF8Encoding(false));
            AtomicFile.Replace(temp, settings);
            output.WriteLine($"{settings}: pilot's hooks {(install ? $"installed for {string.Join(", ", Events)}" : "removed")}");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            error.WriteLine($"{settings}: {ex.Message}");
            return NodeExitCodes.InvalidArguments;
        }
    }

    public static string DefaultSettings() =>
        Path.Combine(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } config
            ? config
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), "settings.json");

    /// <summary>
    /// <paramref name="settings"/> with pilot's hook on every one of <see cref="Events"/>: added where missing, replaced
    /// where an older one is (another path, another socket), and nothing else touched. The same text back when they are
    /// all in already, so a second install changes nothing.
    /// </summary>
    public static string Install(string settings, string nodePath, string? socket, int port = 0, string? token = null)
    {
        var root = Parse(settings);
        var hooks = root["hooks"] as JsonObject ?? new JsonObject();
        root["hooks"] = hooks;
        foreach (var name in Events)
        {
            var entries = hooks[name] as JsonArray ?? new JsonArray();
            hooks[name] = entries;
            var desired = Entry(name, nodePath, socket, port, token);
            // Already there and alone: left where it is, so another installer's entry on the same event (the merge guard on
            // PreToolUse) does not trade places with it on every install.
            if (entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Count(IsOurs) == 1
                && entries.Any(e => JsonNode.DeepEquals(e, desired)))
            {
                continue;
            }
            RemoveOurs(entries, IsOurs);
            entries.Add((JsonNode)desired);
        }

        var updated = Write(root);
        // Removing and re-adding an identical entry is no change: say so with the same text.
        return Equivalent(settings, updated) ? settings : updated;
    }

    /// <summary>
    /// Whether <paramref name="settings"/> lack nothing of what <see cref="Install"/> writes but the PermissionRequest entry's timeout: an
    /// install made before the node held prompts (pilot #2243), whose requests Claude Code closes after seconds.
    /// </summary>
    public static bool OnlyHoldsTooShort(string settings, string nodePath, string? socket, int port = 0, string? token = null)
    {
        const string Held = "PermissionRequest";
        var root = Parse(settings);
        if (root["hooks"] is not JsonObject hooks || hooks[Held] is not JsonArray entries)
        {
            return false;
        }
        foreach (var handler in entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Where(IsOurs).OfType<JsonObject>())
        {
            handler["timeout"] = (int)TimeoutOf(Held).TotalSeconds;
        }
        var held = Write(root);
        return !Equivalent(settings, held) && ReferenceEquals(Install(held, nodePath, socket, port, token), held);
    }

    /// <summary><paramref name="settings"/> without pilot's hooks, an event left with none dropped, and nothing else touched.</summary>
    public static string Remove(string settings)
    {
        if (settings.Trim().Length == 0)
        {
            return settings;
        }

        var root = Parse(settings);
        if (root["hooks"] is not JsonObject hooks)
        {
            return settings;
        }

        var changed = false;
        foreach (var (name, value) in hooks.ToList())
        {
            if (value is JsonArray entries)
            {
                changed |= RemoveOurs(entries, IsOurs);
                if (entries.Count == 0)
                {
                    hooks.Remove(name);
                }
            }
        }
        if (hooks.Count == 0)
        {
            root.Remove("hooks");
        }

        return changed ? Write(root) : settings;
    }

    /// <summary>
    /// One event's entry: an exec-form command (no shell, so a path with spaces needs no quoting on any platform),
    /// async so the session never waits on it (but for <see cref="Answered"/>), with a short timeout.
    /// </summary>
    private static JsonObject Entry(string name, string nodePath, string? socket, int port, string? token)
    {
        if (port > 0 && token is { Length: > 0 } && name != CommandOnly)
        {
            // The token is written literally in the header, not as $PILOT_HOOK_TOKEN through settings' "env": the docs do not say a
            // variable set in env is interpolated into a header, the literal sits in the same user file anyway, and env would
            // export the token to every tool process. An HTTP hook has no "async"; the timeout is HookBudget.
            var http = new JsonObject
            {
                ["type"] = "http",
                ["url"] = HooksUrl(port, NodeWire.HooksRoute),
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + token },
                ["timeout"] = (int)TimeoutOf(name).TotalSeconds,
            };
            var httpEntry = new JsonObject();
            if (Matched.Contains(name))
            {
                httpEntry["matcher"] = "*";
            }
            httpEntry["hooks"] = new JsonArray(http);
            return httpEntry;
        }

        var args = new JsonArray(HookArgument);
        if (socket is not null)
        {
            args.Add((JsonNode)JsonValue.Create("--node-socket"));
            args.Add((JsonNode)JsonValue.Create(socket));
        }

        var handler = new JsonObject
        {
            ["type"] = "command",
            ["command"] = nodePath,
            ["args"] = args,
            ["timeout"] = name == "PermissionRequest" ? (int)SessionAsks.HookTimeout.TotalSeconds : 10,
        };
        if (!Answered.Contains(name))
        {
            handler["async"] = true;
        }
        var entry = new JsonObject();
        if (Matched.Contains(name))
        {
            entry["matcher"] = "*";
        }
        entry["hooks"] = new JsonArray(handler);
        return entry;
    }

    /// <summary>
    /// The settings a designer is started with (<c>claude --settings</c>, PIL1151): one PreToolUse hook that is <b>not</b> async, on the file tools, the shell and pilot's own tools that run a command,
    /// so the node's deny (<see cref="Pilot.Node.Designs.DesignerGuard"/>) is read by Claude Code. Only the designer waits on it; every other session keeps
    /// the async entry <see cref="Install"/> writes. It holds <see cref="Pilot.Node.Flights.ClaudeWorkerLauncher.RemoteControlSetting"/> off too, as a
    /// designer started or resumed with the file's path takes its settings from here alone (#2242).
    /// </summary>
    public static string DesignerSettings(string nodePath, string? socket, int port = 0, string? token = null)
    {
        if (port > 0 && token is { Length: > 0 })
        {
            // An HTTP entry (#1811): a designer's tool call starts no pilot-node either.
            var http = new JsonObject
            {
                ["type"] = "http",
                ["url"] = HooksUrl(port, NodeWire.HooksRoute),
                ["headers"] = new JsonObject { ["Authorization"] = "Bearer " + token },
                ["timeout"] = (int)HookBudget.TotalSeconds,
            };
            var httpEntry = new JsonObject { ["matcher"] = Pilot.Node.Designs.DesignerGuard.Matcher, ["hooks"] = new JsonArray(http) };
            return Settings(httpEntry);
        }
        var args = new JsonArray(HookArgument);
        if (socket is not null)
        {
            args.Add((JsonNode)JsonValue.Create("--node-socket"));
            args.Add((JsonNode)JsonValue.Create(socket));
        }
        var handler = new JsonObject { ["type"] = "command", ["command"] = nodePath, ["args"] = args, ["timeout"] = 10 };
        var entry = new JsonObject { ["matcher"] = Pilot.Node.Designs.DesignerGuard.Matcher, ["hooks"] = new JsonArray(handler) };
        return Settings(entry);

        static string Settings(JsonObject preToolUse) => new JsonObject
        {
            ["hooks"] = new JsonObject { ["PreToolUse"] = new JsonArray(preToolUse) },
            [Pilot.Node.Flights.ClaudeWorkerLauncher.RemoteControlSetting] = false,
        }.ToJsonString();
    }

    /// <summary>The file in the data folder that holds a designer's HTTP guard settings, the hooks token in its header.</summary>
    public const string DesignerSettingsFile = "designer-settings.json";

    /// <summary>
    /// What a designer is started with as <c>--settings</c>. The HTTP entry carries the hooks token, and a command line is readable
    /// by any local user (<c>/proc/&lt;pid&gt;/cmdline</c>) and is kept in Claude's respawn flags, so it is written to an owner-only
    /// <see cref="DesignerSettingsFile"/> in <paramref name="dataFolder"/> and its path is passed instead (<c>--settings</c> takes a
    /// path or JSON). Without a token, or when that file cannot be written, the inline command entry, which carries no secret.
    /// </summary>
    public static string DesignerSettingsArgument(string dataFolder, string nodePath, string? socket, int port, string? token)
    {
        var path = Path.Combine(dataFolder, DesignerSettingsFile);
        var command = DesignerSettings(nodePath, socket);
        try
        {
            Directory.CreateDirectory(dataFolder);
            if (port > 0 && token is { Length: > 0 })
            {
                OwnerOnlyFile.WriteAllText(path, DesignerSettings(nodePath, socket, port, token));
                return path;
            }
            if (File.Exists(path))
            {
                // A designer resumed with the path from an earlier start must not post to a port this node no longer holds.
                OwnerOnlyFile.WriteAllText(path, command);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return command;
    }

    /// <summary>Takes the handlers <paramref name="ours"/> picks out of an event's entries, and any entry left with none; true when it took any.</summary>
    internal static bool RemoveOurs(JsonArray entries, Func<JsonNode?, bool> ours)
    {
        var changed = false;
        for (var i = entries.Count - 1; i >= 0; i--)
        {
            if (entries[i] is not JsonObject entry || entry["hooks"] is not JsonArray handlers)
            {
                continue;
            }
            for (var j = handlers.Count - 1; j >= 0; j--)
            {
                if (ours(handlers[j]))
                {
                    handlers.RemoveAt(j);
                    changed = true;
                }
            }
            if (handlers.Count == 0)
            {
                entries.RemoveAt(i);
            }
        }
        return changed;
    }

    /// <summary>
    /// A handler pilot installed: its command is a <c>pilot-node</c> binary whose first argument is <c>hook</c>, or it is an HTTP
    /// handler to this machine's loopback on the hooks route.
    /// </summary>
    internal static bool IsOurs(JsonNode? handler) => IsCommand(handler) || IsLoopbackHttp(handler, NodeWire.HooksRoute);

    /// <summary>A <c>pilot-node hook</c> command handler.</summary>
    internal static bool IsCommand(JsonNode? handler) =>
        handler is JsonObject h
        && h["command"] is JsonValue { } commandValue && commandValue.TryGetValue<string>(out var command)
        && BinaryName(command).Equals("pilot-node", StringComparison.OrdinalIgnoreCase)
        && h["args"] is JsonArray { Count: > 0 } args
        && args[0] is JsonValue { } first && first.TryGetValue<string>(out var firstArg)
        && firstArg == HookArgument;

    /// <summary>An HTTP handler whose url is loopback (127.0.0.1 or localhost) with exactly <paramref name="route"/> as its path.</summary>
    internal static bool IsLoopbackHttp(JsonNode? handler, string route) =>
        handler is JsonObject h
        && h["type"] is JsonValue { } typeValue && typeValue.TryGetValue<string>(out var type) && type == "http"
        && h["url"] is JsonValue { } urlValue && urlValue.TryGetValue<string>(out var address)
        && Uri.TryCreate(address, UriKind.Absolute, out var url)
        && url.Scheme == Uri.UriSchemeHttp
        && (url.Host == "127.0.0.1" || url.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        && url.AbsolutePath == route;

    /// <summary>
    /// True when <paramref name="settings"/> define <c>allowedHttpHookUrls</c> and none of its patterns (<c>*</c> matches any run) lets
    /// <paramref name="url"/> through: Claude Code would then skip the hook.
    /// </summary>
    internal static bool UrlNotAllowed(string settings, string url)
    {
        if (settings.Trim().Length == 0 || Parse(settings)["allowedHttpHookUrls"] is not JsonArray patterns)
        {
            return false;
        }
        return !patterns.Any(p => p?.GetValueKind() == JsonValueKind.String
            && System.Text.RegularExpressions.Regex.IsMatch(url, "^" + System.Text.RegularExpressions.Regex.Escape(p.GetValue<string>()).Replace("\\*", ".*") + "$"));
    }

    /// <summary>Whether pilot's hooks are in <paramref name="settings"/> as a <c>pilot-node hook</c> command on an event that takes HTTP.</summary>
    internal static bool HasCommandOnHttpEvent(string settings)
    {
        if (settings.Trim().Length == 0 || Parse(settings)["hooks"] is not JsonObject hooks)
        {
            return false;
        }
        return hooks.Any(p => p.Key != CommandOnly && p.Value is JsonArray entries
            && entries.OfType<JsonObject>().Select(e => e["hooks"]).OfType<JsonArray>().SelectMany(a => a).Any(IsCommand));
    }

    /// <summary>
    /// The binary's name without folder or <c>.exe</c>, splitting on both separators: a settings file may hold a Windows
    /// path read on Linux (CI) or the other way round, where <see cref="Path"/> splits on its own platform's only.
    /// </summary>
    internal static string BinaryName(string command)
    {
        var name = command[(command.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    internal static JsonObject Parse(string settings) =>
        settings.Trim().Length == 0
            ? new JsonObject()
            : JsonNode.Parse(settings, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
              ?? throw new JsonException("the settings file is not a JSON object");

    // Written through a Utf8JsonWriter, which needs no serializer metadata: the AOT binary has none for JsonNode.
    internal static string Write(JsonObject root)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            root.WriteTo(writer);
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    private static bool Equivalent(string a, string b)
    {
        if (a.Trim().Length == 0)
        {
            return false;
        }
        try
        {
            return JsonNode.DeepEquals(Parse(a), Parse(b));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
