using System.Diagnostics;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>
/// One row of <c>claude agents --json --all</c>: an interactive or background session, completed ones included. An
/// interactive row has no <c>id</c> and no <c>state</c>; a background row has both, and a <c>status</c> while its
/// process lives.
/// </summary>
/// <param name="Id">Claude Code's short id, when the row has one (a background row does).</param>
/// <param name="Pid">The process, while one runs.</param>
/// <param name="Kind"><c>interactive</c> or <c>background</c>.</param>
/// <param name="Status">While it runs: <c>idle</c>, <c>busy</c>, <c>waiting</c> or <c>shell</c> (running a shell command).</param>
/// <param name="State">A background session's state: <c>working</c>, <c>blocked</c>, <c>done</c>, <c>failed</c>.</param>
public sealed record ClaudeAgentRow(
    string? Id,
    string SessionId,
    int? Pid,
    string Cwd,
    string Kind,
    string? Name,
    string? Status,
    string? State,
    DateTimeOffset? StartedAt,
    string? WaitingFor)
{
    /// <summary>The row's id, else the first eight characters of its session id, which is what Claude Code's short id is.</summary>
    public string ShortId => Id is { Length: > 0 } ? Id : SessionId[..Math.Min(8, SessionId.Length)];
}

/// <summary>Reads the JSON of <c>claude agents --json --all</c>. Port of v1's <c>agents()</c>.</summary>
public static class ClaudeAgentsJson
{
    /// <returns>
    /// The rows, or null when <paramref name="json"/> is not a JSON array: a failed or half-written listing says nothing
    /// about the sessions, so the caller keeps what it knew rather than ending them all. A row with no session id is
    /// left out, as it has no transcript to follow.
    /// </returns>
    public static IReadOnlyList<ClaudeAgentRow>? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var rows = new List<ClaudeAgentRow>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object || Text(element, "sessionId") is not { Length: > 0 } sessionId || !ClaudeProfile.IsSafeId(sessionId))
                {
                    continue;
                }

                rows.Add(new ClaudeAgentRow(
                    Id: Text(element, "id"),
                    SessionId: sessionId,
                    Pid: element.TryGetProperty("pid", out var pid) && pid.ValueKind == JsonValueKind.Number && pid.TryGetInt32(out var p) && p > 0 ? p : null,
                    Cwd: Text(element, "cwd") ?? "",
                    Kind: Text(element, "kind") ?? "interactive",
                    Name: Text(element, "name"),
                    Status: Text(element, "status"),
                    State: Text(element, "state"),
                    StartedAt: element.TryGetProperty("startedAt", out var started) && started.ValueKind == JsonValueKind.Number && started.TryGetInt64(out var ms)
                        ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                        : null,
                    WaitingFor: Text(element, "waitingFor")));
            }
            return rows;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>The process call behind the tracker: tests give it a fixture listing.</summary>
public interface IClaudeAgents
{
    /// <summary>The text <c>claude agents --json --all</c> prints. Throws when it cannot be had.</summary>
    Task<string> ListAsync(CancellationToken cancellationToken);
}

/// <summary>Runs the <c>claude</c> CLI, windowless, as v1's <c>claude()</c> does.</summary>
public sealed class ClaudeCliAgents : IClaudeAgents
{
    /// <summary>How long one listing may take before it is given up.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public async Task<string> ListAsync(CancellationToken cancellationToken)
    {
        var run = await ClaudeCli.RunAsync(["agents", "--json", "--all"], stdin: null, cwd: null, Timeout, cancellationToken);
        if (run.ExitCode != 0)
        {
            throw new InvalidOperationException($"claude agents exited {run.ExitCode}: {run.Error.Trim()}");
        }
        return run.Output;
    }
}

/// <summary>What one <c>claude</c> call printed.</summary>
public sealed record ClaudeRun(int ExitCode, string Output, string Error);

/// <summary>Runs the <c>claude</c> CLI, windowless, as v1's <c>claude()</c> does: every call the node makes goes through here.</summary>
public static class ClaudeCli
{
    /// <summary>
    /// Runs <c>claude</c> with <paramref name="args"/>, <paramref name="stdin"/> on its standard input (closed when
    /// null), in <paramref name="cwd"/> (the node's own when null). Killed, its children with it, when
    /// <paramref name="timeout"/> passes or <paramref name="cancellationToken"/> fires; a timeout throws
    /// <see cref="TimeoutException"/>. <paramref name="role"/> is the role of the session the call starts or resumes, when the arguments
    /// do not name it (see <see cref="StartInfo"/>).
    /// </summary>
    public static async Task<ClaudeRun> RunAsync(IReadOnlyList<string> args, string? stdin, string? cwd, TimeSpan timeout, CancellationToken cancellationToken, string? role = null)
    {
        var exe = FindOnPath() ?? throw new FileNotFoundException("claude is not on PATH");
        var start = StartInfo(exe, args, cwd, role);

        using var process = await NodeTraffic.Shared.StartProcessAsync("claude", start, cancellationToken);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        var output = process.StandardOutput.ReadToEndAsync(limit.Token);
        var error = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), limit.Token);
            }
            process.StandardInput.Close();
            if (!await Flights.ProcessContainment.WaitForExitAsync(process, timeout, TimeProvider.System, cancellationToken))
            {
                throw new OperationCanceledException(limit.Token);
            }
            return new ClaudeRun(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            if (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException($"claude {string.Join(' ', args.Take(2))} took longer than {timeout.TotalSeconds:0} s");
            }
            throw;
        }
    }

    /// <summary>
    /// What <see cref="RunAsync"/> starts: <paramref name="exe"/> with <paramref name="args"/>, windowless, with the build environment and none of the
    /// node's own session variables, and <c>PILOT_SESSION</c> (<see cref="TestGuard.SessionVariable"/>) set to the role of the session it starts,
    /// which a hook reads to tell the node's sessions from a person's: <paramref name="role"/> when given, else the role of the session
    /// the <c>-n</c> name in <paramref name="args"/> says. A call for no session of the node's (<c>claude agents</c>, <c>stop</c>, the relay) sets none.
    /// <c>ANTHROPIC_API_KEY</c> is left out where the profile holds a claude.ai login (<see cref="ClaudeLogin"/>); <paramref name="probe"/> is a
    /// test's credentials file, time and key.
    /// </summary>
    internal static ProcessStartInfo StartInfo(string exe, IReadOnlyList<string> args, string? cwd, string? role = null, ApiKeyProbe? probe = null)
    {
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        if (cwd is not null)
        {
            start.WorkingDirectory = cwd;
        }
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        // The node's own session variables out, so the call is a fresh top-level one; the profile stays: it is the
        // one account everything runs on.
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase) && !string.Equals(k, "CLAUDE_CONFIG_DIR", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            start.Environment.Remove(key);
        }

        DropApiKeyUnderALogin(start, probe);

        start.Environment.Remove(TestGuard.SessionVariable);
        var marked = role ?? RoleOf(args);
        if (marked is { Length: > 0 })
        {
            start.Environment[TestGuard.SessionVariable] = marked;
        }

        // A session reads what the commits hold, as the node's own git does (Flights/Planes.cs), and nothing that the clone was told to show in its place.
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";

        // The build environment, which a worker session's own builds (its Bash and PowerShell tools, and the jobs it
        // starts) inherit, so they leave no reused nodes behind and size themselves as a job's builds do.
        return BuildEnvironment.Apply(start);
    }

    // An API key in the environment takes the place of a claude.ai login, and a key session is refused Remote Control (#2242). The file is
    // read only when the key is set.
    private static void DropApiKeyUnderALogin(ProcessStartInfo start, ApiKeyProbe? probe)
    {
        if (probe is not null)
        {
            start.Environment[ClaudeLogin.ApiKeyVariable] = probe.ApiKey;
        }
        if (start.Environment.TryGetValue(ClaudeLogin.ApiKeyVariable, out var key) && !string.IsNullOrEmpty(key)
            && ClaudeLogin.IsStored(probe?.CredentialsFile ?? Path.Combine(ClaudeProfile.Default().Root, ".credentials.json"), probe?.Now ?? TimeProvider.System.GetUtcNow()))
        {
            start.Environment.Remove(ClaudeLogin.ApiKeyVariable);
        }
    }

    /// <summary>The role, in lower case, of the node session whose name (<c>-n</c>) is in <paramref name="args"/>; null for none, or for an ad hoc one.</summary>
    internal static string? RoleOf(IReadOnlyList<string> args)
    {
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] == "-n")
            {
                return RoleOf(args[i + 1]);
            }
        }
        return null;
    }

    /// <summary>The role, in lower case, of the session named <paramref name="name"/>; null for an ad hoc one (a person's).</summary>
    internal static string? RoleOf(string? name) =>
        SessionRoles.Resolve(name, background: true).Role is var role && role is not (SessionRole.AdHoc or SessionRole.Pilot)
            ? role.ToString().ToLowerInvariant()
            : null;

    internal static string? FindOnPath()
    {
        string[] names = OperatingSystem.IsWindows() ? ["claude.exe", "claude.cmd", "claude"] : ["claude"];
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(folder.Trim('"'), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }
        return null;
    }
}
