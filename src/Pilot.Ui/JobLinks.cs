using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>Which job a card is about, as the Background tasks page names it: what a card's title opens.</summary>
internal static partial class JobLinks
{
    /// <summary>
    /// The id of the job <paramref name="card"/> is about (its subject <c>job/&lt;id&gt;</c>), or null for a card about anything else. Read from
    /// the subject, never from the card's kind or link, so a card an older node raised has it too.
    /// </summary>
    public static string? Of(CardRow card) =>
        card.Subject.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) && card.Subject.Length > Verbs.JobTargetPrefix.Length
            ? card.Subject[Verbs.JobTargetPrefix.Length..]
            : null;

    // The kinds StraySweep in Pilot.Node raises (Kind, KilledKind, BusyKind), which this project does not reference.
    private static readonly string[] StrayKinds = ["stray-process", "stray-killed", "busy-process"];

    // "of job j7", as the title (Raise) and the summary of a busy one (RaiseBusy) write the owner.
    [GeneratedRegex(@"\bof job (j\d+)\b")]
    private static partial Regex OfJob();

    // The detail's form only, "Process 12 (dotnet) of job j7" (Describe): the command line that follows may hold any words.
    [GeneratedRegex(@"\) of job (j\d+)\b")]
    private static partial Regex OwnerOfProcess();

    /// <summary>
    /// The id of the job a stray card <paramref name="card"/> names as the process's owner, or null: a stray of a session, or any other card. Its
    /// subject is the process, not the job, so the job is named in its words and is not what the card is about. Read from the title, else the
    /// summary, else the detail, so a card an older node raised has it too.
    /// </summary>
    public static string? Named(CardRow card) =>
        !StrayKinds.Contains(card.Kind, StringComparer.Ordinal) ? null
            : First(OfJob(), card.Title) ?? First(OfJob(), card.Summary) ?? First(OwnerOfProcess(), card.Detail);

    private static string? First(Regex form, string? text) => text is not null && form.Match(text) is { Success: true } found ? found.Groups[1].Value : null;

    /// <summary>Whether <paramref name="word"/> of a card's text is the id <paramref name="job"/>, punctuation around it aside.</summary>
    public static bool Is(string word, string job) => word.AsSpan().TrimStart("(\"'`").TrimEnd(".,:;)\"'`").SequenceEqual(job);
}
