using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The files of another node's designs, fetched with <c>design-files</c> (PIL1164) into a folder of the window's own (<c>gui-designs</c> beside <c>gui-settings.json</c>), by node,
/// design and version, so a design another node made opens with its document and prototype read from bytes that node sent and never from a path on this disk (a path another node
/// names is its own: DE1 and SE1 have the same user name, so DE1's folder for DSN-1 exists on SE1 and holds another design).
/// </summary>
/// <remarks>
/// A version never changes, so it is fetched once. The draft changes, so it is asked with the hash held. A fetch writes to a temp folder and moves it into place, so two windows can
/// race. Only paths <see cref="DesignPaths.IsVersionFile"/> allows are written. An entry not opened for <see cref="Keep"/> goes when <see cref="Sweep"/> runs at start.
/// </remarks>
internal sealed class DesignFileCache(string root, TimeProvider? time = null)
{
    /// <summary>How long an entry stays without being opened.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    private const string OpenedFile = "opened.txt";
    private const string DraftHashFile = "draft.sha256";
    private const string TempFolder = ".tmp";
    private static readonly TimeSpan TempKeep = TimeSpan.FromHours(1);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The cache's folder.</summary>
    public string Root => root;

    /// <summary>The folder of design <paramref name="id"/> of <paramref name="node"/>: where <see cref="DesignDetail.Folder"/> points for a page read from the cache.</summary>
    public string FolderOf(NodeMark node, string id) => Path.Combine(root, FolderName(node), Safe(id));

    private static string FolderName(NodeMark node)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(node.Key)))[..8];
        return $"{Safe(node.Name)}-{hash}";
    }

    // A name fit to be one folder: letters, digits, dot, dash and underscore only.
    private static string Safe(string name)
    {
        var chars = name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var safe = new string(chars).Trim('.');
        return safe.Length == 0 ? "_" : safe;
    }

    /// <summary>The detail the node sent with its folders replaced by the cache's, so nothing of the page is read from a path the node named.</summary>
    public DesignDetail Localise(NodeMark node, DesignDetail detail)
    {
        var folder = FolderOf(node, detail.Row.Id);
        return detail with
        {
            Folder = folder,
            DraftFolder = Path.Combine(folder, "draft"),
            CurrentFolder = detail.Row.Current is { } current ? Path.Combine(folder, DesignPaths.VersionsFolder, "v" + current.ToString(CultureInfo.InvariantCulture)) : null,
        };
    }

    /// <summary>Whether version <paramref name="version"/> is in the cache whole.</summary>
    public bool HasVersion(NodeMark node, string id, int version) => Directory.Exists(Path.Combine(FolderOf(node, id), DesignPaths.VersionsFolder, "v" + version.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// Makes sure version <paramref name="version"/> of design <paramref name="id"/> is in the cache: nothing is asked when it is there, else <paramref name="fetch"/> asks the node.
    /// Returns what went wrong, null when the version is in the cache.
    /// </summary>
    public async Task<string?> EnsureVersionAsync(NodeMark node, string id, int version, Func<string[], CancellationToken, Task<(DesignFileSet? Set, string? Error)>> fetch, CancellationToken cancellationToken)
    {
        var folder = FolderOf(node, id);
        Touch(folder);
        if (HasVersion(node, id, version))
        {
            return null;
        }
        var (set, error) = await fetch([version.ToString(CultureInfo.InvariantCulture)], cancellationToken).ConfigureAwait(false);
        if (set is null)
        {
            return error ?? "the node did not send the version's files";
        }
        var target = Path.Combine(folder, DesignPaths.VersionsFolder, "v" + version.ToString(CultureInfo.InvariantCulture));
        var temp = WriteTemp(set);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target) ?? folder);
            try
            {
                Directory.Move(temp, target);
            }
            catch (IOException) when (Directory.Exists(target))
            {
                // Another window moved the same version in first: a version never changes, so theirs stands.
                Delete(temp);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Delete(temp);
            return $"the version's files could not be kept: {ex.Message}";
        }
        return null;
    }

    /// <summary>
    /// Brings the draft of design <paramref name="id"/> up to date: asked with the hash held, kept when the node says unchanged, replaced when it sent files, and taken away when the
    /// node has none. <paramref name="fetch"/> gets the args after the design's target and answers the set or the node's refusal.
    /// </summary>
    public async Task SyncDraftAsync(NodeMark node, string id, Func<string[], CancellationToken, Task<(DesignFileSet? Set, string? Error)>> fetch, CancellationToken cancellationToken)
    {
        var folder = FolderOf(node, id);
        var draft = Path.Combine(folder, "draft");
        var hashFile = Path.Combine(folder, DraftHashFile);
        var held = Directory.Exists(draft) ? DesignPaths.ReadText(hashFile)?.Trim() : null;
        var (set, error) = await fetch(["draft", held ?? ""], cancellationToken).ConfigureAwait(false);
        if (set is null)
        {
            // Only the node's word that there is no draft takes the cached one away; any other refusal (a transient error) keeps what was last read until the next ask.
            if (error is { Length: > 0 } && !error.Contains("has no draft", StringComparison.Ordinal))
            {
                return;
            }
            // The node has no draft (or did not say): none is shown.
            Delete(draft);
            Delete(hashFile);
            return;
        }
        if (set.Unchanged && Directory.Exists(draft))
        {
            return;
        }
        var temp = WriteTemp(set);
        try
        {
            Directory.CreateDirectory(folder);
            Delete(draft);
            Directory.Move(temp, draft);
            File.WriteAllText(hashFile, set.Sha256);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Another window is replacing the draft too: whichever lands, the next ask corrects it.
            Delete(temp);
        }
    }

    // Writes the files the rule allows into a new folder under .tmp, to be moved into place whole.
    private string WriteTemp(DesignFileSet set)
    {
        var temp = Path.Combine(root, TempFolder, $"{_time.GetUtcNow().UtcTicks}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        var full = Path.GetFullPath(temp) + Path.DirectorySeparatorChar;
        foreach (var file in set.Files)
        {
            if (!DesignPaths.IsVersionFile(file.Path))
            {
                continue;
            }
            var path = Path.GetFullPath(Path.Combine(temp, file.Path.Replace('/', Path.DirectorySeparatorChar)));
            if (!path.StartsWith(full, StringComparison.Ordinal))
            {
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? temp);
            File.WriteAllBytes(path, file.Bytes);
        }
        return temp;
    }

    // Notes that the design was opened now: what the sweep counts the 30 days from.
    private void Touch(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, OpenedFile), _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A stamp that cannot be written only makes the entry look older.
        }
    }

    /// <summary>Removes the designs not opened for <see cref="Keep"/> and the temp folders an interrupted fetch left; run once at start.</summary>
    public void Sweep()
    {
        var now = _time.GetUtcNow();
        try
        {
            if (!Directory.Exists(root))
            {
                return;
            }
            var tempRoot = Path.Combine(root, TempFolder);
            foreach (var temp in Directory.Exists(tempRoot) ? Directory.EnumerateDirectories(tempRoot).ToArray() : [])
            {
                var ticks = Path.GetFileName(temp).Split('-')[0];
                if (!long.TryParse(ticks, NumberStyles.None, CultureInfo.InvariantCulture, out var made) || now - new DateTimeOffset(made, TimeSpan.Zero) > TempKeep)
                {
                    Delete(temp);
                }
            }
            foreach (var nodeFolder in Directory.EnumerateDirectories(root).Where(d => Path.GetFileName(d) != TempFolder))
            {
                foreach (var design in Directory.EnumerateDirectories(nodeFolder))
                {
                    if (!DateTimeOffset.TryParse(DesignPaths.ReadText(Path.Combine(design, OpenedFile)), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var opened) || now - opened > Keep)
                    {
                        Delete(design);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(nodeFolder).Any())
                {
                    Delete(nodeFolder);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A folder another window is using stays for the next start.
        }
    }

    private static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
            else if (File.Exists(folder))
            {
                File.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use by another window: left for the sweep.
        }
    }
}
