namespace Pilot.Node.Flights;

/// <summary>
/// Makes a plane's submodules follow the recorded pins after the node moved the plane's HEAD (#1837): a merge, fast-forward,
/// rebase or reset leaves a submodule checked out at its old commit, so the plane reads dirty and the clean checks refuse.
/// </summary>
public static class PlaneSubmodules
{
    /// <summary>Whether the folder holds a .gitmodules.</summary>
    public static bool UsesSubmodules(string folder)
    {
        try
        {
            return File.Exists(Path.Combine(folder, ".gitmodules"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Syncs after a successful move (<paramref name="moved"/>, the git run that moved HEAD) and hands the run back, so a call site adds no line.</summary>
    public static async Task<GitRun> AfterMoveAsync(IGit git, string plane, GitRun moved, CancellationToken cancellationToken)
    {
        if (moved.Ok)
        {
            await SyncAsync(git, plane, cancellationToken);
        }
        return moved;
    }

    /// <summary>
    /// Brings <paramref name="plane"/>'s submodules to the recorded pins where it holds a .gitmodules, without undoing a worker's
    /// uncommitted bump: a submodule <c>git submodule status</c> shows as uninitialized (a leading <c>-</c>) gets
    /// <c>git submodule update --init --recursive -- &lt;path&gt;</c>, and the rest go through <see cref="HealStaleAsync"/>, which
    /// updates only a stale checkout (clean inside, an ancestor of its pin) and leaves one ahead of, diverged from its pin or dirty inside.
    /// A repo without a .gitmodules makes no git run. A failure is said on stderr and not thrown: the clean checks after it still refuse what stays dirty.
    /// </summary>
    public static async Task SyncAsync(IGit git, string plane, CancellationToken cancellationToken)
    {
        if (!UsesSubmodules(plane))
        {
            return;
        }
        try
        {
            var status = await git.RunAsync(["submodule", "status"], plane, cancellationToken);
            if (!status.Ok)
            {
                System.Console.Error.WriteLine($"git submodule status in {plane} failed: {status.Why}");
            }
            foreach (var path in Uninitialized(status.Ok ? status.Output : ""))
            {
                var update = await git.RunAsync(["submodule", "update", "--init", "--recursive", "--", path], plane, cancellationToken);
                if (!update.Ok)
                {
                    System.Console.Error.WriteLine($"git submodule update of {path} in {plane} failed: {update.Why}");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Console.Error.WriteLine($"submodule update of {plane} failed: {ex.Message}");
        }
        await HealStaleAsync(git, plane, cancellationToken);
    }

    /// <summary>The paths <c>git submodule status</c> shows as uninitialized: a line <c>-&lt;sha&gt; &lt;path&gt;</c>, which carries no description.</summary>
    internal static IEnumerable<string> Uninitialized(string status)
    {
        foreach (var raw in status.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length > 1 && line[0] == '-' && line.IndexOf(' ') is var space and > 1 && space < line.Length - 1)
            {
                yield return line[(space + 1)..];
            }
        }
    }

    /// <summary>
    /// Heals a plane whose only dirt is a stale submodule checkout (#1837): a gitlink changed in the worktree only
    /// (<c>1 .M SC.. 160000 160000 160000</c>), whose submodule is clean inside and whose checked-out commit is an ancestor of the
    /// recorded pin, is updated to the pin. A checkout ahead of or diverged from its pin, dirty inside, a staged gitlink, a file change
    /// and a pin the submodule cannot find are left, for the clean check after it to refuse (they may be a worker's uncommitted bump).
    /// A repo without a .gitmodules, or a clean plane, makes no further git run. Never throws for git's answer.
    /// </summary>
    public static async Task HealStaleAsync(IGit git, string plane, CancellationToken cancellationToken)
    {
        if (!UsesSubmodules(plane))
        {
            return;
        }
        try
        {
            if ((await git.RunAsync(["status", "--porcelain"], plane, cancellationToken)).Output.Trim().Length == 0)
            {
                return;
            }
            var v2 = await git.RunAsync(["status", "--porcelain=v2"], plane, cancellationToken);
            if (!v2.Ok)
            {
                return;
            }
            foreach (var line in v2.Output.Split('\n'))
            {
                var parts = line.TrimEnd('\r').Split(' ', 9);
                if (parts.Length != 9 || parts[0] != "1" || parts[1] != ".M" || parts[2] != "SC.." || parts[3] != "160000" || parts[4] != "160000" || parts[5] != "160000")
                {
                    continue;
                }
                var pin = parts[7];
                var path = parts[8];
                var sub = Path.Combine(plane, path);
                var checkedOut = await git.RunAsync(["rev-parse", "HEAD"], sub, cancellationToken);
                if (!checkedOut.Ok || checkedOut.Output.Trim() is not { Length: > 0 } from)
                {
                    continue;
                }
                if (!(await git.RunAsync(["cat-file", "-e", pin + "^{commit}"], sub, cancellationToken)).Ok)
                {
                    await git.RunAsync(["fetch", "--quiet", "origin"], sub, cancellationToken);
                    if (!(await git.RunAsync(["cat-file", "-e", pin + "^{commit}"], sub, cancellationToken)).Ok)
                    {
                        continue;
                    }
                }
                if (!(await git.RunAsync(["merge-base", "--is-ancestor", from, pin], sub, cancellationToken)).Ok)
                {
                    continue;
                }
                var update = await git.RunAsync(["submodule", "update", "--init", "--recursive", "--", path], plane, cancellationToken);
                System.Console.Error.WriteLine(update.Ok
                    ? $"healed stale submodule {path} in {plane}: {from} to {pin}"
                    : $"healing submodule {path} in {plane} failed: {update.Why}");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Console.Error.WriteLine($"healing submodules of {plane} failed: {ex.Message}");
        }
    }
}
