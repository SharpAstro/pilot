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
    /// Runs <c>git submodule update --init --recursive</c> in <paramref name="plane"/> where it holds a .gitmodules; a repo
    /// without one makes no git run. A failure is said on stderr and not thrown: the clean checks after it still refuse what stays dirty.
    /// </summary>
    public static async Task SyncAsync(IGit git, string plane, CancellationToken cancellationToken)
    {
        if (!UsesSubmodules(plane))
        {
            return;
        }
        try
        {
            var update = await git.RunAsync(["submodule", "update", "--init", "--recursive"], plane, cancellationToken);
            if (!update.Ok)
            {
                System.Console.Error.WriteLine($"git submodule update in {plane} failed: {update.Why}");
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
    }
}
