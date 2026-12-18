using System.Globalization;

namespace Pilot.Node;

/// <summary>
/// One job limit (<see cref="NodeSettings.MaxJobsKey"/> or <see cref="NodeSettings.JobsPerRepoKey"/>, PIL986): a count, and whether the
/// count is a fixed number or the ceiling of auto, which starts jobs by what the machine has free. The text form is a number, <c>auto</c>
/// (the setting's default ceiling) or <c>auto:&lt;n&gt;</c>, so one parse and one spelling serve both settings, the command line and the page.
/// </summary>
public readonly record struct JobLimit(int Count, bool IsAuto = false)
{
    /// <summary>The ceiling of a bare <c>max-jobs auto</c>: 8 jobs, as many as an 8-core machine can hold at a margin without every job starving the others.</summary>
    public const int MaxJobsAutoCeiling = 8;

    /// <summary>The ceiling of a bare <c>jobs-per-repo auto</c>: 3 of one repo, the most of one repo that share a machine at a margin. It is no guard for the build output: two jobs building one checkout never run together under auto, the runner holds the second (see <c>JobRunner.HeavyHold</c>), whatever this says.</summary>
    public const int JobsPerRepoAutoCeiling = 3;

    /// <summary>The word that makes a limit auto.</summary>
    public const string AutoWord = "auto";

    /// <summary>A fixed number converts as itself, so a count reads as a limit where one is wanted.</summary>
    public static implicit operator JobLimit(int count) => new(count);

    /// <summary>
    /// <paramref name="text"/> as a limit: a number in <paramref name="min"/> to <paramref name="max"/>, <c>auto</c> (ceiling
    /// <paramref name="autoCeiling"/>) or <c>auto:&lt;n&gt;</c> with n from 1 to <paramref name="max"/>; null when it is none of them.
    /// </summary>
    public static JobLimit? Parse(string? text, int min, int max, int autoCeiling)
    {
        var value = text?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        if (value == AutoWord)
        {
            return new JobLimit(Math.Min(autoCeiling, max), true);
        }
        if (value.StartsWith(AutoWord + ":", StringComparison.Ordinal))
        {
            return int.TryParse(value.AsSpan(AutoWord.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var ceiling) && ceiling >= 1 && ceiling <= max
                ? new JobLimit(ceiling, true)
                : null;
        }
        return int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= min && count <= max
            ? new JobLimit(count)
            : null;
    }

    /// <summary>The text form: the number, <c>auto</c> when the ceiling is <paramref name="autoCeiling"/>, else <c>auto:&lt;n&gt;</c>.</summary>
    public string Text(int autoCeiling) =>
        !IsAuto ? Count.ToString(CultureInfo.InvariantCulture)
        : Count == autoCeiling ? AutoWord
        : $"{AutoWord}:{Count.ToString(CultureInfo.InvariantCulture)}";
}
