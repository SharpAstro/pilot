using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>What the node says to a fixer that ended its turn with the PR's head unmoved: what is left, then what to do about it.</summary>
    private static string ResumeText(PrReviewRow review, string? left) =>
        (left is null ? $"Your turn ended with nothing pushed: the PR's head is still {CommitRefs.Short(review.Head)}. " : $"Your turn ended with work not on the PR: {left}. ")
        + "Commit and push it to the PR's branch, and comment on the PR; or, if something stops you (a refused push, a failing build), say what in a PR comment and end your turn. "
        + $"If nothing should be pushed (the author is fixing it, the work is superseded, every point asks for no change), run `{EndFixCommand(review)}` and end your turn.";

    /// <summary>The command a fixer runs to end its round on purpose (pilot #2100), its PR filled in.</summary>
    internal static string EndFixCommand(PrReviewRow review) => $"pilot review end-fix {review.Repo}#{review.Number} \"<reason>\" [--superseded] [--no-change-needed]";

    /// <summary>
    /// What an ended fixer left in its worktree that the PR does not have: its uncommitted files and its commits past the PR's head, in a line; null when
    /// nothing (or no worktree of its own). A worktree git could not read all of is named as left work too, so its folder is kept, never removed.
    /// </summary>
    private async Task<(string? Line, WorkPast? Work, string? Unread)> LeftWorkAsync(PrReviewRow review, CancellationToken cancellationToken)
    {
        // A borrowed holder was clean at the PR's head, so what it holds past it is the fixer's (#1439).
        if (review.FixWorktree is not { } worktree)
        {
            return (null, null, null);
        }
        var (work, unread) = await ReadWorkPastAsync(worktree, review.Head, cancellationToken);
        var line = unread is null ? work?.Line : $"{(work is { } read ? $"{read.Line}, and maybe more" : "work")} git could not read ({unread})";
        return (line, work, unread);
    }

    /// <summary>What a worktree holds that the PR does not have: its commits past <c>head</c> and its uncommitted files, as a line and as counts.</summary>
    private sealed record WorkPast(string Line, int Commits, int Files);

    /// <summary>
    /// The work in <paramref name="worktree"/> past <paramref name="head"/> (the PR's head): commits not on it and uncommitted files, as far as git read
    /// them (a failed <c>git status</c> counts no files, failed reads of the commits count none); null when nothing was read (or no folder). A caller about
    /// to remove the folder, re-make it or let the PR go reads it with <see cref="ReadWorkPastAsync"/>, which also says when git could not read all of it.
    /// </summary>
    private async Task<WorkPast?> WorkPastAsync(string worktree, string head, CancellationToken cancellationToken) =>
        (await ReadWorkPastAsync(worktree, head, cancellationToken)).Work;

    /// <summary>
    /// <see cref="WorkPastAsync"/> with why git could not read all of the folder: <c>Unread</c> is set when the folder exists and <c>git status</c>
    /// failed, both reads of its commits failed, or git could not be run in it. <c>Work</c> still holds what was read (the commits when only the status
    /// failed), so a failed status never hides them. Unread means the folder may hold more: it is kept, never removed or re-made, and the PR is held.
    /// Both are null for a folder that is gone or holds nothing.
    /// </summary>
    private async Task<(WorkPast? Work, string? Unread)> ReadWorkPastAsync(string worktree, string head, CancellationToken cancellationToken)
    {
        // No checkout of its own (gone, or emptied by a removal): git would answer for the clone around it, so nothing is read.
        if (!Planes.IsCheckout(worktree))
        {
            return (null, null);
        }
        try
        {
            var status = await git.RunAsync(["status", "--porcelain"], worktree, cancellationToken);
            var ahead = await git.RunAsync(["log", "--format=%h %s", $"{head}..HEAD"], worktree, cancellationToken);
            if (!ahead.Ok)
            {
                // The PR's head is not in this clone (someone else pushed it): what HEAD has that no remote branch has is what is not pushed.
                ahead = await git.RunAsync(["log", "--format=%h %s", "HEAD", "--not", "--remotes"], worktree, cancellationToken);
            }
            var failed = new List<string>();
            if (!status.Ok)
            {
                failed.Add($"git status failed in it: {status.Why}");
            }
            if (!ahead.Ok)
            {
                failed.Add($"git log failed in it: {ahead.Why}");
            }
            var unread = failed.Count > 0 ? string.Join("; ", failed) : null;
            // Not trimmed: a line's leading space is its first status letter (Planes.PorcelainPath).
            string[] files = status.Ok ? status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries) : [];
            string[] commits = ahead.Ok ? ahead.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            var parts = new List<string>();
            if (commits.Length > 0)
            {
                parts.Add($"{commits.Length} commit{(commits.Length == 1 ? "" : "s")} not pushed ({string.Join("; ", commits.Take(3))}{(commits.Length > 3 ? "; ..." : "")})");
            }
            if (files.Length > 0)
            {
                parts.Add($"{files.Length} file{(files.Length == 1 ? "" : "s")} not committed ({string.Join(", ", files.Take(5).Select(Planes.PorcelainPath))}{(files.Length > 5 ? ", ..." : "")})");
            }
            return (parts.Count > 0 ? new WorkPast(string.Join(", and ", parts), commits.Length, files.Length) : null, unread);
        }
        catch (Exception ex) when (ex is FlightException or System.ComponentModel.Win32Exception or IOException)
        {
            return (null, $"git could not be run in it: {ex.Message}");
        }
    }
}
