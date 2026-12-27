using System.Security.Cryptography;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The files of the reboot folder that the node took in as a session's saved state, each with the hash of what it held then (<c>taken.sha256</c> beside them, a line per file). A later session is handed one of these and only as it was:
/// the node asked its session for it (<see cref="RebootPrep"/>), wrote it for one, or got it with a flight. What else stands in the folder was asked for by nobody, whatever its name says.
/// </summary>
internal static class RebootFiles
{
    private const string ListName = "taken.sha256";

    // One writer at a time: a flight that arrives and a session that ends may take a file in together.
    private static readonly Lock Gate = new();

    /// <summary>Takes <paramref name="file"/> in as it stands now, in the place of what was taken in under its name before. One that cannot be read is not taken in.</summary>
    public static void Take(string file)
    {
        lock (Gate)
        {
            try
            {
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
                Write(PathFolder.Of(file), taken => taken[Path.GetFileName(file)] = hash);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Its next session starts from its folder and its branch, as one with no saved state does.
            }
        }
    }

    /// <summary>Whether <paramref name="folder"/> has a list: not before the first file is taken in, or before a release that keeps one.</summary>
    public static bool HasList(string folder) => File.Exists(Path.Combine(folder, ListName));

    /// <summary>Gives <paramref name="folder"/> a list where it has none, with nothing in it.</summary>
    public static void Begin(string folder)
    {
        lock (Gate)
        {
            try
            {
                Write(folder, _ => { });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next start tries again.
            }
        }
    }

    /// <summary>Takes <paramref name="file"/> off the list: it was handed on, and a file of its name that comes later is another one.</summary>
    public static void Forget(string file)
    {
        lock (Gate)
        {
            try
            {
                Write(PathFolder.Of(file), taken => taken.Remove(Path.GetFileName(file)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It is gone from the folder, which is what counts.
            }
        }
    }

    // Nothing is written where the list cannot be read: what stands in it would be lost.
    private static void Write(string folder, Action<Dictionary<string, string>> change)
    {
        var taken = List(folder);
        change(taken);
        var temp = Path.Combine(folder, ListName + ".tmp");
        File.WriteAllLines(temp, taken.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => $"{t.Value} {t.Key}"));
        AtomicFile.Replace(temp, Path.Combine(folder, ListName));
    }

    /// <summary>Whether <paramref name="file"/> was taken in, whatever it holds now.</summary>
    public static bool IsTaken(string file) => HashOf(file) is not null;

    /// <summary>What <paramref name="file"/> holds, when it was taken in and holds the same as then; null otherwise.</summary>
    public static string? Text(string file)
    {
        try
        {
            if (HashOf(file) is not { } hash)
            {
                return null;
            }
            // What is read is what is compared.
            var bytes = File.ReadAllBytes(file);
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), hash, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            using var reader = new StreamReader(new MemoryStream(bytes));
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? HashOf(string file)
    {
        lock (Gate)
        {
            try
            {
                return List(PathFolder.Of(file)).GetValueOrDefault(Path.GetFileName(file));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    private static Dictionary<string, string> List(string folder)
    {
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in HasList(folder) ? File.ReadAllLines(Path.Combine(folder, ListName)) : [])
        {
            if (line.IndexOf(' ', StringComparison.Ordinal) is > 0 and var end)
            {
                taken[line[(end + 1)..]] = line[..end];
            }
        }
        return taken;
    }
}
