using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Pilot.Node.Flights;

/// <summary>What a design's sync (PIL1171) asks of GitHub: a version written as one folder's commit (pilot#1782), a folder or an older design's branch read, labelled issues listed and made.</summary>
public sealed partial class GhCli
{
    public async Task<FolderCommit> CommitFolderAsync(string repoPath, string branch, bool continueBranch, string folder, string message, IReadOnlyDictionary<string, byte[]> files, CancellationToken cancellationToken)
    {
        var (repoExit, repoJson, repoError) = await RunAsync(["api", "repos/{owner}/{repo}"], repoPath, cancellationToken);
        var defaultBranch = repoExit == 0 ? ParseDefaultBranch(repoJson) : null;
        if (defaultBranch is not { Length: > 0 })
        {
            throw new FlightException($"gh could not ask GitHub for the repo's default branch: {(repoExit == 0 ? "it named none" : repoError.Trim())}");
        }
        // The branch's tip when it is there. The commit goes on from it only when asked (its PR is open); else it starts again from the default branch's tip, so a
        // branch whose PR merged or closed never carries that PR's commits into the next one.
        var tip = await TipAsync(repoPath, branch, cancellationToken);
        var parent = continueBranch && tip is not null
            ? tip
            : await TipAsync(repoPath, defaultBranch, cancellationToken) ?? throw new FlightException($"GitHub has no branch {defaultBranch}, which it names the default");
        var (treeExit, treeOutput, treeError) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/git/commits/{parent}", "--jq", ".tree.sha"], repoPath, cancellationToken);
        if (treeExit != 0 || treeOutput.Trim().Length == 0)
        {
            throw new FlightException($"gh could not read the tree of {parent}: {treeError.Trim()}");
        }
        var parentTree = treeOutput.Trim();

        var entries = new List<(string Path, string Sha)>();
        foreach (var (path, bytes) in files.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            var sha = await ApiShaAsync("git/blobs", repoPath, w => { w.WriteString("content", Convert.ToBase64String(bytes)); w.WriteString("encoding", "base64"); }, cancellationToken);
            entries.Add((path, sha));
        }
        // The folder's own tree, with no base: it holds exactly these files, so a file the folder had and the set lacks is gone.
        var folderTree = await ApiShaAsync("git/trees", repoPath, w =>
        {
            w.WriteStartArray("tree");
            foreach (var (path, sha) in entries)
            {
                w.WriteStartObject();
                w.WriteString("path", path);
                w.WriteString("mode", "100644");
                w.WriteString("type", "blob");
                w.WriteString("sha", sha);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }, cancellationToken);
        // The whole tree: the parent's, with the folder put in as that tree, so nothing outside the folder changes.
        var tree = await ApiShaAsync("git/trees", repoPath, w =>
        {
            w.WriteString("base_tree", parentTree);
            w.WriteStartArray("tree");
            w.WriteStartObject();
            w.WriteString("path", folder.TrimEnd('/'));
            w.WriteString("mode", "040000");
            w.WriteString("type", "tree");
            w.WriteString("sha", folderTree);
            w.WriteEndObject();
            w.WriteEndArray();
        }, cancellationToken);
        var commit = await ApiShaAsync("git/commits", repoPath, w =>
        {
            w.WriteString("message", message);
            w.WriteString("tree", tree);
            w.WriteStartArray("parents");
            w.WriteStringValue(parent);
            w.WriteEndArray();
        }, cancellationToken);
        if (tip is null)
        {
            await ApiShaAsync("git/refs", repoPath, w => { w.WriteString("ref", $"refs/heads/{branch}"); w.WriteString("sha", commit); }, cancellationToken);
        }
        else
        {
            // Moved back onto the default branch, the branch does not fast-forward: that move alone is forced.
            var (exit, output, error) = await RunBytesAsync(["api", "-X", "PATCH", $"repos/{{owner}}/{{repo}}/git/refs/heads/{branch}", "--input", "-"], repoPath,
                Json(w => { w.WriteString("sha", commit); w.WriteBoolean("force", parent != tip); }), cancellationToken);
            if (exit != 0)
            {
                throw new FlightException($"gh could not move {branch} to the new commit: {(error.Trim().Length > 0 ? error : Encoding.UTF8.GetString(output)).Trim()}");
            }
        }
        return new FolderCommit(commit, defaultBranch);
    }

    /// <summary>The sha <paramref name="branch"/> points at; null when the repo has no such branch.</summary>
    private async Task<string?> TipAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/git/ref/heads/{branch}", "--jq", ".object.sha"], repoPath, cancellationToken);
        var found = ParseFound(exit, error) ?? throw new FlightException($"gh could not ask GitHub for the branch {branch}: {error.Trim()}");
        return found ? output.Trim() : null;
    }

    public async Task<IReadOnlyDictionary<string, byte[]>?> BranchFilesAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/git/trees/{branch}?recursive=1", "--jq", ".tree[] | select(.type == \"blob\") | .path"], repoPath, cancellationToken);
        if (ParseFound(exit, error) is false)
        {
            return null;
        }
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the files of {branch}: {error.Trim()}");
        }
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var (readExit, bytes, readError) = await RunBytesAsync(
                ["api", "-H", "Accept: application/vnd.github.raw", $"repos/{{owner}}/{{repo}}/contents/{path}?ref={branch}"], repoPath, null, cancellationToken);
            files[path] = readExit == 0 ? bytes : throw new FlightException($"gh could not read {path} on {branch}: {readError.Trim()}");
        }
        return files;
    }

    public async Task<bool> FileAtAsync(string repoPath, string commit, string path, CancellationToken cancellationToken)
    {
        var (exit, _, error) = await RunAsync(FileAtArgs(commit, path), repoPath, cancellationToken);
        return FileAtAnswer(exit, error, commit, path);
    }

    /// <summary>
    /// Asks with <c>--silent</c> and no <c>--jq</c>: a folder answers with an array, which <c>--jq .path</c> exits 1 on, so a placed
    /// folder could never be found. <c>--silent</c> exits 0 for a file or a folder and 1 with (HTTP 404) for a missing path.
    /// </summary>
    internal static string[] FileAtArgs(string commit, string path) => ["api", $"repos/{{owner}}/{{repo}}/contents/{path}?ref={commit}", "--silent"];

    internal static bool FileAtAnswer(int exit, string error, string commit, string path) =>
        ParseFound(exit, error) ?? throw new FlightException($"gh could not ask GitHub for {path} at {commit}: {error.Trim()}");

    public async Task DeleteBranchAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var (exit, _, error) = await RunAsync(["api", "-X", "DELETE", $"repos/{{owner}}/{{repo}}/git/refs/heads/{branch}"], repoPath, cancellationToken);
        // A branch that is gone answers 422 'Reference does not exist' (or 404): the aim is met.
        if (exit != 0 && !error.Contains("(HTTP 404)", StringComparison.Ordinal) && !error.Contains("Reference does not exist", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"gh could not delete the branch {branch}: {error.Trim()}");
        }
    }

    // The line the listing starts with when GitHub cut it: no path can be this (a path has no spaces at its start and ends).
    internal const string TreeTruncated = "<the listing is truncated>";

    public async Task<IReadOnlyDictionary<string, byte[]>?> FolderFilesAtAsync(string repoPath, string commit, string folder, CancellationToken cancellationToken)
    {
        // The folder's own tree, found in its parent's listing, so the read lists that folder alone and never the whole repo: since pilot#1782 every version another
        // node mirrors is read here, and a whole repo's listing costs a large repo much and could pass GitHub's cut of 100,000 entries.
        // Limit: GitHub's contents listing of a directory stops at 1,000 entries and does not say so, so a parent with more than a thousand children (a repo with a thousand
        // design folders) can answer "no such folder" for one that exists.
        var trimmed = folder.Trim('/');
        var slash = trimmed.LastIndexOf('/');
        var (parent, name) = slash < 0 ? ("", trimmed) : (trimmed[..slash], trimmed[(slash + 1)..]);
        var (dirExit, dirOutput, dirError) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/contents/{parent}?ref={commit}", "--jq", $".[] | select(.name == \"{name}\" and .type == \"dir\") | .sha"], repoPath, cancellationToken);
        if (ParseFound(dirExit, dirError) is false)
        {
            return null;
        }
        if (dirExit != 0)
        {
            throw new FlightException($"gh could not list {(parent.Length > 0 ? parent : "the repo's top")} at {commit}: {dirError.Trim()}");
        }
        var tree = dirOutput.Trim();
        if (tree.Length == 0)
        {
            return null;
        }
        // The listing says first whether GitHub cut it: a cut listing could miss the folder's files, so it is an error, never a partial folder (#1219 R1.9).
        var (exit, output, error) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/git/trees/{tree}?recursive=1", "--jq", $"(if .truncated then \"{TreeTruncated}\" else empty end), (.tree[] | select(.type == \"blob\") | .path)"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the files of {trimmed} at {commit}: {error.Trim()}");
        }
        var paths = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (paths.FirstOrDefault() == TreeTruncated)
        {
            throw new FlightException($"GitHub cut the file listing of {trimmed} at {commit} (over its limit of entries), so its files cannot be read from it");
        }
        // The folder's tree lists its paths relative to the folder already.
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var (readExit, bytes, readError) = await RunBytesAsync(
                ["api", "-H", "Accept: application/vnd.github.raw", $"repos/{{owner}}/{{repo}}/contents/{trimmed}/{path}?ref={commit}"], repoPath, null, cancellationToken);
            files[path] = readExit == 0 ? bytes : throw new FlightException($"gh could not read {trimmed}/{path} at {commit}: {readError.Trim()}");
        }
        return files.Count > 0 ? files : null;
    }

    public Task<MilestoneIssue[]> LabelledIssuesAsync(string repoPath, string label, CancellationToken cancellationToken) =>
        ListLabelledAsync(repoPath, label, "open", cancellationToken);

    public Task<MilestoneIssue[]> AllLabelledIssuesAsync(string repoPath, string label, CancellationToken cancellationToken) =>
        ListLabelledAsync(repoPath, label, "all", cancellationToken);

    /// <summary>
    /// The most issues one labelled list reads. gh pages the list itself (100 a page) up to this limit. The open list answers the sync, which can live with a cut; every state's
    /// list answers the id mint (<c>Highest</c>, <c>HasRival</c>), which cannot: a list that fills the limit is refused rather than read short, since a cut list could mint an id a
    /// later issue holds (R1.4 of #1502's review).
    /// </summary>
    internal const int LabelledLimit = 200;

    /// <summary>The bound of every state's list, read by the mint: far past any repo's design issues, and refused when filled.</summary>
    internal const int AllLabelledLimit = 5000;

    private async Task<MilestoneIssue[]> ListLabelledAsync(string repoPath, string label, string state, CancellationToken cancellationToken)
    {
        var limit = state == "all" ? AllLabelledLimit : LabelledLimit;
        var (exit, output, error) = await RunAsync(["issue", "list", "--label", label, "--state", state, "--limit", limit.ToString(CultureInfo.InvariantCulture), "--json", IssueFields], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the {(state == "all" ? "" : state + " ")}issues labelled {label}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        MilestoneIssue[] issues = [.. doc.RootElement.EnumerateArray().Select(ParseIssue).OrderByDescending(i => i.Number)];
        if (state == "all" && issues.Length >= limit)
        {
            throw new FlightException($"the issues labelled {label} fill the list's bound of {limit.ToString(CultureInfo.InvariantCulture)}, so the list may be cut and is not read");
        }
        return issues;
    }

    public async Task<MilestoneIssue> CreateLabelledIssueAsync(string repoPath, string title, string body, string label, CancellationToken cancellationToken)
    {
        await EnsureLabelAsync(repoPath, label, cancellationToken);
        var (exit, output, error) = await RunAsync(["issue", "create", "--title", title, "--body", body, "--label", label], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not create the issue: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        var url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (!int.TryParse(url[(url.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            throw new FlightException($"gh created the issue but did not say which: {output.Trim()}");
        }
        return await IssueNowAsync(repoPath, number, cancellationToken)
            ?? new MilestoneIssue(number, title, body, true, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "", url, [label]);
    }
}
