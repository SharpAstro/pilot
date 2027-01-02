using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A re-review at a head an earlier round read (pilot #2072): each point keeps its blocking or not-blocking call there, so two reviews of one head
/// do not disagree on whether a point blocks. A second read of a design question keeps its own rules.
/// </summary>
public sealed partial class PrReviews
{
    /// <summary>The points of the rounds that read <paramref name="review"/>'s head; none for a second read of a design question.</summary>
    private static IReadOnlyList<ReviewPoints.Point> PointsAtHead(PrReviewRow review)
    {
        if (review.DesignReads == 2)
        {
            return [];
        }
        var rounds = review.Rounds ?? [];
        var here = rounds.Where(r => string.Equals(r.Head, review.Head, StringComparison.OrdinalIgnoreCase)).Select(r => r.Round).ToHashSet();
        return [.. ReviewPoints.Number(rounds).Where(p => here.Contains(p.Round))];
    }

    /// <summary>
    /// Why a verdict at an unchanged head may not be taken, or null: a blocking finding on the path and line of a point an earlier round of this head
    /// called not blocking. <see cref="ReviewPoints.MustBlockMarker"/> at the finding is the one way past.
    /// </summary>
    private static string? NotBlockingKept(PrRef pr, PrReviewRow review, string verdict, string report, IReadOnlyList<PrFinding> findings)
    {
        var points = PointsAtHead(review);
        if (points.Count == 0)
        {
            return null;
        }
        var filed = findings.Where(f => verdict == "changes" && !ReviewPoints.SaysNotBlocking(f.Body))
            .Concat(ReviewFindings.Read(report).Blocking.Select(b => PrFinding.Parse(b.TrimStart('-', '*', ' '))).OfType<PrFinding>())
            // A design question is the owner's to answer, not a call on whether something blocks: neither side of it is held to one.
            .Where(f => !ReviewPoints.IsMustBlock(f.Body) && !IsDesign(f));
        var at = points.Where(p => !ReviewPoints.IsDesignQuestion(p)).Select(p => (Point: p, Finding: PrFinding.Parse(p.Text))).ToArray();
        foreach (var finding in filed)
        {
            var same = at.Where(p => p.Finding is { } e && e.Line == finding.Line && string.Equals(e.Path, finding.Path, StringComparison.Ordinal)).ToArray();
            if (same.Length > 0 && same.All(p => !p.Point.Blocking))
            {
                var id = same[^1].Point.Id;
                return $"{pr}'s head {CommitRefs.Short(review.Head)} has not moved since {id} called {finding.Path}:{finding.Line} not blocking, and a point keeps its call at a head. "
                    + $"Answer {id} in the table and do not file it again as blocking; if it is a defect that must block, start it with `{ReviewPoints.MustBlockMarker}`.";
            }
        }
        return null;
    }
}
