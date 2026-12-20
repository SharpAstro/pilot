namespace Pilot.Ui;

/// <summary>
/// What the render thread knows when a file link is clicked (PIL1860): the file, the node whose chat it was read in when that is not this window's own
/// (a file named there is on that machine, not this one), and the distinct repo checkouts of the window's own node's flights that a relative path is
/// looked for in.
/// </summary>
internal sealed record FileRequest(FileRef File, string? ForeignNode, IReadOnlyList<string> Checkouts);

/// <summary>
/// Opens a file link's file: finds it (an absolute path as written; a relative one in the checkouts, only when exactly one holds it), checks that it
/// is there on this machine, and starts an editor on it at the line through <see cref="EditorOpen"/>. Runs off the render thread (it reads the disk and
/// starts a process); the answer is the sentence to say in a toast, or null when the editor started.
/// </summary>
internal static class FileOpening
{
    /// <summary>The words over a toast about a file that did not open.</summary>
    public const string Title = "That file did not open";

    /// <summary>The words over a toast about a folder (a plane's) that did not open.</summary>
    public const string FolderTitle = "That folder did not open";

    /// <summary>The words over a toast about a web link (a PR's, from the same opener as a plane's folder) that did not open.</summary>
    public const string LinkTitle = "That link did not open";

    /// <summary>The words over a toast about <paramref name="location"/> that did not open: a link's for an http(s) URL, a folder's otherwise.</summary>
    public static string MissedTitle(string location) =>
        Uri.TryCreate(location, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) ? LinkTitle : FolderTitle;

    /// <summary>Opens the file on this machine, with its real disk and editor.</summary>
    public static string? Open(FileRequest request) => Open(request, File.Exists, EditorOpen.Choose, EditorOpen.Start);

    /// <summary>Opens the file with <paramref name="exists"/> answering for the disk, <paramref name="choose"/> for the editor's command and <paramref name="start"/> for starting it.</summary>
    public static string? Open(FileRequest request, Func<string, bool> exists, Func<string, int?, EditorChoice> choose, Func<EditorChoice, string?> start)
    {
        var file = request.File;
        if (request.ForeignNode is { } node)
        {
            return $"{file.Words} is on {node}'s machine, not this one. Open it from {node}'s own window.";
        }
        string path;
        if (file.IsAbsolute)
        {
            path = file.Path;
            if (!exists(path))
            {
                return $"{path} is not on this machine. It may be on another node, or no longer there.";
            }
        }
        else
        {
            if (file.Path.Split('/').Any(part => part is ".." or "." or ""))
            {
                return $"{file.Path} reaches outside a repo's checkout, so it is not opened.";
            }
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var tried = request.Checkouts.Select(c => c.TrimEnd('/', '\\')).Where(c => c.Length > 0).Distinct(comparer).ToList();
            var held = tried.Select(c => Join(c, file.Path)).OfType<string>().Where(exists).ToList();
            if (held.Count == 0 && tried.Any(c => Join(c, file.Path) is null))
            {
                return $"{file.Path} reaches outside a repo's checkout, so it is not opened.";
            }
            if (held.Count == 0)
            {
                return tried.Count == 0
                    ? $"{file.Path} is not in a checkout this window knows: it has no flight of this node to look in."
                    : $"{file.Path} is in none of this node's checkouts: {string.Join(", ", tried)}.";
            }
            if (held.Count > 1)
            {
                return $"{file.Path} is in more than one checkout, so it is not opened: {string.Join(", ", held)}. Say which one.";
            }
            path = held[0];
        }
        return start(choose(path, file.Line));
    }

    // A checkout's folder and a repo path as this machine writes a path; null when the full path is not under the checkout (a drive's own folder, a rooted part).
    private static string? Join(string checkout, string relative)
    {
        var root = Path.GetFullPath(checkout).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(checkout, relative.Replace('/', Path.DirectorySeparatorChar)));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return full.StartsWith(root, comparison) ? full : null;
    }
}
