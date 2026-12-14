using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Designs;

/// <summary>What a design's issue body holds between the <see cref="DesignSyncText.Begin"/> and <see cref="DesignSyncText.End"/> markers (PIL1171), and how it is read back.</summary>
public sealed record DesignIssueMeta(string Node, string Design, int Version, string? Why, string? Title, string[]? Ideas = null, string? Commit = null, string? Folder = null, string? RepoId = null);

/// <summary>
/// Where the links of a design's block point (PIL1208): a ref of the repo and the folder the design's files sit under at that ref. A published version's files are under
/// <c>docs/designs/&lt;n&gt;/</c> at its own commit (pilot#1782), a built one's at the merge commit; a design published before pilot#1782 has them at the root of its orphan branch.
/// </summary>
public sealed record DesignLinkBase(string Ref, string Folder = "")
{
    /// <summary>The design's branch, files at its root.</summary>
    public static DesignLinkBase OfBranch(int issue) => new(DesignSyncText.Branch(issue));

    /// <summary>The merge commit <paramref name="sha"/>, files under <paramref name="folder"/>.</summary>
    public static DesignLinkBase OfCommit(string sha, string folder) => new(sha, folder);

    /// <summary>True for a commit's folder, false for the branch.</summary>
    public bool IsCommit => Folder.Length > 0;

    /// <summary>The path of <paramref name="file"/> (relative to the design's root) at this ref.</summary>
    public string PathOf(string file) => Folder.Length > 0 ? Folder.TrimEnd('/') + "/" + file : file;
}

/// <summary>
/// The design's document as the issue's body shows it: the title, objective and each cell, every frame as its render's raw link into the design's branch. The block
/// carries one hidden meta line (the node it was made on, the design's id, the version, its why), so a node that reads the issue knows what it holds and where from.
/// Everything of the body outside the markers is the people's, and is left as it was.
/// </summary>
public static partial class DesignIssueDocument
{
    [GeneratedRegex(@"<!-- pilot:design-meta (\{.*?\}) -->", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex MetaLine();

    /// <summary>The raw link of file <paramref name="path"/> of the design's branch, the way an issue body shows a picture.</summary>
    public static string RawLink(string repo, int issue, string path) => RawLink(repo, DesignLinkBase.OfBranch(issue), path);

    /// <summary>The raw link of <paramref name="path"/> (relative to the design's root) at <paramref name="at"/>: one function for the branch's links and a built version's.</summary>
    public static string RawLink(string repo, DesignLinkBase at, string path) =>
        $"https://github.com/{repo}/blob/{at.Ref}/{at.PathOf(path)}?raw=true";

    /// <summary>The block for version <paramref name="version"/>: markers included.</summary>
    /// <param name="renders">The paths of the version's renders (<c>renders/&lt;file&gt;.png</c>), from which each frame's picture is chosen.</param>
    /// <param name="at">Where the links point; the design's branch when null. A commit's folder is also written to the meta line, so another node knows where the built files are.</param>
    public static string Block(string designId, DesignDocument document, int version, string why, string node, string repo, int issue, IReadOnlyCollection<string> renders, IReadOnlyCollection<string>? ideas = null, DesignLinkBase? at = null, string? repoId = null)
    {
        at ??= DesignLinkBase.OfBranch(issue);
        var meta = new JsonObject
        {
            ["node"] = node,
            ["design"] = designId,
            ["version"] = version,
            ["why"] = why,
            ["title"] = document.Title,
        };
        if (ideas is { Count: > 0 })
        {
            meta["ideas"] = new JsonArray([.. ideas.Select(i => (JsonNode?)JsonValue.Create(i))]);
        }
        if (repoId is { Length: > 0 })
        {
            meta["id"] = repoId;
        }
        if (at.IsCommit)
        {
            meta["commit"] = at.Ref;
            meta["folder"] = at.Folder;
        }
        var text = new StringBuilder();
        text.Append(DesignSyncText.Begin).Append('\n');
        // The default encoder writes '<', '>' and '&' as \u escapes, so no '-->' of the why can close the comment.
        text.Append("<!-- pilot:design-meta ").Append(meta.ToJsonString()).Append(" -->\n");
        text.Append("# ").Append(document.Title).Append("\n\n");
        if (document.Objective is { Length: > 0 } objective)
        {
            text.Append(objective).Append("\n\n");
        }
        if (document.Notes.Length > 0)
        {
            text.Append(document.Notes).Append("\n\n");
        }
        var number = 0;
        foreach (var cell in document.Cells)
        {
            number++;
            text.Append("## ").Append(number.ToString(CultureInfo.InvariantCulture)).Append(". ").Append(cell.Heading).Append("\n\n");
            if (cell.Objective is { Length: > 0 } says)
            {
                text.Append(says).Append("\n\n");
            }
            foreach (var frame in cell.Frames)
            {
                var file = RenderOf(frame, renders);
                var label = (frame.Caption ?? frame.Id).Replace('\n', ' ').Replace("]", "", StringComparison.Ordinal).Replace("[", "", StringComparison.Ordinal);
                text.Append(file is null ? $"_{label} (no render)_" : $"![{label}]({RawLink(repo, at, file)})").Append("\n\n");
            }
            if (cell.Notes.Length > 0)
            {
                text.Append(cell.Notes).Append("\n\n");
            }
        }
        text.Append("---\n\n");
        text.Append(CultureInfo.InvariantCulture, $"Design {designId} v{version}, made on {node}: {why}\n");
        text.Append(DesignSyncText.End);
        return text.ToString();
    }

    private static string? RenderOf(DesignFrame frame, IReadOnlyCollection<string> renders)
    {
        var named = frame.Size is { Length: > 0 } size ? $"renders/{frame.Id}.{size}.png" : null;
        if (named is not null && renders.Contains(named, StringComparer.Ordinal))
        {
            return named;
        }
        var plain = $"renders/{frame.Id}.png";
        if (renders.Contains(plain, StringComparer.Ordinal))
        {
            return plain;
        }
        return renders.Order(StringComparer.Ordinal).FirstOrDefault(r => r.StartsWith($"renders/{frame.Id}.", StringComparison.Ordinal));
    }

    /// <summary>
    /// <paramref name="body"/> with <paramref name="block"/> between the markers: the block replaces what was between them, or follows the body when it has none. The body
    /// outside the markers is returned exactly as it was.
    /// </summary>
    public static string Splice(string? body, string block)
    {
        body ??= "";
        var from = body.IndexOf(DesignSyncText.Begin, StringComparison.Ordinal);
        var to = from < 0 ? -1 : body.IndexOf(DesignSyncText.End, from, StringComparison.Ordinal);
        if (from >= 0 && to >= 0)
        {
            return body[..from] + block + body[(to + DesignSyncText.End.Length)..];
        }
        return body.Trim().Length == 0 ? block : body.TrimEnd() + "\n\n" + block;
    }

    /// <summary>
    /// The block of a design's claim on its repo-relative id (#1502): the meta line alone, version 0 (nothing is published yet), naming the id, this node and the design's local key,
    /// and one line for people. The first published version replaces it between the same markers.
    /// </summary>
    public static string ClaimBlock(string designId, string repoId, string node, string? title)
    {
        var meta = new JsonObject { ["node"] = node, ["design"] = designId, ["version"] = 0, ["id"] = repoId };
        if (title is { Length: > 0 })
        {
            meta["title"] = title;
        }
        return DesignSyncText.Begin + "\n<!-- pilot:design-meta " + meta.ToJsonString() + " -->\n"
            + string.Create(CultureInfo.InvariantCulture, $"Design {repoId}, made on {node} ({designId}): nothing is published yet; the first version is written here.\n")
            + DesignSyncText.End;
    }

    /// <summary>
    /// <paramref name="body"/> holding <paramref name="repoId"/> in the meta line of its block: the id of a block that has one is replaced and the rest of the body is exactly as it was; a body with no
    /// readable block gets <see cref="ClaimBlock"/> (a linked issue whose design is not published yet, or a person's own text).
    /// </summary>
    public static string WithRepoId(string? body, string repoId, string designId, string node, string? title)
    {
        body ??= "";
        var from = body.IndexOf(DesignSyncText.Begin, StringComparison.Ordinal);
        var to = from < 0 ? -1 : body.IndexOf(DesignSyncText.End, from, StringComparison.Ordinal);
        if (from >= 0 && to >= 0 && MetaLine().Match(body, from, to - from) is { Success: true } match && JsonNode.Parse(match.Groups[1].Value) is JsonObject meta)
        {
            meta["id"] = repoId;
            return body[..match.Index] + "<!-- pilot:design-meta " + meta.ToJsonString() + " -->" + body[(match.Index + match.Length)..];
        }
        return Splice(body, ClaimBlock(designId, repoId, node, title));
    }

    /// <summary>
    /// The title of an issue of a design once it holds <paramref name="repoId"/>: <c>Design: x</c> and <c>Design TIA-DSN3: x</c> become <c>Design &lt;id&gt;: x</c>; a title a person wrote is kept.
    /// <paramref name="designTitle"/> is the design's own, used when the issue is made.
    /// </summary>
    public static string TitleWith(string? current, string repoId, string? designTitle)
    {
        if (current is null)
        {
            return designTitle is { Length: > 0 } ? $"Design {repoId}: {designTitle}" : $"Design {repoId}";
        }
        var written = TitleId().Match(current);
        return written.Success ? $"Design {repoId}{written.Groups["rest"].Value}" : current;
    }

    [GeneratedRegex(@"^Design(?: " + DesignIdText.Pattern + @")?(?<rest>:.*)?\z", RegexOptions.CultureInvariant | RegexOptions.Singleline)]
    private static partial Regex TitleId();

    /// <summary>
    /// <paramref name="body"/> with the ideas of its block replaced by <paramref name="ideas"/> (<c>owner/repo#n</c> each): the meta line and the <c>Ideas:</c> footer line change, the rest of
    /// the body is exactly as it was. A body with no readable block is returned as it was.
    /// </summary>
    public static string WithIdeas(string body, IReadOnlyCollection<string> ideas)
    {
        var from = body.IndexOf(DesignSyncText.Begin, StringComparison.Ordinal);
        var to = from < 0 ? -1 : body.IndexOf(DesignSyncText.End, from, StringComparison.Ordinal);
        if (from < 0 || to < 0 || MetaLine().Match(body, from, to - from) is not { Success: true } match)
        {
            return body;
        }
        var meta = JsonNode.Parse(match.Groups[1].Value) as JsonObject;
        if (meta is null)
        {
            return body;
        }
        meta.Remove("ideas");
        if (ideas.Count > 0)
        {
            meta["ideas"] = new JsonArray([.. ideas.Select(i => (JsonNode?)JsonValue.Create(i))]);
        }
        var block = body[from..to];
        block = block[..(match.Index - from)] + "<!-- pilot:design-meta " + meta.ToJsonString() + " -->" + block[(match.Index - from + match.Length)..];
        block = Regex.Replace(block, @"^Ideas: .*\n", "", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        if (ideas.Count > 0)
        {
            block += "Ideas: " + string.Join(", ", ideas) + "\n";
        }
        return body[..from] + block + body[to..];
    }

    /// <summary>What the block of <paramref name="body"/> says it holds; null when the body has no block, or one this node cannot read.</summary>
    public static DesignIssueMeta? Meta(string? body)
    {
        if (body is null)
        {
            return null;
        }
        var from = body.IndexOf(DesignSyncText.Begin, StringComparison.Ordinal);
        var to = from < 0 ? -1 : body.IndexOf(DesignSyncText.End, from, StringComparison.Ordinal);
        if (from < 0 || to < 0 || MetaLine().Match(body, from, to - from) is not { Success: true } match)
        {
            return null;
        }
        try
        {
            if (JsonNode.Parse(match.Groups[1].Value) is JsonObject o
                && o["node"]?.GetValue<string>() is { Length: > 0 } node
                && o["version"]?.GetValue<int>() is >= 0 and var version)
            {
                return new DesignIssueMeta(node, o["design"]?.GetValue<string>() ?? "", version, o["why"]?.GetValue<string>(), o["title"]?.GetValue<string>(),
                    o["ideas"] is JsonArray list ? [.. list.Select(n => n?.GetValue<string>()).OfType<string>()] : null,
                    o["commit"]?.GetValue<string>() is { Length: > 0 } commit ? commit : null, o["folder"]?.GetValue<string>() is { Length: > 0 } folder ? folder : null,
                    o["id"]?.GetValue<string>() is { Length: > 0 } repoId ? repoId : null);
            }
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
        }
        return null;
    }
}
