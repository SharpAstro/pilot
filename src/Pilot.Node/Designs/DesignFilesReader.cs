using System.Globalization;
using System.Security.Cryptography;
using Pilot.Contracts;

namespace Pilot.Node.Designs;

/// <summary>
/// <c>design-files</c> (PIL1164): reads the files of a design's version or draft and hands them back as relative paths and bytes, so a window on another machine can play a
/// design it has no folder for. Only files <see cref="DesignPaths.IsVersionFile"/> allows are sent. Nothing is written; all of it is in memory.
/// </summary>
public static class DesignFilesReader
{
    /// <summary>
    /// The files of <paramref name="id"/>: version <paramref name="version"/>, the current one when null, or the draft (without renders, since the page reads only its document).
    /// With <paramref name="held"/> equal to the set's hash the answer is unchanged and carries no bytes.
    /// </summary>
    public static DesignFileSet Read(DesignStore store, string id, int? version, bool draft, string? held)
    {
        var detail = store.Detail(id);
        IReadOnlyDictionary<string, byte[]> all;
        int? number = null;
        if (draft)
        {
            if (!Directory.Exists(detail.DraftFolder))
            {
                throw new DesignException($"{detail.Row.Id} has no draft; pilot design draft {detail.Row.Id} makes one");
            }
            all = store.ReadDraft(detail.Row.Id);
        }
        else
        {
            number = version ?? detail.Row.Current ?? throw new DesignException($"{detail.Row.Id} has no published version; use draft for the draft's files");
            if (!detail.Versions.Any(v => v.Number == number))
            {
                throw new DesignException($"{detail.Row.Id} has no version {number}; it has {string.Join(", ", detail.Versions.Select(v => "v" + v.Number.ToString(CultureInfo.InvariantCulture)))}");
            }
            all = store.ReadVersion(detail.Row.Id, number.Value);
        }

        var allowed = all.Where(f => DesignPaths.IsVersionFile(f.Key) && (!draft || !f.Key.StartsWith(DesignPaths.RendersFolder + "/", StringComparison.Ordinal)))
            .OrderBy(f => f.Key, StringComparer.Ordinal).ToArray();
        var hash = HashOf(allowed);
        if (held is { Length: > 0 } && string.Equals(held, hash, StringComparison.OrdinalIgnoreCase))
        {
            return new DesignFileSet { Design = detail.Row.ShownId, Version = number, Sha256 = hash, Unchanged = true };
        }

        var sent = new List<DesignFileEntry>();
        var left = new List<string>();
        var renderBytes = 0L;
        var renderCount = 0;
        foreach (var (path, bytes) in allowed)
        {
            if (path.StartsWith(DesignPaths.RendersFolder + "/", StringComparison.Ordinal))
            {
                if (renderCount >= DesignFileCaps.RenderFiles || renderBytes + bytes.Length > DesignFileCaps.RenderBytes)
                {
                    left.Add(path);
                    continue;
                }
                renderCount++;
                renderBytes += bytes.Length;
            }
            sent.Add(new DesignFileEntry { Path = path, Bytes = bytes });
        }
        return new DesignFileSet { Design = detail.Row.ShownId, Version = number, Sha256 = hash, Files = [.. sent], NotSent = [.. left] };
    }

    /// <summary>The hex SHA-256 over the sorted paths and bytes: each file as its path, a zero byte, its length and its bytes.</summary>
    private static string HashOf(KeyValuePair<string, byte[]>[] sorted)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (path, bytes) in sorted)
        {
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(path));
            hash.AppendData([0]);
            hash.AppendData(BitConverter.GetBytes((long)bytes.Length));
            hash.AppendData(bytes);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
