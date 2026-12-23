using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// The limit on the pairing codes this machine shows when it asks, by <see cref="LanPairingLimit"/>'s rule and numbers: a few, then one a minute. Each
/// <c>pilot connect</c> is a process of its own, so a limit kept in memory would start over with each, and the library's cannot be told what an earlier one took:
/// what it keeps, the one time when all codes are back, is kept in <c>pairing-codes.txt</c> beside the grants, as unix milliseconds. The node, which is
/// asked, keeps a limit of its own.
/// </summary>
internal static class PairingCodes
{
    /// <summary>The file, in the data folder <paramref name="grants"/> is in.</summary>
    internal static string FileBeside(string grants) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(grants)) ?? "", "pairing-codes.txt");

    /// <summary>
    /// Takes one code, and writes to <paramref name="file"/> when all are back; false when as many have been shown as may be for now. Each code puts that moment
    /// off by a <see cref="LanPairingLimit.Pause"/>, from now at the earliest; one that would put it more than <see cref="LanPairingLimit.InARow"/> of them away is
    /// refused. A moment already further ahead than that is from a clock since set back, and counts for nothing: it would block until the clock had caught up.
    /// </summary>
    internal static bool TryTake(string file, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var furthest = now + LanPairingLimit.Pause * LanPairingLimit.InARow;
        var kept = AllBack(file);
        var allBack = (kept > now && kept <= furthest ? kept : now) + LanPairingLimit.Pause;
        if (allBack > furthest)
        {
            return false;
        }
        Write(file, allBack);
        return true;
    }

    private static void Write(string file, DateTimeOffset allBack)
    {
        try
        {
            if (Path.GetDirectoryName(file) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }
            var temp = file + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, allBack.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));
            AtomicFile.Replace(temp, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A time that cannot be written is one code not counted; the data folder that refuses it keeps no pairing either.
        }
    }

    // No file, or one that cannot be read, is all codes back.
    private static DateTimeOffset AllBack(string file)
    {
        try
        {
            return long.TryParse(File.ReadAllText(file).Trim(), CultureInfo.InvariantCulture, out var ms)
                ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                : DateTimeOffset.MinValue;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return DateTimeOffset.MinValue;
        }
    }
}
