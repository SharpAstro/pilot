using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A leg that failed while its flight waited on a <c>--package</c> follow-up (pilot #1718): once the follow-up's flight has landed the flight is
/// released, but the failed leg stayed failed until a hand go-around. The sweep records the landing on the follow-up row, and when every
/// <c>--package</c> follow-up that has a flight is landed and nothing else holds the flight, goes each leg that failed at or after the earliest
/// follow-up's record around, once (the row's <see cref="CrossRepoFollowUp.Resumed"/> marks that the sweep looked).
/// </summary>
public sealed partial class LegWatch
{
    /// <summary>The kind of the Handled card that says why the node sent a failed leg round again after a follow-up landed.</summary>
    public const string FollowUpResumedKind = "leg-follow-up-landed";

    /// <summary>How long after a follow-up's flight landed its own follow-ups may still be being made and passed on; the flight that waited on it is not sent round meanwhile.</summary>
    private static readonly TimeSpan ChainGrace = TimeSpan.FromMinutes(5);

    private async Task LookAtFollowUpResumesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var flight in state.Flights().Where(f => f.State != FlightState.Landed && f.RepoFollowUps.Any(u => u.Package && u.Flight is not null)).ToList())
        {
            var made = flight.RepoFollowUps.Where(u => u.Package && u.Flight is not null).ToList();
            foreach (var followUp in made.Where(u => u.Landed is null && LegCommander.FollowUpLanded(state, u)))
            {
                SetFollowUp(flight.Code, followUp, x => x with { Landed = now });
            }
            var row = state.Flights().First(f => f.Code == flight.Code);
            made = [.. row.RepoFollowUps.Where(u => u.Package && u.Flight is not null)];
            if (row.State != FlightState.Flying || row.OnHold is not null || made.Any(u => u.Landed is null) || made.All(u => u.Resumed is not null))
            {
                continue;
            }
            // A landed follow-up whose own follow-ups are not yet made, or made and not yet passed on to this flight, is not the whole chain: wait for it.
            // The peer path makes them and chains after the release, with the lock let go between the two, so a follow-up with its flight recorded
            // and no chained row here yet is as unfinished as one with no flight.
            if (made.Any(u => ChainPending(row, u, now)))
            {
                continue;
            }
            // Read before the rows are marked: the same predicate the leg view uses (FollowUpWait), so it says only what the sweep does.
            var wasWaiting = state.Legs(row.Code).Where(l => FollowUpWait.Waiting(row, l)).Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
            // Marked first: a second look, or a release racing this one, finds it done. The mark says the sweep looked, whether or not a leg was
            // waiting: a leg failing later is not sent round for this landing. The leg view reads a restart from the leg's own go-around.
            foreach (var followUp in made.Where(u => u.Resumed is null))
            {
                SetFollowUp(row.Code, followUp, x => x with { Resumed = now });
            }
            var codes = string.Join(", ", made.Select(u => u.Flight));
            var issues = string.Join(", ", made.Select(u => $"{u.Repo}#{u.Issue.ToString(CultureInfo.InvariantCulture)}"));
            // A leg with a go-around stored (accepted while the flight was held) is sent by the sweep: a second round beside it is none of this one's.
            foreach (var leg in state.Legs(row.Code).Where(l => wasWaiting.Contains(l.Name) && l.PendingRound is null).ToList())
            {
                var target = Verbs.LegTarget(row.Code, leg.Name);
                var landedNames = string.Join(", ", made.Select(u => $"{u.Flight} landed"));
                var why = $"{landedNames} ({issues}), the follow-up this leg waited on: it goes round with a fresh worker and the pin bumped";
                // As FollowUpWait.NodeWho, which the leg view reads to tell this restart from a person's.
                var sent = await run(new CommandRequest { Verb = Verbs.GoAround, Target = target, Args = [why], Who = FollowUpWait.NodeWho }, cancellationToken).ToEndAsync(cancellationToken);
                if (!sent.Ok)
                {
                    await Error.WriteLineAsync($"leg watch: {target} was not sent round after {codes} landed: {sent.Error}");
                    continue;
                }
                state.CloseCardsAbout(target, $"{codes} landed", "leg-failed");
                state.RaiseCard(CardBin.Handled, FollowUpResumedKind, target, $"{row.Code}/{leg.Name} goes round again: {codes} landed", why);
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="followUp"/>'s flight landed within <see cref="ChainGrace"/> with a follow-up of its own not yet passed on to
    /// <paramref name="waiter"/>: one with no flight and no failed try, or one with a flight that <paramref name="waiter"/> has no row for and is not
    /// connected to. The chain (FlightCommander.ChainFollowUpsAsync) skips the waiter itself and a cycle on purpose; the grace bounds those.
    /// </summary>
    private bool ChainPending(FlightRow waiter, CrossRepoFollowUp followUp, DateTimeOffset now) =>
        state.Flights().FirstOrDefault(f => f.Code == followUp.Flight) is { State: FlightState.Landed, LandedAt: { } landedAt } landed
        && now - landedAt < ChainGrace
        && landed.RepoFollowUps.Any(y => y.Flight is { Length: > 0 } code ? !PassedOn(waiter, y, code) : y is { Problem: null, NoFlight: null });

    /// <summary>Whether <paramref name="waiter"/> already waits on the flight <paramref name="code"/> made for <paramref name="followUp"/>: a row for its issue or its flight, or a connection.</summary>
    private static bool PassedOn(FlightRow waiter, CrossRepoFollowUp followUp, string code) =>
        string.Equals(code, waiter.Code, StringComparison.Ordinal)
        || waiter.RepoFollowUps.Any(u => (string.Equals(u.Repo, followUp.Repo, StringComparison.OrdinalIgnoreCase) && u.Issue == followUp.Issue)
            || string.Equals(u.Flight, code, StringComparison.Ordinal))
        || waiter.Connections.Contains(code, StringComparer.Ordinal)
        || waiter.PeerConnections.Any(c => string.Equals(c.Code, code, StringComparison.Ordinal));

    private void SetFollowUp(string code, CrossRepoFollowUp followUp, Func<CrossRepoFollowUp, CrossRepoFollowUp> change) =>
        state.UpdateFlight(code, f => f with
        {
            RepoFollowUps = [.. f.RepoFollowUps.Select(x => string.Equals(x.Repo, followUp.Repo, StringComparison.OrdinalIgnoreCase) && x.Issue == followUp.Issue ? change(x) : x)],
        });
}
