using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A fixer the node starts by itself is refused once the head moved past the review (pilot #2298): the new head is reviewed instead, with no card.
/// The sweep starts that review, never the verdict's own call, so the reviewer that gave the verdict has had its grace first.
/// </summary>
public sealed partial class PrReviews
{
    // By PR target: the reviews of a moved head still to start, and the last reason one did not, said once.
    private readonly ConcurrentDictionary<string, (PrRef Pr, string Said)> _movedHeadDue = new(StringComparer.Ordinal);

    private void ReviewMovedHeadLater(PrRef pr) => _movedHeadDue.TryAdd(Verbs.PrTarget(pr.Repo, pr.Number), (pr, ""));

    /// <summary>Starts the reviews of moved heads that are due; one that cannot go stays due for a later sweep.</summary>
    private async Task StartMovedHeadReviewsAsync(CancellationToken cancellationToken)
    {
        if (Gate.Reboot?.Stands == true)
        {
            return;
        }
        foreach (var (target, due) in _movedHeadDue.ToArray())
        {
            if (_graced.ContainsKey(target))
            {
                continue;
            }
            var pr = due.Pr;
            if (_queued.TryGetValue(target, out var queued) && !queued.Fix || FlightOwns(pr) || Of(pr) is not { State: not PrReviewState.Reviewing, Fixer: null } row)
            {
                _movedHeadDue.TryRemove(target, out _);
                continue;
            }
            try
            {
                var read = await github.PullRequestOfAsync(pr.Repo, pr.Number, cancellationToken);
                if (string.Equals(read.State, "OPEN", StringComparison.OrdinalIgnoreCase) && !read.Fork
                    && !(read.Labels ?? []).Contains(PilotMarks.SkipReview, StringComparer.OrdinalIgnoreCase)
                    && !string.Equals(read.Head, row.Head, StringComparison.OrdinalIgnoreCase))
                {
                    var made = await StartAsync(pr, cancellationToken);
                    await Error.WriteLineAsync($"pr reviews: {pr}'s head moved past its review, so the new head is reviewed and no fixer starts: {made}");
                }
                _movedHeadDue.TryRemove(target, out _);
            }
            catch (Exception ex) when (ex is PrNotOpenException or AnnouncedFlightException)
            {
                _movedHeadDue.TryRemove(target, out _);
            }
            catch (FlightException ex)
            {
                if (due.Said != ex.Message)
                {
                    _movedHeadDue[target] = (pr, ex.Message);
                    await Error.WriteLineAsync($"pr reviews: the review of {pr}'s new head did not start; a later sweep tries again: {ex.Message}");
                }
            }
        }
    }
}

/// <summary>A fixer not started because the PR's head is not the one its review read. The node reviews the new head instead; a person is refused with these words.</summary>
internal sealed class ReviewedHeadMovedException(string message) : FlightException(message);
