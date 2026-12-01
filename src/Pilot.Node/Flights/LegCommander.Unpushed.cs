using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The plane's commits not pushed (#1570): a rerun of a PR's checks or a go-around of its leg is for the head on GitHub, so a fix
/// still only in the plane would be run against, or sent round over, a head that does not hold it.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The card kind of a flight whose plane holds commits not on origin's copy of its branch, raised instead of a rerun or a round.</summary>
    public const string UnpushedHeadKind = "unpushed-head";

    // The plane head a card was raised for, by flight: one card per head, not one per sweep that meets it again.
    private readonly ConcurrentDictionary<string, string> _unpushedRaised = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Null when the plane's HEAD is on origin's copy of the flight's branch (or the branch was never pushed, or the plane cannot be read), so a
    /// rerun or a round may go. Otherwise the words that refuse it ("the plane has N commits not pushed"), with one card of kind
    /// <see cref="UnpushedHeadKind"/> per plane head that names the commits and offers the push (open the PR again). It fetches the
    /// branch: call it with the lock let go (<c>OffLockAsync</c> in a verb, never under the lock).
    /// </summary>
    public async Task<string?> UnpushedHeadAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        var subject = Verbs.FlightTarget(flight.Code);
        if (!Directory.Exists(flight.Worktree))
        {
            return null;
        }
        await git.RunAsync(["fetch", "--quiet", "origin", $"+refs/heads/{flight.Branch}:refs/remotes/origin/{flight.Branch}"], flight.Worktree, cancellationToken);
        var unpushed = await planes.UnpushedAsync(flight.Worktree, flight.Branch, cancellationToken);
        if (unpushed is null)
        {
            return null;
        }
        if (unpushed.Count == 0)
        {
            _unpushedRaised.TryRemove(flight.Code, out _);
            state.CloseCardsAbout(subject, "pushed", UnpushedHeadKind);
            return null;
        }
        var count = $"{unpushed.Count} commit{(unpushed.Count == 1 ? "" : "s")}";
        var words = $"{flight.Code}: the plane has {count} not pushed";
        var head = unpushed[0];
        if (!_unpushedRaised.TryGetValue(flight.Code, out var raised) || raised != head)
        {
            _unpushedRaised[flight.Code] = head;
            state.RaiseCard(CardBin.ForYou, UnpushedHeadKind, subject, words,
                $"{string.Join("; ", unpushed.Take(5))}{(unpushed.Count > 5 ? "; ..." : "")}. The checks of its PR are not run again, and its leg is not sent round by the node, while the fix is not on origin/{flight.Branch}: they would run on a head that lacks it. Push the branch, then the node goes on.",
                [new CardChoice { Label = "Push the branch", Verb = Verbs.OpenPr, Target = subject }],
                summary: $"{flight.Code}'s plane holds {count} that origin/{flight.Branch} lacks, so the node reruns nothing and sends no round until they are pushed.");
        }
        return words;
    }
}
