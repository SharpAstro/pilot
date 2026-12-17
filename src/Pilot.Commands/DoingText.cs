using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>How the CLI says a flight's doing line (pilot #1854): the whole line and when it was written, never cut.</summary>
internal static class DoingText
{
    /// <summary>The line and its time in <paramref name="zone"/> (local when null): <c>Writing the tests (written 14:05)</c>, with the day before the time when that was not the day of <paramref name="now"/> (the machine's clock when null).</summary>
    internal static string Said(FlightDoing doing, TimeZoneInfo? zone = null, DateTimeOffset? now = null) =>
        $"{doing.Text.ReplaceLineEndings(" ")} (written {LocalMoment.Of(doing.At, now ?? DateTimeOffset.UtcNow, zone)})";

    /// <summary>The line as <c>pilot status</c> prints it: <c>doing: Writing the tests (written 14:05)</c>.</summary>
    internal static string Line(FlightDoing doing, TimeZoneInfo? zone = null, DateTimeOffset? now = null) => $"doing: {Said(doing, zone, now)}";
}
