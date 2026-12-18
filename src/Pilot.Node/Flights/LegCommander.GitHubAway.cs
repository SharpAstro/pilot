using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A flight's next step that waits for GitHub to be reachable (#1934): a network drop is neither a refusal nor a rate limit, so the step is asked
/// again by every sweep, counts no miss and rings nothing, and the flight's line says it waits. One card for the node says when an outage goes on.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The kind of card that says GitHub has been unreachable for long (about the node, once an outage).</summary>
    public const string GitHubUnreachableKind = "github-unreachable";

    /// <summary>What a flight's line says while its next step waits for GitHub (<see cref="FlightRow.GitHubAwaySince"/>).</summary>
    public const string GitHubAwayWords = FlightPlaces.GitHubAwayWords;

    /// <summary>
    /// A step that came back <see cref="RefusalWays.Unreachable"/>: stamps when the wait began (once), writes its words beside the pause's, and
    /// returns true so the caller returns with no miss and no latch (the next sweep asks again). False when the step has been unreachable for
    /// <see cref="GitHubReach.LongOutage"/> while GitHub answered other calls since: that is the step's own trouble, so it is counted as a miss like any refusal.
    /// </summary>
    private bool WaitsForGitHub(FlightRow current, string? legName, bool review, bool hold = true)
    {
        var at = time.GetUtcNow();
        var since = current.GitHubAwaySince ?? at;
        if (current.GitHubAwaySince is null)
        {
            Record(current.Code, f => f.GitHubAwaySince is null ? f with { GitHubAwaySince = since } : f);
        }
        if (at - since >= GitHubReach.LongOutage && GitHubReach.AnsweredAt is { } answered && answered > since)
        {
            return false;
        }
        if (hold)
        {
            HoldReplacesWait(current.Code, legName, GitHubAwayWords, review);
        }
        return true;
    }

    /// <summary>The step answered anything else, or the flight is due nothing or another step: the wait for GitHub ends.</summary>
    private void ClearGitHubAway(string code)
    {
        ClearCiWait(code);
        if (state.Flights().FirstOrDefault(f => f.Code == code) is { GitHubAwaySince: not null })
        {
            Record(code, f => f with { GitHubAwaySince = null });
        }
    }

    /// <summary>
    /// At each sweep: once GitHub has been unreachable for <see cref="GitHubReach.LongOutage"/>, one For-you card about the node says since when, how
    /// many flights wait and that they go on by themselves. Raised once an outage; closed once GitHub has answered after it was raised.
    /// </summary>
    private void SweepGitHubOutageCard()
    {
        var target = Verbs.NodeTarget;
        if (state.CardsOf(GitHubUnreachableKind, target).FirstOrDefault(c => c.State == CardState.Open) is { } open)
        {
            // Closed only on an answer later than the card: a restarted node that has seen no call yet (AnsweredAt null) closes nothing.
            if (GitHubReach.AnsweredAt is { } answered && answered > open.At)
            {
                state.CloseCard(open.Id, "GitHub answers again", LegWatch.Who);
            }
            return;
        }
        if (GitHubReach.DownSince is not { } down || time.GetUtcNow() - down < GitHubReach.LongOutage)
        {
            return;
        }
        var waiting = state.Flights().Count(f => f.GitHubAwaySince is not null);
        // Raised only while a flight waits: a single failed call on a quiet node, with no later gh call, has nobody to tell.
        if (waiting == 0)
        {
            return;
        }
        var when = down.UtcDateTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        state.RaiseCard(CardBin.ForYou, GitHubUnreachableKind, target, $"GitHub cannot be reached since {when}Z",
            $"GitHub unreachable since {down:O}; {waiting} flight(s) wait for it",
            [new CardChoice { Label = "Mark it read", Verb = Verbs.Dismiss, Target = "" }],
            cause: $"{GitHubUnreachableKind} {down:O}",
            summary: $"The node has not reached GitHub since {when}Z, and {waiting} flight(s) wait for it. They go on by themselves once GitHub answers, and this card closes then. Check the network and githubstatus.com.");
    }
}
