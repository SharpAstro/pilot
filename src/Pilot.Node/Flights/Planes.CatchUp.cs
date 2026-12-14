namespace Pilot.Node.Flights;

public sealed partial class Planes
{
    /// <summary>
    /// Brings a plane up to the latest <c>origin/&lt;base&gt;</c> before a session starts in it (#892): a planner, a leg's validator or its worker.
    /// A plane was branched from the base once, when its flight was made, and nothing took the base in after, so a flight held for days planned
    /// and worked on an old main (TIA1993's first leg ran 167 commits behind, without the work of the flight it had waited for).
    /// <para>
    /// The node takes the base only where that cannot lose or tangle anything: a fetch, then a fast-forward of a plane that holds no commits
    /// of its own and nothing uncommitted. A plane with its own commits is merged by its worker, whose brief opens with
    /// <c>git merge --no-edit origin/&lt;base&gt;</c> and its conflicts; a failed fetch is said, and the session starts on what the plane has.
    /// </para>
    /// Returns a line for the node's log when the plane moved, else null; never throws for git's answer.
    /// </summary>
    public async Task<string?> CatchUpAsync(string plane, string baseRef, CancellationToken cancellationToken)
    {
        var tracking = baseRef.StartsWith("origin/", StringComparison.Ordinal) ? baseRef : $"origin/{baseRef}";
        if (!(await git.RunAsync(["remote", "get-url", "origin"], plane, cancellationToken)).Ok)
        {
            return null;
        }
        var fetch = await git.RunAsync(["fetch", "--quiet", "origin"], plane, cancellationToken);
        if (!fetch.Ok)
        {
            await Error.WriteLineAsync($"planes: git fetch origin failed in {plane} ({fetch.Why}); the session starts on the base the plane has, which may be behind");
            return null;
        }
        var dirty = await git.RunAsync(["status", "--porcelain"], plane, cancellationToken);
        var own = await git.RunAsync(["rev-list", "--count", $"{tracking}..HEAD"], plane, cancellationToken);
        var behind = await git.RunAsync(["rev-list", "--count", $"HEAD..{tracking}"], plane, cancellationToken);
        if (!dirty.Ok || dirty.Output.Trim().Length > 0 || !own.Ok || own.Output.Trim() != "0" || !behind.Ok || behind.Output.Trim() is "0" or "")
        {
            // Up to date, or the plane's own work is in it: the worker merges the base itself, as its brief says.
            return null;
        }
        var forward = await git.RunAsync(["merge", "--ff-only", "--quiet", tracking], plane, cancellationToken);
        if (!forward.Ok)
        {
            await Error.WriteLineAsync($"planes: {plane} could not be fast-forwarded to {tracking} ({forward.Why}); the session starts on the base the plane has");
            return null;
        }
        await PlaneSubmodules.SyncAsync(git, plane, cancellationToken);
        var line = $"planes: {plane} fast-forwarded {behind.Output.Trim()} commit(s) to {tracking} before its session starts";
        await Error.WriteLineAsync(line);
        return line;
    }
}
