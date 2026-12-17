using System.Globalization;
using System.Text.Json.Serialization;

namespace Pilot.Contracts;

/// <summary>
/// A reboot being made ready (<c>pilot node reboot request</c>, #916), as a row a client shows live: where it stands, who is saved, what is
/// still running, which flights moved and which stay. Carried by <see cref="NodeRow.Reboot"/> and <see cref="NodeInfo.RebootRequest"/>; null with no
/// request, and an older node or client reads it as none. The line the CLI prints (<see cref="Headline"/>) is made from this row, so the
/// window and the CLI cannot disagree about it.
/// </summary>
public sealed record RebootRow
{
    /// <summary>The phase: <see cref="Preparing"/>, <see cref="Ready"/> or <see cref="Rebooted"/>.</summary>
    public string? Phase { get; init; }

    public const string Preparing = "preparing";
    public const string Ready = "ready";
    public const string Rebooted = "rebooted";

    /// <summary>When the request was made.</summary>
    public DateTimeOffset? At { get; init; }

    /// <summary>Who asked.</summary>
    public string? By { get; init; }

    /// <summary>Why, as the person said; null when none was given.</summary>
    public string? Why { get; init; }

    /// <summary>How many sessions were told to save.</summary>
    public int? Told { get; init; }

    /// <summary>How many of them are saved.</summary>
    public int? Saved { get; init; }

    /// <summary>Jobs still running here.</summary>
    public int? JobsRunning { get; init; }

    /// <summary>Jobs stopped for the reboot and queued again.</summary>
    public int? JobsStopped { get; init; }

    /// <summary>Flights in the air still to settle (neither moved nor known to stay).</summary>
    public int? FlightsPending { get; init; }

    /// <summary>The flights moved, by the node they went to.</summary>
    public RebootMovedRow[]? Moved { get; init => field = value ?? []; } = [];

    /// <summary>The flights that stay here and why.</summary>
    public RebootStayRow[]? Stays { get; init => field = value ?? []; } = [];

    /// <summary>Each session with its outcome and its file.</summary>
    public RebootSessionRow[]? Sessions { get; init => field = value ?? []; } = [];

    /// <summary>Whether <see cref="Phase"/> is <see cref="Preparing"/> (a missing phase reads as preparing).</summary>
    public bool IsPreparing => Phase is null or Preparing;

    /// <summary>When it was asked, as the line says it: the local time, or "earlier" when the row does not say.</summary>
    [JsonIgnore]
    public string AskedAt => At is { } when ? When(when) : "earlier";

    /// <summary>The counts of the line alone, without the phase and the CLI's command: what the band says under its phase.</summary>
    [JsonIgnore]
    public string Counts
    {
        get
        {
            var saved = Saved ?? 0;
            var told = Told ?? 0;
            var moved = Moved ?? [];
            var stays = Stays ?? [];
            var movedWords = moved.Select(m => $"{m.Count} moved to {m.To}").ToList();
            if (Phase == Rebooted)
            {
                return $"{saved} of {told} sessions were saved";
            }
            if (Phase == Ready)
            {
                var stopped = JobsStopped ?? 0;
                return moved.Length == 0 && stays.Length == 0 && stopped == 0
                    ? $"{saved} {(saved == 1 ? "session" : "sessions")} saved, 0 running"
                    : $"{string.Concat(movedWords.Select(m => m + ", "))}{saved} saved here, {(stays.Length > 0 ? $"{stays.Length} {(stays.Length == 1 ? "stays" : "stay")}, " : "")}"
                        + $"{(stopped > 0 ? $"{stopped} {(stopped == 1 ? "job" : "jobs")} stopped and queued again, " : "")}0 running";
            }
            var pending = FlightsPending ?? 0;
            var running = JobsRunning ?? 0;
            var extras = (pending > 0 ? $", {pending} {(pending == 1 ? "flight" : "flights")} to settle" : "") + (running > 0 ? $", {running} running" : "");
            return $"{saved} of {told} saved{(movedWords.Count > 0 ? ", " + string.Join(", ", movedWords) : "")}{extras}";
        }
    }

    /// <summary>The one line of where it stands, from the row alone (also the CLI's first status line).</summary>
    public string Headline => Phase switch
    {
        Rebooted => $"Rebooted: the machine booted after the request ({AskedAt}); {Counts}. pilot node reboot done resumes them",
        Ready => $"Ready to reboot: {Counts}",
        _ => $"Preparing to reboot (asked {AskedAt}): {Counts}",
    };

    private static string When(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>Whether two rows say the same, member by member (arrays by their content), so a quiet request puts nothing on the stream.</summary>
    public static bool Same(RebootRow? held, RebootRow? next) =>
        held is null || next is null
            ? held is null && next is null
            : held.Phase == next.Phase && held.At == next.At && held.By == next.By && held.Why == next.Why && held.Told == next.Told && held.Saved == next.Saved
              && held.JobsRunning == next.JobsRunning && held.JobsStopped == next.JobsStopped && held.FlightsPending == next.FlightsPending
              && (held.Moved ?? []).SequenceEqual(next.Moved ?? []) && (held.Stays ?? []).SequenceEqual(next.Stays ?? [])
              && (held.Sessions ?? []).SequenceEqual(next.Sessions ?? []);
}

/// <summary>Flights moved to one node.</summary>
public sealed record RebootMovedRow
{
    public string? To { get; init; }

    public int Count { get; init; }
}

/// <summary>A flight that stays here, with the reason; <see cref="Unknown"/> when it is not known whether the other node took it.</summary>
public sealed record RebootStayRow
{
    public string? Flight { get; init; }

    public string? Why { get; init; }

    public bool? Unknown { get; init; }
}

/// <summary>One session a request waits on: its name, flight, outcome (null while it is open), the file it writes and what was left in its folder.</summary>
public sealed record RebootSessionRow
{
    public string? Name { get; init; }

    public string? Flight { get; init; }

    public string? Outcome { get; init; }

    public string? File { get; init; }

    public string? Work { get; init; }
}
