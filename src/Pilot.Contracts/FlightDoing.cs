namespace Pilot.Contracts;

/// <summary>
/// The one short line, written by Haiku, that says what a flight is doing now (pilot #1854). A flight has exactly one plane, so it is also
/// its plane's line. The node keeps it on <see cref="FlightRow.Doing"/>; a flight handed to another node starts with none.
/// </summary>
public sealed record FlightDoing
{
    /// <summary>The line: present tense, plain words, one line.</summary>
    public required string Text { get; init; }

    /// <summary>When it was written.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The model that wrote it (<c>haiku</c>).</summary>
    public required string Model { get; init; }

    /// <summary>The four token counts of the call added up.</summary>
    public required long Tokens { get; init; }

    /// <summary>The fingerprint of everything the line was made from, the transcript too; none holds a time.</summary>
    public required string Fingerprint { get; init; }

    /// <summary>The fingerprint of the flight's steps alone (place, leg, ticks, review, what is waited on), so a step can be told from mere talk.</summary>
    public string? StepsFingerprint { get; init; }
}
