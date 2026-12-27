namespace Pilot.Node.Flights;

public partial interface IGitHub
{
    /// <summary>The commit <paramref name="branch"/> of the repo at <paramref name="repoPath"/> is at; null when there is no such branch. Throws a <see cref="FlightException"/> when GitHub cannot be asked.</summary>
    Task<string?> BranchTipAsync(string repoPath, string branch, CancellationToken cancellationToken);
}

/// <summary>
/// The commit that a branch of the remote is at, as GitHub says it. A clone says that from its last fetch, and by a name that may stand for something else there. So GitHub is asked where it decides: before a pass goes along
/// to a new head, before the node itself brings the base into a branch or pushes to the base, and for what a reviewer compares with. It is a call, so never under the commander's lock.
/// </summary>
internal static class BaseTip
{
    /// <summary>
    /// The commit <paramref name="baseRef"/> (<c>main</c>, <c>origin/main</c>) is at, which the clone at <paramref name="folder"/> holds by then. Null where GitHub does not say or the commit does not come: then nothing
    /// is known to be the base's.
    /// </summary>
    public static async Task<string?> AskAsync(IGit git, IGitHub github, string folder, string baseRef, CancellationToken cancellationToken)
    {
        string? tip;
        try
        {
            tip = await github.BranchTipAsync(folder, RemoteNames.BranchOf(baseRef), cancellationToken);
        }
        catch (FlightException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // gh's own time ran out, which is no answer either.
            return null;
        }
        if (tip is null || !MergeBatcher.WholeSha(tip))
        {
            return null;
        }
        if (!await HeldAsync())
        {
            await git.RunAsync(["fetch", "--quiet", "origin", tip], folder, cancellationToken);
        }
        return await HeldAsync() ? tip : null;

        async Task<bool> HeldAsync() => (await git.RunAsync(["cat-file", "-e", $"{tip}^{{commit}}"], folder, cancellationToken)).Ok;
    }

    /// <summary>
    /// Merges the base <paramref name="baseRef"/> (<c>origin/main</c>) into <paramref name="branch"/>, which is checked out at <paramref name="folder"/>: the commit that GitHub says it is at (<paramref name="tip"/>), else what
    /// was fetched of it. The merge is titled by the base's name, as git titles one.
    /// </summary>
    public static Task<GitRun> MergeAsync(IGit git, string folder, string baseRef, string? tip, string branch, CancellationToken cancellationToken) =>
        git.RunAsync(["merge", "--no-edit", "-m", RemoteNames.MergeTitle(baseRef, branch), tip ?? baseRef], folder, cancellationToken);
}
