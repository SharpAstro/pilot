using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// The limit on the pairing codes this machine shows when it asks, by <see cref="LanPairingLimit"/>'s rule and numbers: a few, then one a minute. Each
/// <c>pilot connect</c> is a process of its own, so a limit kept in memory would start over with each, and the library's cannot be told what an earlier one took:
/// the times of the codes shown are kept in <c>pairing-codes.txt</c> beside the grants, one a line as unix milliseconds, and counted here. The node, which is
/// asked, keeps a limit of its own.
/// </summary>
internal static class PairingCodes
{
    /// <summary>The file, in the data folder <paramref name="grants"/> is in.</summary>
    internal static string FileBeside(string grants) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(grants)) ?? "", "pairing-codes.txt");

    /// <summary>
    /// Takes one code, and writes its time to <paramref name="file"/>; false when as many have been shown as may be for now. Each code puts the moment when all
    /// are back off by a <see cref="LanPairingLimit.Pause"/>, from now at the earliest; one that would put it more than <see cref="LanPairingLimit.InARow"/> of
    /// them away is refused. Times too old to count are dropped, as are those later than now: after a clock was set back they would block until it had caught up.
    /// </summary>
    internal static bool TryTake(string file, TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        var oldest = now - LanPairingLimit.Pause * (LanPairingLimit.InARow + 1);
        var times = Times(file).Where(at => at > oldest && at <= now).Order().ToList();
        var allBack = DateTimeOffset.MinValue;
        foreach (var at in times)
        {
            allBack = Later(allBack, at) + LanPairingLimit.Pause;
        }
        if (Later(allBack, now) + LanPairingLimit.Pause - now > LanPairingLimit.Pause * LanPairingLimit.InARow)
        {
            return false;
        }
        times.Add(now);
        Write(file, times);
        return true;
    }

    private static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static void Write(string file, List<DateTimeOffset> times)
    {
        try
        {
            if (Path.GetDirectoryName(file) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }
            var temp = file + "." + Environment.ProcessId + ".tmp";
            File.WriteAllLines(temp, times.Select(at => at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)));
            AtomicFile.Replace(temp, file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A time that cannot be written is one code not counted; the data folder that refuses it keeps no pairing either.
        }
    }

    private static List<DateTimeOffset> Times(string file)
    {
        try
        {
            return
            [
                .. File.ReadAllLines(file)
                    .Select(line => long.TryParse(line, CultureInfo.InvariantCulture, out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null)
                    .OfType<DateTimeOffset>(),
            ];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return [];
        }
    }
}
