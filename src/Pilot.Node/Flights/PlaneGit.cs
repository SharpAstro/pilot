using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>pilot git status|diff|log|commit|fetch|merge|sync</c> (pilot #265): from a folder in a flight's plane the node runs that git step through
/// its <see cref="IGit"/> in the flight's worktree, whatever folder of the plane the caller stood in (the folder only names the flight), and only
/// while the plane is on the flight's branch. No hard reset, no push and no rebase exist here: a push is the node's, at a leg's finish, and a
/// branch takes its base by a merge. What a step prints goes back in the reply (<see cref="CommandResult.Output"/>), capped, and not to the journal.
/// </summary>
public sealed class PlaneGit(NodeState state, IGit git)
{
    /// <summary>The most a reply carries, in characters; the rest is cut with a line that says how to narrow the question.</summary>
    internal const int OutputCap = 60_000;

    private const int DefaultLogCap = 20;

    private static readonly string[] SubVerbs = ["status", "diff", "log", "commit", "fetch", "merge", "sync"];

    /// <summary>Runs <c>plane-git</c>: <c>args</c> are the caller's folder, the step, then the step's own words.</summary>
    public async Task<CommandResult> RunAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var args = command.Args ?? [];
        if (args.Length == 0)
        {
            return state.Complete(command, "git takes the caller's folder");
        }
        var cwd = Path.GetFullPath(args[0]);
        var flight = PlaneVerbs.FlightAt(state, cwd);
        if (flight is null)
        {
            return state.Complete(command, $"{cwd} is in no flight's plane, so pilot git runs nothing there. Outside a plane run git yourself, in the repo it is for.");
        }
        var step = args.Length > 1 ? args[1] : "";
        var words = args.Skip(2).ToArray();
        switch (step)
        {
            case "push":
                return state.Complete(command, "pilot git push is refused: a plane never pushes. The node pushes the flight's branch when the leg finishes (pilot leg finish done), and the controller lands it.");
            case "rebase":
                return state.Complete(command, "pilot git rebase is refused: a branch takes its base by a merge, never a rebase. Use pilot git merge (it fetches, then merges origin/" + BaseOf(flight) + ").");
        }
        if (!SubVerbs.Contains(step))
        {
            return state.Complete(command, $"pilot git {(step.Length == 0 ? "needs a step" : $"has no step {step}")}: the steps are {string.Join(", ", SubVerbs)}.");
        }

        var plane = Path.GetFullPath(flight.Worktree);
        var head = await Git(plane, cancellationToken, "rev-parse", "--abbrev-ref", "HEAD");
        var on = head.Ok ? head.Output.Trim() : "";
        if (on != flight.Branch)
        {
            return state.Complete(command, on is "" or "HEAD"
                ? $"the plane {plane} is on a detached HEAD, not on {flight.Branch}: pilot git runs on the flight's branch only. Put the plane back on it before going on."
                : $"the plane {plane} is on {on}, not on {flight.Branch}: pilot git runs on the flight's branch only. Put the plane back on it before going on.");
        }

        return step switch
        {
            "status" => await StatusAsync(command, flight, plane, cancellationToken),
            "diff" => await DiffAsync(command, cwd, plane, words, cancellationToken),
            "log" => await LogAsync(command, flight, plane, words, cancellationToken),
            "commit" => await CommitAsync(command, cwd, plane, words, cancellationToken),
            "fetch" => await FetchAsync(command, plane, cancellationToken),
            "merge" => await MergeAsync(command, flight, plane, cancellationToken),
            _ => await SyncAsync(command, flight, plane, cancellationToken),
        };
    }

    private static string BaseOf(FlightRow flight) => flight.Base.StartsWith("origin/", StringComparison.Ordinal) ? flight.Base["origin/".Length..] : flight.Base;

    private Task<GitRun> Git(string plane, CancellationToken cancellationToken, params string[] args) => git.RunAsync(args, plane, cancellationToken);

    private CommandResult Said(CommandRequest command, string text, string? cutHint = null) => state.Complete(command, null) with { Output = Capped(text, cutHint) };

    /// <summary>The text, or its first <see cref="OutputCap"/> characters (cut at a line) and a line naming what was cut and how to narrow it.</summary>
    internal static string Capped(string text, string? cutHint)
    {
        if (text.Length <= OutputCap)
        {
            return text;
        }
        var end = text.LastIndexOf('\n', OutputCap - 1);
        var kept = text[..(end > 0 ? end + 1 : OutputCap)];
        var cut = text[kept.Length..];
        var lines = cut.Count(c => c == '\n') + (cut.EndsWith('\n') ? 0 : 1);
        return $"{kept}... cut {lines} more line{(lines == 1 ? "" : "s")} ({cut.Length} characters) of {text.Length}. {cutHint ?? "Narrow it."}\n";
    }

    private CommandResult Failed(CommandRequest command, string what, GitRun run) =>
        state.Complete(command, $"git {what} failed: {(run.Why.Length > 0 ? run.Why : $"exit {run.ExitCode}")}");

    // A path the caller names, as the plane's own relative path with forward slashes; null when it resolves outside the plane.
    private static string? InPlane(string cwd, string plane, string word)
    {
        var full = Path.GetFullPath(word, cwd);
        if (!PlaneVerbs.Inside(plane, full))
        {
            full = Path.GetFullPath(word, plane);
            if (!PlaneVerbs.Inside(plane, full))
            {
                return null;
            }
        }
        var relative = Path.GetRelativePath(plane, full).Replace('\\', '/');
        return relative == "." ? "." : relative;
    }

    private static (List<string> Paths, string? Outside) Paths(string cwd, string plane, IEnumerable<string> words)
    {
        List<string> paths = [];
        foreach (var word in words)
        {
            if (InPlane(cwd, plane, word) is not { } path)
            {
                return ([], word);
            }
            paths.Add(path);
        }
        return (paths, null);
    }

    private async Task<CommandResult> StatusAsync(CommandRequest command, FlightRow flight, string plane, CancellationToken cancellationToken)
    {
        var status = await Git(plane, cancellationToken, "status", "--porcelain", "-uall");
        if (!status.Ok)
        {
            return Failed(command, "status", status);
        }
        var text = new StringBuilder($"## {flight.Branch}\n");
        var lines = status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        foreach (var line in lines)
        {
            text.Append(line).Append('\n');
        }
        if (lines.Length == 0)
        {
            text.Append("nothing to commit, working tree clean\n");
        }
        return Said(command, text.ToString(), "Name a path to narrow it: pilot git diff <path>.");
    }

    private async Task<CommandResult> DiffAsync(CommandRequest command, string cwd, string plane, string[] words, CancellationToken cancellationToken)
    {
        var stat = words.Contains("--stat");
        var (paths, outside) = Paths(cwd, plane, words.Where(w => w != "--stat"));
        if (outside is not null)
        {
            return state.Complete(command, $"{outside} is outside the plane ({plane}): pilot git diff names paths of this plane only");
        }
        List<string> args = ["diff", "--no-color", .. stat ? new[] { "--stat" } : [], "HEAD", .. paths.Count > 0 ? new[] { "--" } : [], .. paths];
        var diff = await Git(plane, cancellationToken, [.. args]);
        if (!diff.Ok)
        {
            return Failed(command, "diff", diff);
        }
        return Said(command, diff.Output.Length == 0 ? "no changes against HEAD\n" : diff.Output,
            stat ? "Name paths: pilot git diff --stat <path>..." : "Name paths to narrow it: pilot git diff <path>..., or see the files first with pilot git diff --stat.");
    }

    private async Task<CommandResult> LogAsync(CommandRequest command, FlightRow flight, string plane, string[] words, CancellationToken cancellationToken)
    {
        if (words.Length > 1 || words.Length == 1 && !(int.TryParse(words[0], out var asked) && asked > 0))
        {
            return state.Complete(command, "pilot git log takes one optional number: how many commits to show");
        }
        if (words.Length == 1)
        {
            var some = await Git(plane, cancellationToken, "log", "--oneline", $"-{int.Parse(words[0])}", "HEAD");
            return some.Ok ? Said(command, some.Output, "Ask for fewer: pilot git log <n>.") : Failed(command, "log", some);
        }
        var baseRef = $"origin/{BaseOf(flight)}";
        var known = await Git(plane, cancellationToken, "rev-parse", "--verify", "--quiet", $"refs/remotes/{baseRef}");
        if (!known.Ok)
        {
            var recent = await Git(plane, cancellationToken, "log", "--oneline", $"-{DefaultLogCap}", "HEAD");
            return recent.Ok ? Said(command, $"({baseRef} is not known here: the last {DefaultLogCap} commits; pilot git fetch brings it)\n{recent.Output}") : Failed(command, "log", recent);
        }
        var past = await Git(plane, cancellationToken, "log", "--oneline", $"{baseRef}..HEAD");
        if (!past.Ok)
        {
            return Failed(command, "log", past);
        }
        return Said(command, past.Output.Length == 0 ? $"no commits past {baseRef}\n" : past.Output, "Ask for fewer: pilot git log <n>.");
    }

    /// <summary>Whether a file still holds the lines git writes around a conflict; a file that is gone is resolved by its deletion.</summary>
    private static bool HoldsMarkers(string file) =>
        File.Exists(file) && File.ReadLines(file).Any(l => l.StartsWith("<<<<<<< ", StringComparison.Ordinal) || l.StartsWith(">>>>>>> ", StringComparison.Ordinal));

    private async Task<CommandResult> CommitAsync(CommandRequest command, string cwd, string plane, string[] words, CancellationToken cancellationToken)
    {
        if (words.Length == 0 || words[0].Trim().Length == 0)
        {
            return state.Complete(command, "pilot git commit takes the message: pilot git commit \"<message>\" [<path>...]");
        }
        // The habit of `git commit -m "<msg>"` is taken as written; any other option is refused, never staged as a path named like it.
        if (words[0] is "-m" or "--message")
        {
            if (words.Length < 2 || words[1].Trim().Length == 0)
            {
                return state.Complete(command, "pilot git commit takes the message: pilot git commit \"<message>\" [<path>...]");
            }
            words = [.. words.Skip(1)];
        }
        else if (words[0].StartsWith('-'))
        {
            return state.Complete(command, $"pilot git commit has no option {words[0]}: the message is the first word, pilot git commit \"<message>\" [<path>...]");
        }
        var message = words[0];
        var (paths, outside) = Paths(cwd, plane, words.Skip(1));
        if (outside is not null)
        {
            return state.Complete(command, $"{outside} is outside the plane ({plane}): pilot git commit stages paths of this plane only");
        }
        // git add marks a conflicted file resolved as it is, markers and all: so a file of an unfinished merge that still holds them is refused before anything is staged.
        var unmerged = await Git(plane, cancellationToken, "diff", "--name-only", "--diff-filter=U");
        if (!unmerged.Ok)
        {
            return Failed(command, "diff", unmerged);
        }
        var conflicted = unmerged.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Trim()).Where(p => HoldsMarkers(Path.Combine(plane, p))).ToList();
        if (conflicted.Count > 0)
        {
            return state.Complete(command, $"the merge still has conflicts in {string.Join(", ", conflicted)}: resolve each, then pilot git commit again");
        }
        var add = paths.Count == 0 ? await Git(plane, cancellationToken, "add", "-A") : await Git(plane, cancellationToken, ["add", "--", .. paths]);
        if (!add.Ok)
        {
            return Failed(command, "add", add);
        }
        var status = await Git(plane, cancellationToken, "status", "--porcelain", "-uall");
        if (!status.Ok)
        {
            return Failed(command, "status", status);
        }
        var lines = status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // An unfinished merge is something to commit even when every file was resolved to ours and the index equals HEAD: git commit concludes it.
        var merging = (await Git(plane, cancellationToken, "rev-parse", "--verify", "--quiet", "MERGE_HEAD")).Ok;
        if (!merging && !lines.Any(l => l.Length > 1 && l[0] is not (' ' or '?')))
        {
            return Said(command, "nothing to commit\n");
        }
        var commit = await Git(plane, cancellationToken, "commit", "-m", message);
        if (!commit.Ok)
        {
            return Failed(command, "commit", commit);
        }
        var made = await Git(plane, cancellationToken, "log", "--format=%h %s", "-1", "HEAD");
        return Said(command, made.Ok ? $"committed {made.Output.Trim()}\n" : "committed\n");
    }

    private async Task<CommandResult> FetchAsync(CommandRequest command, string plane, CancellationToken cancellationToken)
    {
        var fetch = await Git(plane, cancellationToken, "fetch", "origin");
        return fetch.Ok ? Said(command, "fetched origin\n") : Failed(command, "fetch", fetch);
    }

    private async Task<CommandResult> MergeAsync(CommandRequest command, FlightRow flight, string plane, CancellationToken cancellationToken)
    {
        var fetch = await Git(plane, cancellationToken, "fetch", "origin");
        if (!fetch.Ok)
        {
            return Failed(command, "fetch", fetch);
        }
        var baseRef = $"origin/{BaseOf(flight)}";
        var merge = await Git(plane, cancellationToken, "merge", "--no-edit", "-m", RemoteNames.MergeTitle(baseRef, flight.Branch), baseRef);
        if (!merge.Ok)
        {
            var unmerged = await Git(plane, cancellationToken, "diff", "--name-only", "--diff-filter=U");
            var paths = unmerged.Ok ? unmerged.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
            return paths.Length > 0
                ? state.Complete(command, $"merging {baseRef} stopped on conflicts in {string.Join(", ", paths)}. The merge is left in place: resolve each file so both sides' work stays, then pilot git commit \"<message>\" to finish it.")
                : Failed(command, $"merge {baseRef}", merge);
        }
        var text = new StringBuilder(merge.Output.Trim().Length > 0 ? merge.Output.Trim() + "\n" : $"merged {baseRef}\n");
        if (File.Exists(Path.Combine(plane, ".gitmodules")))
        {
            var submodules = await Git(plane, cancellationToken, "submodule", "update", "--init", "--recursive");
            if (!submodules.Ok)
            {
                return Failed(command, "submodule update", submodules);
            }
            text.Append("submodules updated to the merged pins\n");
        }
        return Said(command, text.ToString());
    }

    private async Task<CommandResult> SyncAsync(CommandRequest command, FlightRow flight, string plane, CancellationToken cancellationToken)
    {
        var fetch = await Git(plane, cancellationToken, "fetch", "origin");
        if (!fetch.Ok)
        {
            return Failed(command, "fetch", fetch);
        }
        var tracking = $"origin/{flight.Branch}";
        var known = await Git(plane, cancellationToken, "rev-parse", "--verify", "--quiet", $"refs/remotes/{tracking}");
        if (!known.Ok)
        {
            return state.Complete(command, $"origin has no {flight.Branch} to sync to: nothing was pushed yet (the node pushes the branch when a leg finishes)");
        }
        var status = await Git(plane, cancellationToken, "status", "--porcelain", "-uall");
        if (!status.Ok)
        {
            return Failed(command, "status", status);
        }
        var changed = status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (changed.Length > 0)
        {
            return state.Complete(command, $"sync would lose work: the plane holds changes not committed ({Planes.Describe(changed)}). Commit them with pilot git commit, or put them aside; nothing was changed.");
        }
        var ahead = await Git(plane, cancellationToken, "log", "--format=%h %s", $"{tracking}..HEAD");
        if (!ahead.Ok)
        {
            return Failed(command, "log", ahead);
        }
        var commits = ahead.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (commits.Length > 0)
        {
            return state.Complete(command, $"sync would lose work: the plane holds {commits.Length} commit{(commits.Length == 1 ? "" : "s")} {tracking} lacks ({string.Join("; ", commits.Take(3))}{(commits.Length > 3 ? "; ..." : "")}). It only fast-forwards; nothing was changed.");
        }
        var forward = await Git(plane, cancellationToken, "merge", "--ff-only", tracking);
        return forward.Ok ? Said(command, forward.Output.Trim().Length > 0 ? forward.Output.Trim() + "\n" : $"fast-forwarded to {tracking}\n") : Failed(command, $"merge --ff-only {tracking}", forward);
    }
}
