using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The repo's turn a flight keeps from its review's verdict until the worker of the fix has started (pilot #2134):
/// <see cref="ReviewRow.FixDue"/>, ended wherever the node stops bringing that fix by itself.
/// </summary>
public sealed partial class LegCommander
{
    // The flights whose verdict this process is still acting on: between the verdict kept and its round or notes leg sent. Kept in memory,
    // so a node restarted meanwhile holds none and its first sweep settles the mark.
    private readonly ConcurrentDictionary<string, byte> _fixComing = new(StringComparer.OrdinalIgnoreCase);

    private sealed class Coming(ConcurrentDictionary<string, byte> coming, string code) : IDisposable
    {
        public void Dispose() => coming.TryRemove(code, out _);
    }

    private Coming FixComing(string code)
    {
        _fixComing[code] = 0;
        return new Coming(_fixComing, code);
    }

    private void EndFixDue(string code) => EndFixDue(state, code);

    // The watch's way in: it raises the card for a validator that will not answer.
    internal static void EndFixDue(NodeState state, string code) =>
        state.UpdateFlight(code, f => f.Review is { FixDue: true } review ? f with { Review = review with { FixDue = null } } : null);

    // For a notes leg the node plans: only a review that still asks for something is marked.
    private void KeepFixDue(string code) =>
        state.UpdateFlight(code, f => f.Review is { FixDue: not true } review && (review.State == ReviewState.Changes || review.State == ReviewState.Passed && f.Holding is not null)
            ? f with { Review = review with { FixDue = true } }
            : null);

    // A start that failed brings no fix: a leg's sessions only, since a planner's or a reviewer's start is no step of one.
    private void EndFixDueOfStart(string key)
    {
        if (key.StartsWith(LegsKey(""), StringComparison.Ordinal))
        {
            EndFixDue(key[LegsKey("").Length..]);
        }
    }

    /// <summary>
    /// A mark nothing acts on (a node restarted between the verdict and the round) holds the repo for nobody: changes raise the card as
    /// for a lost round; a pass with notes and no notes leg is let go, and the hold's settling plans the leg and marks it again.
    /// </summary>
    private void SettleLostFixTurns()
    {
        foreach (var lost in state.Flights().Where(f => f is { State: FlightState.Flying, Review.FixDue: true }
            && !_fixComing.ContainsKey(f.Code) && PendingRound.Of(state.Legs(f.Code)) is null && !Starting(f.Code)).ToList())
        {
            if (lost.Review is { State: ReviewState.Changes } review && LastLegOf(lost.Code) is { State: LegState.Done })
            {
                if (ReviewLoopHeld(lost))
                {
                    RaiseReviewLoop(lost);
                }
                else
                {
                    RaiseReviewChanges(lost, review.Report ?? "");
                }
            }
            else if (!state.Legs(lost.Code).Any(l => l.State is LegState.Planned or LegState.Flying))
            {
                EndFixDue(lost.Code);
            }
        }
    }
}
