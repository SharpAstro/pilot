using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A leg that failed on a bug in its dependency (PIL1552, defect 2): the flight recorded a <c>--package</c> follow-up for it, so the failed
/// leg's card offers to hold the flight for that follow-up's release instead of only sending a fresh worker round at the same bug. Pressing it
/// makes the follow-up's flight (when it has none), connects the failed flight to it as its consumer (the same path a record-time follow-up
/// takes), and puts the leg back to planned: the flight flies, and the leg starts again with a fresh worker and its pin bumped, once the package
/// is on nuget.org.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>How the report of a leg held for a --package follow-up starts; the follow-ups follow. The resumed worker's brief reads it (R1.2).</summary>
    public const string HeldForFollowUpLead = "held waits for ";

    /// <summary>The label of the leg-failed card's hold for the follow-up <paramref name="followUp"/>, as <c>Hold for SharpAstro/DIR.Lib#347</c>.</summary>
    internal static string HoldLabel(CrossRepoFollowUp followUp) => $"Hold for {followUp.Repo}#{followUp.Issue.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The follow-up of <paramref name="flight"/> its leg-failed card can hold for: one recorded with <c>--package</c> whose flight has not landed (none yet counts as not landed).</summary>
    internal static CrossRepoFollowUp? FollowUpToHoldFor(NodeState state, FlightRow flight) =>
        VerbPreconditions.PackageFollowUps(flight).FirstOrDefault(f => !FollowUpLanded(state, f));

    /// <summary>Whether the flight of a follow-up has landed or been archived (which is landed); a flight on a peer, or none, is not known to have.</summary>
    internal static bool FollowUpLanded(NodeState state, CrossRepoFollowUp followUp) =>
        followUp.Landed is not null || followUp.Flight is { } code
        && (state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { } row ? row.State == FlightState.Landed : state.ArchivedRow(code) is not null);

    /// <summary>The choices a leg-failed card of <paramref name="flight"/>'s <paramref name="leg"/> offers: the hold for a --package follow-up first when there is one, then a fresh worker.</summary>
    private static CardChoice[] FailedChoices(NodeState state, FlightRow flight, LegRow leg, string freshWhy)
    {
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        var fresh = new CardChoice { Label = Verbs.FreshWorker, Verb = Verbs.GoAround, Target = target, Args = [freshWhy] };
        return FollowUpToHoldFor(state, flight) is { } followUp
            ? [new CardChoice { Label = HoldLabel(followUp), Verb = Verbs.HoldForFollowUp, Target = target }, fresh]
            : [fresh];
    }

    /// <summary>A --package follow-up was recorded: the open leg-failed card of a leg of <paramref name="flight"/> is raised again with the hold added.</summary>
    internal static void OfferHoldOnOpenFailedCards(NodeState state, FlightRow flight)
    {
        foreach (var card in state.Cards(openOnly: true).Where(c => c.Kind == "leg-failed" && c.Subject.StartsWith(Verbs.FlightTargetPrefix + flight.Code + "/", StringComparison.Ordinal)).ToList())
        {
            if (card.Choices.Any(c => c.Verb == Verbs.HoldForFollowUp)
                || state.Legs(flight.Code).FirstOrDefault(l => Verbs.LegTarget(flight.Code, l.Name) == card.Subject) is not { State: LegState.Failed } leg
                || FollowUpToHoldFor(state, flight) is not { } followUp)
            {
                continue;
            }
            var hold = new CardChoice { Label = HoldLabel(followUp), Verb = Verbs.HoldForFollowUp, Target = card.Subject };
            state.UpdateCard(card.Id, card.Title, card.Detail, [hold, .. card.Choices], card.Link, summary: card.Summary);
        }
    }

    /// <summary>
    /// <c>hold-for-follow-up flight/&lt;code&gt;/&lt;leg&gt;</c>: see the class's remarks. The flights of follow-ups with none are made and the connections made with the
    /// lock let go (they ask git, GitHub and the peers); the leg is put back after, from what the row says then.
    /// </summary>
    private async Task<string?> HoldForFollowUpAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var (flight, leg) = LegOf(command.Target);
        if (VerbPreconditions.HoldForFollowUp(flight, leg) is { } refused)
        {
            throw new FlightException(refused.Why);
        }
        if (FollowUpToHoldFor(state, flight) is null)
        {
            throw new FlightException($"every --package follow-up of {flight.Code} has landed: its release is out or on its way, so a fresh worker is the way on");
        }
        await OffLockAsync(null, async () =>
        {
            await flights.EnsureFollowUpFlightsAsync(flight.Code, cancellationToken);
            return true;
        });
        flight = FlightOf(command.Target);
        var waits = VerbPreconditions.PackageFollowUps(flight).Where(f => !FollowUpLanded(state, f)).ToList();
        var made = waits.Where(f => f.Flight is not null).ToList();
        if (made.Count == 0)
        {
            var why = string.Join("; ", waits.Select(f => $"{f.Repo}#{f.Issue.ToString(CultureInfo.InvariantCulture)} ({f.Problem ?? "not tried"})"));
            throw new FlightException($"no flight could be made for the --package follow-up of {flight.Code}: {why}; the next sweep tries again");
        }
        foreach (var followUp in made)
        {
            if (followUp.Flight is not { } code)
            {
                continue;
            }
            var onPeer = followUp.Node is { Length: > 0 } node && !string.Equals(node, flights.Machine, StringComparison.OrdinalIgnoreCase);
            if (flight.Connections.Contains(code, StringComparer.OrdinalIgnoreCase) || flight.PeerConnections.Any(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            // A refusal (the other waits for this flight) throws before the leg is touched.
            await OffLockAsync(null, () => flights.ConnectToAsync(flight.Code, code, onPeer ? followUp.Node : null, cancellationToken));
            flight = FlightOf(command.Target);
        }

        leg = state.Legs(flight.Code).FirstOrDefault(l => l.Name == leg.Name) ?? leg;
        if (leg.State != LegState.Failed)
        {
            throw new FlightException($"{flight.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()} now: nothing to hold");
        }
        return PutLegHeldForFollowUps(command.Target, flight, leg, made);
    }

    /// <summary>
    /// The flight is Held and every --package follow-up of it that has not landed has a flight this flight is connected to (on this node or a
    /// peer): the node already holds it for their release, so a leg that failed on that bug needs no card. Makes no flight and no connection.
    /// </summary>
    internal static List<CrossRepoFollowUp>? HeldAlreadyFor(NodeState state, FlightRow flight)
    {
        if (flight.State != FlightState.Held)
        {
            return null;
        }
        var waits = VerbPreconditions.PackageFollowUps(flight).Where(f => !FollowUpLanded(state, f)).ToList();
        if (waits.Count == 0 || waits.Any(f => f.Flight is not { } code
            || !flight.Connections.Contains(code, StringComparer.OrdinalIgnoreCase)
            && !flight.PeerConnections.Any(c => string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase))))
        {
            return null;
        }
        return waits;
    }

    /// <summary>A failed finish on a flight already Held on its follow-ups: the leg is held here, from the flight and leg read again (the lock was let go in between).</summary>
    private bool HoldIfHeldAlready(FlightRow flight, LegRow leg, string report)
    {
        if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, flight.Code, StringComparison.OrdinalIgnoreCase)) is not { } now
            || HeldAlreadyFor(state, now) is not { } waits
            || state.Legs(flight.Code).FirstOrDefault(l => l.Name == leg.Name) is not { } current)
        {
            return false;
        }
        PutLegHeldForFollowUps(Verbs.LegTarget(flight.Code, leg.Name), now, current with { Report = report.Length > 0 ? report : "failed" }, waits);
        return true;
    }

    /// <summary>
    /// The shared tail of the hold: the leg goes back to planned with its report kept under the "held waits for ..." line, the leg-failed card is
    /// closed and one Handled leg-holding card is raised. <paramref name="leg"/> carries the report to keep.
    /// </summary>
    private string PutLegHeldForFollowUps(string legTarget, FlightRow flight, LegRow leg, List<CrossRepoFollowUp> made)
    {
        var names = string.Join(", ", made.Select(f => $"{f.Repo}#{f.Issue.ToString(CultureInfo.InvariantCulture)} (flight {f.Flight} on {f.Node ?? "this node"})"));
        // A flight on a peer is waited for through a PeerConnection, which sets no package wait and no pin: the line says whose release the next worker takes.
        var peerLines = made.Where(f => f.Node is { Length: > 0 } n && !string.Equals(n, flights.Machine, StringComparison.OrdinalIgnoreCase))
            .Select(f => $"{f.Repo}#{f.Issue.ToString(CultureInfo.InvariantCulture)} is flown on {f.Node}: the next worker takes its release (the pin) itself, as no package wait is set for it here").ToList();
        var say = $"waits for {names}";
        var target = Verbs.LegTarget(flight.Code, leg.Name);
        state.PutLeg(leg with
        {
            State = LegState.Planned, Hold = null, Wait = null, HeldFinish = null, Recheck = null, WorkerJob = null, TickerJob = null, FinishedAt = null,
            Report = string.Join("\n", new[] { $"{HeldForFollowUpLead}{names}" }.Concat(peerLines).Append(leg.Report).Where(s => !string.IsNullOrEmpty(s))),
        });
        EndFixDue(flight.Code);
        state.CloseCardsAbout(target, $"{flight.Code}/{leg.Name} holds for a follow-up", "leg-failed", NoGoKind, ValidatingKind);
        var settled = FlightOf(legTarget);
        var detail = $"{flight.Code} is {FlightPlaces.Lower(FlightPlaces.Of(settled, state.Legs()))} until {names} lands and its package is on nuget.org; the leg then starts again with a fresh worker and the pin bumped."
            + (peerLines.Count > 0 ? "\n" + string.Join("\n", peerLines) : "");
        state.RaiseCard(CardBin.Handled, HoldKind, target, $"{flight.Code}/{leg.Name} {say}", detail);
        return $"{flight.Code}/{leg.Name} {say}";
    }
}
