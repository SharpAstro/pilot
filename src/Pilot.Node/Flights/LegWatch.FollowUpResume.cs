using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A leg that failed while its flight waited on a <c>--package</c> follow-up (pilot #1718): once the follow-up's flight has landed the flight is
/// released, but the failed leg stayed failed until a hand go-around. The sweep records the landing on the follow-up row, and when every
/// <c>--package</c> follow-up that has a flight is landed and nothing else holds the flight, goes each leg that failed at or after the earliest
/// follow-up's record around, once (the row's <see cref="CrossRepoFollowUp.Resumed"/> marks it).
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
            // A landed follow-up whose own follow-ups are not yet made or tried is not the whole chain: wait for it (the peer path chains after the release).
            if (made.Any(u => state.Flights().FirstOrDefault(f => f.Code == u.Flight) is { State: FlightState.Landed, LandedAt: { } landedAt } x
                && now - landedAt < ChainGrace && x.RepoFollowUps.Any(y => y.Flight is null && y.Problem is null)))
            {
                continue;
            }
            // Read before the rows are marked: the same predicate the leg view uses (FollowUpWait), so it says only what the sweep does.
            var wasWaiting = state.Legs(row.Code).Where(l => FollowUpWait.Waiting(row, l)).Select(l => l.Name).ToHashSet(StringComparer.Ordinal);
            // Marked first: a second look, or a release racing this one, finds it done.
            foreach (var followUp in made.Where(u => u.Resumed is null))
            {
                SetFollowUp(row.Code, followUp, x => x with { Resumed = now });
            }
            var codes = string.Join(", ", made.Select(u => u.Flight));
            var issues = string.Join(", ", made.Select(u => $"{u.Repo}#{u.Issue.ToString(CultureInfo.InvariantCulture)}"));
            foreach (var leg in state.Legs(row.Code).Where(l => wasWaiting.Contains(l.Name)).ToList())
            {
                var target = Verbs.LegTarget(row.Code, leg.Name);
                var landedNames = string.Join(", ", made.Select(u => $"{u.Flight} landed"));
                var why = $"{landedNames} ({issues}), the follow-up this leg waited on: it goes round with a fresh worker and the pin bumped";
                var sent = await run(new CommandRequest { Verb = Verbs.GoAround, Target = target, Args = [why], Who = Who }, cancellationToken).ToEndAsync(cancellationToken);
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

    private void SetFollowUp(string code, CrossRepoFollowUp followUp, Func<CrossRepoFollowUp, CrossRepoFollowUp> change) =>
        state.UpdateFlight(code, f => f with
        {
            RepoFollowUps = [.. f.RepoFollowUps.Select(x => string.Equals(x.Repo, followUp.Repo, StringComparison.OrdinalIgnoreCase) && x.Issue == followUp.Issue ? change(x) : x)],
        });
}
