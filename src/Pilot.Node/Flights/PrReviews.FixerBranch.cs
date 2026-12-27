using Pilot.Contracts;

namespace Pilot.Node.Flights;

// The fixer's branch: who holds it, whether that worktree may be borrowed, and the base merged into an own PR's branch.
public sealed partial class PrReviews
{
    // Another worktree of the clone (not the fix plane's own folder) that has the branch checked out, or null.
    private async Task<string?> HolderOfBranchAsync(string clone, string fixPlane, string branch, CancellationToken cancellationToken)
    {
        if (await planes.WorktreesAsync(clone, cancellationToken) is not { } listed)
        {
            return null;
        }
        return listed.FirstOrDefault(w => !w.Prunable && w.Branch == branch && !SamePath(w.Path, fixPlane)) is { } w2 ? Path.GetFullPath(w2.Path) : null;
    }

    // A live session that is not a fixer and works in the worktree: the PR's authoring session, which answers a review itself.
    private SessionRow? AuthoringSessionIn(string holder) =>
        state.Sessions().FirstOrDefault(s => s.State != SessionState.Ended && s.State != SessionState.Failed && !s.Archived && !s.Gone
            && !AdmissionGate.IsFixer(s) && s.Cwd is { Length: > 0 } cwd && SamePath(cwd, holder));

    private static string AuthorHoldsReason(SessionRow author, string holder, string branch) =>
        $"the session {author.Name} works in {holder}, which holds {branch}, so it answers the review itself and a second fixer would push beside it";

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // A holder is borrowed when it is clean, at origin/<branch>, directly under <clone>/.claude/worktrees, and no live session is in it.
    // Null when the holder may be borrowed; else why not.
    private async Task<string?> WhyNotBorrowAsync(string clone, string holder, string branch, CancellationToken cancellationToken)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(holder)));
        if (parent is null || !SamePath(parent, Path.Combine(clone, ".claude", "worktrees")))
        {
            return "it lies outside <clone>/.claude/worktrees";
        }
        if (state.Sessions().Any(s => s.State != SessionState.Ended && s.Cwd is { Length: > 0 } cwd && SamePath(cwd, holder)))
        {
            return "a live session works in it";
        }
        if (await planes.IsDirtyAsync(holder, cancellationToken) != false)
        {
            return "it holds uncommitted changes";
        }
        var head = await git.RunAsync(["rev-parse", "HEAD"], holder, cancellationToken);
        var tip = await git.RunAsync(["rev-parse", $"refs/remotes/origin/{branch}"], clone, cancellationToken);
        return head.Ok && tip.Ok && string.Equals(head.Output.Trim(), tip.Output.Trim(), StringComparison.OrdinalIgnoreCase)
            ? null : "it is not at origin's head of the branch";
    }

    /// <summary>
    /// Merges the base of <paramref name="pr"/> into its branch (<c>git merge --no-edit</c>) in a throwaway worktree of the clone pilot
    /// holds and pushes it plainly, a fast-forward of the head read; a recheck of the controller's own PR (#286). Never a rebase and
    /// never a force push, as with a flight's branch (#395). Null when it is pushed; else why not, and whether the merge conflicted
    /// (aborted, nothing pushed).
    /// </summary>
    public async Task<(bool Conflicts, string Why)?> MergeBaseIntoOwnBranchAsync(PrRef pr, PullRequest read, CancellationToken cancellationToken)
    {
        var clone = TrackedClone(pr);
        if (clone is null)
        {
            return (false, $"{pr.Repo} is not a repo the node tracks");
        }
        if (read.HeadRef.Length == 0 || read.Base.Length == 0 || read.Fork)
        {
            return (false, read.Fork ? "its branch is on a fork" : "gh did not say its branch and base");
        }
        if (Of(pr) is { Fixer: not null } or { FixerDue: true })
        {
            return (false, "a fixer is working on its branch");
        }
        var branch = read.HeadRef;
        var worktree = Path.Combine(clone, ".claude", "worktrees", $"update-{Slug(pr.Name)}-{pr.Number}");
        try
        {
            var fetch = await git.RunAsync(["fetch", "--quiet", "origin", read.Base, $"+refs/heads/{branch}:refs/remotes/origin/{branch}"], clone, cancellationToken);
            if (!fetch.Ok)
            {
                return (false, $"git could not fetch {branch} and {read.Base}: {fetch.Why}");
            }
            var tip = await git.RunAsync(["rev-parse", $"refs/remotes/origin/{branch}"], clone, cancellationToken);
            if (!tip.Ok || !string.Equals(tip.Output.Trim(), read.Head, StringComparison.OrdinalIgnoreCase))
            {
                return (false, $"{branch} is not at the head read from GitHub ({CommitRefs.Short(read.Head)}), so it is left alone");
            }
            worktree = await planes.PinAsync(clone, worktree, read.Head, cancellationToken);
            var onto = await BaseTip.AskAsync(git, github, clone, read.Base, cancellationToken);
            var merge = await BaseTip.MergeAsync(git, worktree, $"origin/{read.Base}", onto, branch, cancellationToken);
            if (!merge.Ok)
            {
                // Only unmerged files make a conflict a fixer can resolve; another refusal (no identity, a hook) starts none.
                var unmerged = await git.RunAsync(["diff", "--name-only", "--diff-filter=U"], worktree, cancellationToken);
                await git.RunAsync(["merge", "--abort"], worktree, cancellationToken);
                var conflicts = unmerged.Ok && unmerged.Output.Trim().Length > 0;
                return (conflicts, $"merging {read.Base} into {branch} {(conflicts ? "conflicts" : "was refused by git")} ({merge.Why})");
            }
            // A plain push: the merge sits on the head read, so it is a fast-forward, refused if the branch moved since.
            var push = await git.RunAsync(["push", "origin", $"HEAD:refs/heads/{branch}"], worktree, cancellationToken);
            return push.Ok ? null : (false, $"git could not push {branch}: {push.Why}");
        }
        catch (FlightException ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            await planes.RemoveAsync(clone, worktree, cancellationToken, force: true);
        }
    }
}
