using System.Globalization;

namespace Pilot.Contracts;

/// <summary>
/// A moment in the reader's own time: the clock alone when it is the same local day as <c>now</c>, with the day before it on another
/// (<c>09:14</c>, <c>Mon 23 Nov 09:14</c>). The one formatter for a time said in a card, a held line or a page.
/// </summary>
public static class LocalMoment
{
    /// <summary><paramref name="at"/> in local time, against <paramref name="now"/> (the moment it is said at, never read from a clock here); in <paramref name="zone"/> when one is named.</summary>
    public static string Of(DateTimeOffset at, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        var local = TimeZoneInfo.ConvertTime(at, zone ?? TimeZoneInfo.Local);
        return local.Date == TimeZoneInfo.ConvertTime(now, zone ?? TimeZoneInfo.Local).Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("ddd d MMM HH:mm", CultureInfo.InvariantCulture);
    }
}
