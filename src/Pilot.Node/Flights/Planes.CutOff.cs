namespace Pilot.Node.Flights;

/// <summary>What a plane about to be made would be: asked of a create that keeps a note, only when neither the folder nor the branch is there.</summary>
public sealed record PlaneStart(string Branch, string Worktree, string Base);

/// <summary>What clearing a cut-off create removed and kept; <see cref="Done"/> is false when a part is still held, to be tried again.</summary>
public sealed record CutOffClearing(IReadOnlyList<string> Removed, IReadOnlyList<string> Kept, bool Done);

public sealed partial class Planes
{
    /// <summary>What a create that keeps a note may be cut off from: null when the folder or the branch is there already, which is not this create's.</summary>
    private async Task<PlaneStart?> StartOfAsync(string repoPath, string worktree, string branch, string baseRef, CancellationToken cancellationToken)
    {
        if (Directory.Exists(worktree) || File.Exists(worktree)
            || (await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{branch}"], repoPath, cancellationToken)).Ok)
        {
            return null;
        }
        var commit = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"{baseRef}^{{commit}}"], repoPath, cancellationToken);
        return new PlaneStart(branch, worktree, commit.Ok ? commit.Output.Trim() : "");
    }

    /// <summary>
    /// Removes what the create of <paramref name="note"/> left when it was cut off: the noted folder, when git's entry for it (if it has
    /// one) is on the noted branch, git's record of it, and the branch when it has no commit past what it was made from. Nothing else is
    /// touched: a worktree another program is making beside it (locked, initializing) is not the noted path and stays. A part that is
    /// still held leaves <see cref="CutOffClearing.Done"/> false.
    /// </summary>
    public async Task<CutOffClearing> ClearCutOffAsync(CreateNote note, CancellationToken cancellationToken)
    {
        var removed = new List<string>();
        var kept = new List<string>();
        var done = true;
        if (!Directory.Exists(note.RepoPath))
        {
            return new CutOffClearing(removed, [$"{note.RepoPath} is gone, so nothing of it can be read"], true);
        }
        if (await WorktreesAsync(note.RepoPath, cancellationToken) is not { } listed)
        {
            return new CutOffClearing(removed, ["git could not list the repo's worktrees"], false);
        }
        var worktree = note.Worktree;
        var entry = listed.FirstOrDefault(w => SamePath(w.Path, worktree));
        // Cut off between git writing the entry and putting it on the branch, it is detached at a commit of zeros, as no finished worktree is.
        var ours = entry is null || string.Equals(entry.Branch, note.Branch, StringComparison.Ordinal) || entry is { Branch: null, Head: { } head } && head.All(c => c == '0');
        if (entry is not null && !ours)
        {
            kept.Add($"{worktree}: git has it on {entry.Branch ?? "a detached commit"}, so it is not this create's");
        }
        else if (entry is null && Directory.Exists(Path.Combine(worktree, ".git")))
        {
            kept.Add($"{worktree}: it is a repository of its own, so it is not this create's");
        }
        else if (entry is not null || Directory.Exists(worktree))
        {
            var had = Directory.Exists(worktree);
            GitRun? remove = null;
            if (entry is not null)
            {
                // A killed git worktree add leaves its lock (initializing) behind, which remove and prune both respect.
                await git.RunAsync(["worktree", "unlock", worktree], note.RepoPath, cancellationToken);
                remove = await git.RunAsync(["worktree", "remove", "--force", worktree], note.RepoPath, cancellationToken);
            }
            if (Directory.Exists(worktree))
            {
                // Git refuses a folder with no .git file, which a half-written one is: it is deleted here, and pruned below.
                if (remove is { Ok: false } && File.Exists(Path.Combine(worktree, ".git")))
                {
                    kept.Add($"{worktree}: git could not remove it ({remove.Why})");
                    done = false;
                }
                else if (!RemovalQueue.TryDelete(worktree, out var why))
                {
                    kept.Add($"{worktree}: still held ({why})");
                    done = false;
                }
            }
            await git.RunAsync(["worktree", "prune"], note.RepoPath, cancellationToken);
            if (had && !Directory.Exists(worktree))
            {
                removed.Add($"the folder {worktree}");
            }
            if (entry is not null && await WorktreesAsync(note.RepoPath, cancellationToken) is { } after && !after.Any(w => SamePath(w.Path, worktree)))
            {
                removed.Add("git's record of the worktree");
            }
        }

        var tip = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/heads/{note.Branch}"], note.RepoPath, cancellationToken);
        if (!tip.Ok)
        {
            return new CutOffClearing(removed, kept, done);
        }
        var sha = tip.Output.Trim();
        if (await WorktreesAsync(note.RepoPath, cancellationToken) is not { } now)
        {
            kept.Add($"the branch {note.Branch}: git could not list the repo's worktrees");
            done = false;
        }
        else if (now.FirstOrDefault(w => string.Equals(w.Branch, note.Branch, StringComparison.Ordinal)) is { } holder)
        {
            kept.Add($"the branch {note.Branch}: it is checked out at {holder.Path}");
            done &= !SamePath(holder.Path, worktree);
        }
        else if (note.Base.Length == 0)
        {
            kept.Add($"the branch {note.Branch}: the commit it was made from was not noted, so it may have commits of its own");
        }
        else if (await git.RunAsync(["merge-base", "--is-ancestor", sha, note.Base], note.RepoPath, cancellationToken) is { Ok: false } past)
        {
            // Git answers 1 for no ancestor; anything else is no answer.
            kept.Add(past.ExitCode == 1
                ? $"the branch {note.Branch}: it has commits of its own, past what it was made from"
                : $"the branch {note.Branch}: git could not say whether it has commits of its own ({past.Why})");
        }
        else
        {
            // The tip is compared as the ref is deleted: a commit put on it meanwhile keeps it.
            var delete = await git.RunAsync(["update-ref", "-d", $"refs/heads/{note.Branch}", sha], note.RepoPath, cancellationToken);
            if (delete.Ok)
            {
                removed.Add($"the branch {note.Branch}");
            }
            else
            {
                kept.Add($"the branch {note.Branch}: {delete.Why}");
                done = false;
            }
        }
        return new CutOffClearing(removed, kept, done);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
