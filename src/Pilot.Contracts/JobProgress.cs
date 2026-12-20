using System.Globalization;

namespace Pilot.Contracts;

/// <summary>
/// How far a running job is (#262): one reading per job, filled by the node's readers (the job's own report lines, the test results of #263, a dotnet
/// build's projects) and shown through <see cref="JobRow.ProgressSoFar"/> by every page and the CLI. A percent reads as <see cref="Done"/> of 100 with the
/// unit <see cref="PercentUnit"/>.
/// </summary>
public sealed record JobProgress
{
    /// <summary>The reader that took it from the job's own <c>pilot: progress</c> and <c>pilot: state</c> lines.</summary>
    public const string SourceJob = "job";

    /// <summary>The reader that counts test results (#263).</summary>
    public const string SourceTests = "tests";

    /// <summary>The reader that counts the projects a dotnet build says it built.</summary>
    public const string SourceBuild = "build";

    /// <summary>The unit of a percent reading (<c>pilot: progress 57%</c>).</summary>
    public const string PercentUnit = "%";

    /// <summary>How much is done, in <see cref="Unit"/>s.</summary>
    public double Done { get; init; }

    /// <summary>How much there is, when known.</summary>
    public double? Total { get; init; }

    /// <summary>One word naming what is counted (<c>frames</c>, <c>tests</c>, <c>projects</c>); null when none was given.</summary>
    public string? Unit { get; init; }

    /// <summary>What the job says it is doing (<c>stacking M42</c>); null when it said nothing.</summary>
    public string? State { get; init; }

    /// <summary>The reader the reading came from: <see cref="SourceJob"/>, <see cref="SourceTests"/> or <see cref="SourceBuild"/>.</summary>
    public string? Source { get; init; }

    /// <summary>When <see cref="Done"/> or <see cref="State"/> last changed.</summary>
    public DateTimeOffset? MovedAt { get; init; }

    /// <summary>
    /// The reading in a few words: <c>412/512 frames · stacking M42</c>, <c>57%</c>, <c>3 epochs</c>; a count past its total reads as the count alone;
    /// null when there is nothing to say.
    /// </summary>
    public string? Words()
    {
        string? numbers;
        if (Unit == PercentUnit)
        {
            numbers = Format(Done) + "%";
        }
        else if (Done == 0 && Total is null && Unit is null)
        {
            numbers = null;
        }
        else
        {
            var unit = Unit is { Length: > 0 } u ? " " + u : "";
            numbers = Total is { } total && Done <= total ? $"{Format(Done)}/{Format(total)}{unit}" : $"{Format(Done)}{unit}";
        }
        return (numbers, State) switch
        {
            (null, null or "") => null,
            (null, var state) => state,
            (var n, null or "") => n,
            (var n, var state) => $"{n} · {state}",
        };
    }

    private static string Format(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
