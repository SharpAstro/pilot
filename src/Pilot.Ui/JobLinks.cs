using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>Which job a card is about, as the Background tasks page names it: what a card's title opens.</summary>
internal static class JobLinks
{
    /// <summary>
    /// The id of the job <paramref name="card"/> is about (its subject <c>job/&lt;id&gt;</c>), or null for a card about anything else. Read from
    /// the subject, never from the card's kind or link, so a card an older node raised has it too.
    /// </summary>
    public static string? Of(CardRow card) =>
        card.Subject.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) && card.Subject.Length > Verbs.JobTargetPrefix.Length
            ? card.Subject[Verbs.JobTargetPrefix.Length..]
            : null;
}
