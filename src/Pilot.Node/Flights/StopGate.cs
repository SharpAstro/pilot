using System.Text;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's answer to a Stop hook: a session ending its turn in a flight's plane with files not committed there is
/// told to commit them, revert them (a scratch edit to a tracked file) or delete them (an untracked scratch file), and carries on, once per turn; a second stop is let through and rings, so a
/// session that will not commit cannot loop.
/// The files are charged to the flying leg's own worker: another session of the plane (a Done leg's) stopping while the flying
/// leg has a live worker or a queued or running job is let through with no nudge and no ring (#1392).
/// The flying leg's own worker or ticker stopping while a job of that leg is live is let through too, and an open card is left
/// as it is, even when the plane is clean, until the next stop after the job ends (#1533).
/// The ring offers 'Tell it to commit', 'Tell it to revert them' too when every file is a tracked modification, and 'Tell it to delete them'
/// instead when every file is untracked.
/// Nothing is left behind starts here, before a leg finishes or a flight lands.
/// </summary>
/// <remarks>
/// Only a plane the node flies counts: Claude Code makes its own worktrees under <c>.claude/worktrees</c> too, and a
/// session in one of those is none of the node's business. Every other session, and a hook it cannot read, gets no
/// answer, which lets the stop through.
/// </remarks>
public sealed class StopGate(NodeState state, Planes planes)
{
    /// <summary>The ring raised when a session stops a second time with the files still there.</summary>
    public const string Kind = "stopped-uncommitted";

    /// <summary>
    /// The Stop decision for <paramref name="hook"/>, as Claude Code reads it on stdout
    /// (<c>{"decision":"block","reason":…}</c>), or null to let the stop through.
    /// </summary>
    public async Task<string?> DecideAsync(JsonElement hook, CancellationToken cancellationToken)
    {
        if (hook.ValueKind != JsonValueKind.Object
            || ClaudeAgentsJson.Text(hook, "hook_event_name") != "Stop"
            || ClaudeAgentsJson.Text(hook, "session_id") is not { Length: > 0 } sessionId
            || ClaudeAgentsJson.Text(hook, "cwd") is not { Length: > 0 } cwd
            // A subagent's stop is its parent's business, as in HookBook.
            || ClaudeAgentsJson.Text(hook, "agent_id") is { Length: > 0 }
            || PlaneAt(state, cwd) is not { } flight)
        {
            return null;
        }

        // The files are charged to the flying leg's worker. A session that is not it (a Done leg's worker, a redone leg's old one)
        // stopping while that leg's work is live is not told to commit it, and rings nothing: the work is in progress (#1392).
        if (IsBystander(flight, sessionId))
        {
            return null;
        }

        // The flying leg's own worker or ticker stopping while a job of that leg is queued or running: the dirty plane is that job's
        // edit in progress (a mutation test, say), and the job's end wakes the session. No nudge, no card, and an open card is neither
        // closed nor rung again; the next stop after the job ends is checked as before (#1533).
        if (IsOwnerOfLiveWork(flight, sessionId))
        {
            return null;
        }

        var files = await planes.UncommittedFilesAsync(flight.Worktree, cancellationToken);
        var uncommitted = Planes.Describe(files);
        var subject = Subject(flight);
        if (uncommitted is null)
        {
            state.CloseCardsAbout(subject, "committed", Kind);
            return null;
        }

        // Real work is committed. A file the session made only to look (a scratch test or capture) is deleted by the session
        // itself, on this nudge or a button a person pressed, and named in its report: the node never removes a file.
        var scratch = files.Where(l => l.StartsWith("??", StringComparison.Ordinal)).Select(Name).Where(IsLikelyScratch).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var likely = scratch.Count > 0 ? $" {string.Join(", ", scratch)} looks like scratch." : "";
        var reason = $"{uncommitted} in {flight.Worktree}: Commit real work; a scratch edit to a tracked file is reverted with git restore --staged --worktree <file> (clears staged and unstaged edits alike; never deleted: that removes the source file); an untracked scratch file you made (a look-only test or capture) is deleted. Check git status is clean after.{likely} A file that is not work but must stay goes in .gitignore. Nothing is left behind in a plane.";
        // Claude Code sets stop_hook_active on a stop that a Stop hook already sent back to work: told once this turn.
        if (hook.TryGetProperty("stop_hook_active", out var active) && active.ValueKind == JsonValueKind.True)
        {
            var choices = new List<CardChoice> { new() { Label = "Tell it to commit", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId), Args = [reason] } };
            if (files.Count > 0 && files.All(IsTrackedModification))
            {
                var named = string.Join(", ", files.Select(RelativePath).Distinct(StringComparer.Ordinal));
                choices.Add(new CardChoice { Label = "Tell it to revert them", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId),
                    Args = [$"Revert these scratch edits in {flight.Worktree} with git restore --staged --worktree {named}. Then check git status is clean, and say so in your report."] });
            }
            else if (files.Count > 0 && files.All(l => l.StartsWith("??", StringComparison.Ordinal)))
            {
                // Paths from the plane's root, so a name that exists in two folders is not ambiguous.
                var named = string.Join(", ", files.Select(RelativePath).Distinct(StringComparer.Ordinal));
                choices.Add(new CardChoice { Label = "Tell it to delete them", Verb = Verbs.Say, Target = Verbs.SessionTarget(sessionId),
                    Args = [$"Delete these untracked files from {flight.Worktree}: {named}. Then check git status is clean, and say so in your report."] });
            }
            state.RaiseCard(CardBin.Ring, Kind, subject, $"{flight.Code}: a session stopped with {uncommitted}", $"it was told once to commit, revert or delete them and stopped again, so the node will not tell it a third time by itself",
                choices,
                summary: Summary(flight.Code, files));
            return null;
        }
        return Decision(reason);
    }

    /// <summary>
    /// Whether <paramref name="sessionId"/> is a known session that is not the flying leg's current worker or ticker, while that leg has a
    /// live worker or ticker session or a queued or running job: the dirty files are that live work's, not this session's. A session the
    /// node has no row for, or a plane with no flying leg or no live work, is not one (today's behaviour).
    /// </summary>
    private bool IsBystander(FlightRow flight, string sessionId)
    {
        if (Lookup(flight, sessionId) is not var (leg, row, current))
        {
            return false;
        }
        if (current.Contains(row.Id, StringComparer.Ordinal))
        {
            return false;
        }
        var liveWorker = state.Sessions().Any(s => s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
            && s.Id != row.Id && current.Contains(s.Id, StringComparer.Ordinal));
        return liveWorker || HasLiveJob(state, flight.Code, leg.Name);
    }

    /// <summary>Whether a job of this leg is queued or running: the one test for 'this leg has live work' (#1392, #1533).</summary>
    internal static bool HasLiveJob(NodeState state, string flight, string leg) =>
        state.Jobs().Any(j => j.Flight == flight && j.Leg == leg && j.State is JobState.Queued or JobState.Running);

    /// <summary>Whether the session is the flying leg's current worker or ticker and a job of that leg is live (#1533).</summary>
    private bool IsOwnerOfLiveWork(FlightRow flight, string sessionId)
    {
        return Lookup(flight, sessionId) is var (leg, row, current)
            && current.Contains(row.Id, StringComparer.Ordinal) && HasLiveJob(state, flight.Code, leg.Name);
    }

    /// <summary>
    /// The flying leg, the session's row and the leg's current worker and ticker ids, or null when the plane has no flying leg or the
    /// node has no row for the session: the one lookup behind <see cref="IsBystander"/> and <see cref="IsOwnerOfLiveWork"/>.
    /// </summary>
    private (LegRow Leg, SessionRow Row, string[] Current)? Lookup(FlightRow flight, string sessionId)
    {
        var leg = state.Legs(flight.Code).FirstOrDefault(l => l.State == LegState.Flying);
        var row = state.Sessions().FirstOrDefault(s => s.SessionId == sessionId || s.Id == sessionId
            || (s.EarlierSessionIds?.Contains(sessionId, StringComparer.Ordinal) ?? false));
        if (leg is null || row is null)
        {
            return null;
        }
        return (leg, row, new[] { leg.WorkerJob, leg.TickerJob }.Where(j => !string.IsNullOrEmpty(j)).Select(j => j!).ToArray());
    }

    /// <summary>
    /// What the ring says: which files (their names, or how many plus the first few), that the session was told once and stopped
    /// again, and that they stay in the plane until committed. It does not repeat the choice's label.
    /// </summary>
    internal static string Summary(string code, IReadOnlyList<string> porcelain)
    {
        // Names only, never a path: a path of three folders would read as a log line and the summary would be thrown away.
        // A porcelain line is two status letters, a space, then the path (a rename "old -> new": the new one).
        var names = porcelain
            .Select(l => l.Length > 3 ? l[3..] : l)
            .Select(p => p.Contains(" -> ", StringComparison.Ordinal) ? p[(p.LastIndexOf(" -> ", StringComparison.Ordinal) + 4)..] : p)
            .Select(p => Path.GetFileName(p.Trim().Trim('"').TrimEnd('/', '\\')))
            .Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var count = porcelain.Count;
        var which = count == 1 && names.Count == 1
            ? $"{names[0]}"
            : $"{count} files, {string.Join(", ", names.Take(3))}{(count > 3 ? " and more" : "")}";
        return $"The worker of {code} was told once to commit, revert or delete {which} and stopped again with {(count == 1 ? "it" : "them")} still there. It can be told once more; the files stay in the plane until committed, reverted or deleted.";
    }

    /// <summary>Whether a porcelain line is a tracked file modified (M in either column), not an add, delete, rename or untracked.</summary>
    private static bool IsTrackedModification(string porcelain) =>
        porcelain.Length > 3 && porcelain[0] is (' ' or 'M') && porcelain[1] is (' ' or 'M') && (porcelain[0] == 'M' || porcelain[1] == 'M');

    private static string RelativePath(string porcelain)
    {
        var p = porcelain.Length > 3 ? porcelain[3..] : porcelain;
        if (p.Contains(" -> ", StringComparison.Ordinal)) p = p[(p.LastIndexOf(" -> ", StringComparison.Ordinal) + 4)..];
        return p.Trim().Trim('"').TrimEnd('/', '\\');
    }

    private static string Name(string porcelain) => Path.GetFileName(RelativePath(porcelain));

    /// <summary>Whether a file name (not its path) looks like scratch: *Scratch*, Zz* or Tmp*, any case.</summary>
    internal static bool IsLikelyScratch(string name) =>
        name.Contains("Scratch", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Zz", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("Tmp", StringComparison.OrdinalIgnoreCase);

    /// <summary>The flight not landed whose plane holds <paramref name="cwd"/>, the plane itself or a folder in it.</summary>
    internal static FlightRow? PlaneAt(NodeState state, string cwd)
    {
        string folder;
        try
        {
            folder = Normal(cwd);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
        var comparison = PathComparison;
        return state.Flights().FirstOrDefault(f => f.State != FlightState.Landed && Normal(f.Worktree) is var plane
            && (folder.Equals(plane, comparison) || folder.StartsWith(plane + Path.DirectorySeparatorChar, comparison)));
    }

    /// <summary>How paths compare on this machine: case-insensitive on Windows.</summary>
    internal static StringComparison PathComparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static string Normal(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>The flying leg, whose worker it most likely is, else the flight: its cards close when that finishes or lands.</summary>
    private string Subject(FlightRow flight) =>
        state.Legs(flight.Code).FirstOrDefault(l => l.State == LegState.Flying) is { } leg
            ? Verbs.LegTarget(flight.Code, leg.Name)
            : Verbs.FlightTarget(flight.Code);

    // Written through a Utf8JsonWriter, which needs no serializer metadata, as HookCommands does.
    private static string Decision(string reason)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("decision", "block");
            writer.WriteString("reason", reason);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
