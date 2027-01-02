using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>
    /// A review's verdict in words, the one source the status, the authoring session and the recheck read (pilot #2072): <c>asks for changes</c>, or
    /// <c>approved</c> or <c>commented</c>, each at the head it read unless <paramref name="at"/> is false, and for a pass the not-blocking points still to make,
    /// with their keys. A pass stays a success status: <see cref="PilotMarks.Points"/> is what holds its merge.
    /// </summary>
    internal static string VerdictSaid(PrReviewRow review, bool at = true)
    {
        var head = at ? $" at {CommitRefs.Short(review.Head)}" : "";
        if (review.Verdict == "changes")
        {
            return $"asks for changes{head}";
        }
        var said = review.Verdict == "approve" ? "approved" : "commented";
        var points = ReviewFollowUp.ToMake(review);
        var made = points.Count == 0
            ? ""
            : $", with {Plural(points.Count, "not-blocking point")} to make ({string.Join(", ", points.Select(i => i.Key))})";
        return $"{said}{head}{made}";
    }
}
