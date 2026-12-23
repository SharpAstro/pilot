using System.ComponentModel;
using System.Globalization;
using System.Text.Json;

namespace Pilot.Node.Sessions;

/// <summary>One job folder under <c>&lt;profile&gt;/jobs</c>, as its <c>state.json</c> reads: Claude Code's own record of a <c>--bg</c> job.</summary>
/// <param name="Id">The folder's name, Claude Code's short job id.</param>
/// <param name="State">The job's state: <c>working</c>, <c>blocked</c>, <c>done</c>, <c>failed</c>, <c>stopped</c> and so on; empty when the file has none.</param>
/// <param name="Name">The name the job was started with (<c>claude -n</c>).</param>
/// <param name="SessionId">The session the job last ran.</param>
/// <param name="WorktreePath">The worktree Claude Code made for the job, if any: <c>claude rm</c> removes it too, when that is safe.</param>
/// <remarks>
/// Measured with claude 2.1.357 (pilot #2116): <c>claude rm</c> refuses a job while any other job in a state that is not ended
/// (<see cref="Ended"/>) records the same worktreePath, the worktree gone or not, so <see cref="ClaudeJobSweep"/> stops such jobs before it
/// removes any of them.
/// </remarks>
public sealed record ClaudeJobFolder(string Id, string State, string? Name, string? SessionId, string? WorktreePath, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt)
{
    /// <summary>
    /// Whether <see cref="State"/> is an ended one (<c>stopped</c>, <c>done</c>, <c>failed</c>): such a job claims no worktree, and
    /// <c>claude rm</c> takes it even with Claude's background service down.
    /// </summary>
    public bool Ended => State.ToLowerInvariant() is "stopped" or "done" or "failed";

    /// <summary>
    /// Whether the job's worktree is still on disk. <c>claude rm</c> deletes that worktree "when that is safe", and every pilot session in a
    /// plane records the plane as its worktreePath, so such a job is stopped and not removed: the node's own removal of the plane takes the
    /// folder, and the next sweep removes the job. The sweep and the removal at a session's end share this one guard. A folder with no entry
    /// is what a removal that could not finish leaves behind: it holds nothing, so its job is removed (pilot #1564). A folder that cannot be
    /// read counts as holding, so nothing is removed on a guess.
    /// </summary>
    public bool HoldsWorktree
    {
        get
        {
            if (WorktreePath is not { Length: > 0 } worktree || !Directory.Exists(worktree))
            {
                return false;
            }
            try
            {
                return Directory.EnumerateFileSystemEntries(worktree).Any();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }
    }
}

/// <summary>What one <c>claude stop</c> or <c>claude rm</c> came to: reported back, never thrown past the sweep.</summary>
/// <param name="Ok">Whether claude did it.</param>
/// <param name="Message">What it answered when it did not.</param>
/// <param name="ServiceDown">
/// The call did not work because Claude's background service is down, not because claude refused it: nothing changed, and the same call
/// works once the service is up (pilot #2116).
/// </param>
public sealed record ClaudeJobCall(bool Ok, string Message, bool ServiceDown = false);

/// <summary>The calls the node makes on Claude Code's background jobs, and a read of their folders: tests give it a fake.</summary>
public interface IClaudeJobs
{
    /// <summary>Every job folder with a readable <c>state.json</c>; a folder with none, or a name that is no safe id, is left out.</summary>
    IReadOnlyList<ClaudeJobFolder> Folders();

    /// <summary><c>claude stop &lt;job&gt;</c>.</summary>
    Task<ClaudeJobCall> StopAsync(string job, CancellationToken cancellationToken);

    /// <summary>
    /// <c>claude rm &lt;job&gt;</c> with no other argument, ever: never <c>--discard-unpushed</c> or <c>--force-remove-worktree</c>, so
    /// Claude Code keeps what holds work that is not safe to lose.
    /// </summary>
    Task<ClaudeJobCall> RemoveAsync(string job, CancellationToken cancellationToken);
}

/// <summary>Runs <c>claude stop</c> and <c>claude rm</c> through <see cref="ClaudeCli"/>, and reads <c>&lt;profile&gt;/jobs/*/state.json</c>.</summary>
public sealed class ClaudeCliJobs(string jobsFolder) : IClaudeJobs
{
    /// <summary>How long one call may take before it is given up.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public IReadOnlyList<ClaudeJobFolder> Folders()
    {
        var found = new List<ClaudeJobFolder>();
        string[] folders;
        try
        {
            folders = Directory.Exists(jobsFolder) ? Directory.GetDirectories(jobsFolder) : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return found;
        }

        foreach (var folder in folders)
        {
            var id = Path.GetFileName(folder);
            if (!ClaudeProfile.IsSafeId(id) || Read(id, Path.Combine(folder, "state.json")) is not { } job)
            {
                continue;
            }
            found.Add(job);
        }
        return found;
    }

    private static ClaudeJobFolder? Read(string id, string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            return new ClaudeJobFolder(id, ClaudeAgentsJson.Text(root, "state") ?? "", ClaudeAgentsJson.Text(root, "name"), ClaudeAgentsJson.Text(root, "sessionId"),
                ClaudeAgentsJson.Text(root, "worktreePath"), Time(root, "createdAt"), Time(root, "updatedAt"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static DateTimeOffset? Time(JsonElement root, string property) =>
        ClaudeAgentsJson.Text(root, property) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;

    /// <summary>The arguments of <c>claude stop</c>.</summary>
    internal static string[] StopArguments(string job) => ["stop", job];

    /// <summary>The arguments of <c>claude rm</c>: the job and nothing else, so the flags that discard unpushed work or force a worktree away are never given.</summary>
    internal static string[] RemoveArguments(string job) => ["rm", job];

    public Task<ClaudeJobCall> StopAsync(string job, CancellationToken cancellationToken) => CallAsync(StopArguments(job), cancellationToken);

    public Task<ClaudeJobCall> RemoveAsync(string job, CancellationToken cancellationToken) => CallAsync(RemoveArguments(job), cancellationToken);

    private static async Task<ClaudeJobCall> CallAsync(string[] args, CancellationToken cancellationToken)
    {
        if (!ClaudeProfile.IsSafeId(args[1]))
        {
            return new ClaudeJobCall(false, $"{args[1]} is no job id");
        }
        try
        {
            var run = await ClaudeCli.RunAsync(args, stdin: null, cwd: null, Timeout, cancellationToken);
            if (run.ExitCode == 0)
            {
                return new ClaudeJobCall(true, "");
            }
            // Read whole: the words that tell a service that is down from a refusal can be past what Clip keeps.
            var said = (run.Error.Length > 0 ? run.Error : run.Output).Trim();
            return new ClaudeJobCall(false, $"claude {args[0]} exited {run.ExitCode}: {Clip(said)}", IsServiceDown(said));
        }
        catch (Exception ex) when (ex is TimeoutException or FileNotFoundException or InvalidOperationException or Win32Exception or IOException)
        {
            return new ClaudeJobCall(false, $"claude {args[0]}: {ex.Message}");
        }
    }

    /// <summary>
    /// Whether <paramref name="answer"/> is what <c>claude stop</c> and <c>claude rm</c> say while Claude's background service is down (it
    /// exits a few seconds after its last client). The service may be up again by the next call; nothing here starts it.
    /// </summary>
    internal static bool IsServiceDown(string answer) =>
        answer.ReplaceLineEndings(" ").Contains("background service may be restarting", StringComparison.OrdinalIgnoreCase);

    private static string Clip(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length <= 200 ? line : line[..200] + "...";
    }
}
