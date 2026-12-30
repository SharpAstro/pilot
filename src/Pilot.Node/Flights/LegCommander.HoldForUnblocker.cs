using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A flight made to unblock a flying flight's leg, in the same repo or in another repo of this node (<c>flight create &lt;issue&gt; --unblocks &lt;code&gt;/&lt;leg&gt;</c>, #1721, #1768).
/// With one flight per repo a same-repo unblocker would queue behind the very flight it was made for, the two waiting on each other and the stuck worker carded every few minutes.
/// The hold is also for a fix in another repo, because the stuck worker is otherwise carded after every investigator and its flight keeps its repo while it waits. So the
/// holder's leg is held for it as <see cref="HoldForFollowUpAsync"/> holds a failed leg: the holder is connected to the unblocker (so it is Held and holds no
/// repo), the leg's worker ends and the leg goes back to planned with a held line, and once the unblocker lands the connection is released and the leg starts
/// again with a fresh worker told to merge origin/main first.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The Handled card raised when a leg is held for the flight made to unblock it.</summary>
    public const string UnblockerHoldKind = "leg-held-for-unblocker";

    /// <summary>
    /// The unblocker flight that <paramref name="flight"/> is held for (a planned leg whose report starts "held for unblocker CODE") while that flight has not
    /// landed, or null: a stuck leg waiting on it is left alone, so no investigator starts on it and no worker card is raised for its legs (#1721).
    /// </summary>
    public static string? UnblockerHeldFor(NodeState state, string flight)
    {
        const string lead = "held for unblocker ";
        foreach (var leg in state.Legs(flight).Where(l => l.State == LegState.Planned))
        {
            if (leg.Report is not { } report || !report.StartsWith(lead, StringComparison.Ordinal))
            {
                continue;
            }
            var rest = report[lead.Length..];
            var code = new string([.. rest.TakeWhile(char.IsLetterOrDigit)]);
            if (code.Length > 0 && state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is { } other && other.State != FlightState.Landed)
            {
                return other.Code;
            }
        }
        return null;
    }

    /// <summary>How the report of a leg held for an unblocker starts; the unblocker's code follows.</summary>
    public const string HeldForUnblockerLead = "held for unblocker ";

    /// <summary>Words of the held line when the unblocker is a flight of another repo than the leg's, so the resumed worker's brief does not tell it to merge origin/main (#1768).</summary>
    public const string OtherRepoMarker = ", not this plane's repo ";

    /// <summary>True when <paramref name="report"/> is the held line for exactly <paramref name="unblocker"/>, so PIL1 does not match a line held for PIL10.</summary>
    internal static bool HeldForLine(string? report, string unblocker)
    {
        var prefix = $"held for unblocker {unblocker}";
        return report is not null && report.StartsWith(prefix, StringComparison.Ordinal)
            && (report.Length == prefix.Length || !char.IsLetterOrDigit(report[prefix.Length]));
    }

    /// <summary>
    /// Why <paramref name="target"/> (<c>PIL9/parser</c>) cannot be held for a flight made to unblock it, or null when it can; the holder may be a flight of any
    /// repo on this node (#1768). Read before the unblocker is made, so a refusal changes nothing.
    /// </summary>
    internal static string? UnblockRefusal(NodeState state, string target, string? unblocker = null)
    {
        var parts = target.Split('/');
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
        {
            return $"{Verbs.UnblocksFlag} takes <flight>/<leg>, as in {Verbs.UnblocksFlag} PIL9/parser, not {target}";
        }
        if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, parts[0], StringComparison.OrdinalIgnoreCase)) is not { } holder)
        {
            return $"There is no flight {parts[0]} to unblock";
        }
        if (holder.State == FlightState.Landed)
        {
            return $"{holder.Code} has landed: there is nothing to unblock";
        }
        if (state.Legs(holder.Code).FirstOrDefault(l => l.Name == parts[1]) is not { } leg)
        {
            return $"{holder.Code} has no leg {parts[1]}";
        }
        if (leg.State is not (LegState.Flying or LegState.Failed))
        {
            return $"{holder.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}: only a flying or failed leg is held for an unblocker";
        }
        if (unblocker is not null && state.Flights().FirstOrDefault(f => string.Equals(f.Code, unblocker, StringComparison.OrdinalIgnoreCase)) is { } other
            && (other.Code == holder.Code || FlightCommander.WaitsFor(state, other, holder.Code)))
        {
            return $"{unblocker} already waits for {holder.Code}, so neither would leave: it cannot unblock {holder.Code}/{leg.Name}";
        }
        return null;
    }

    /// <summary>
    /// Holds the leg <paramref name="target"/> (<c>PIL9/parser</c>) for the flight <paramref name="unblocker"/> of this node: see the class's remarks. The unblocker's
    /// <see cref="FlightRow.Unblocks"/> is set here whichever path made it (create --unblocks, or the investigator's issue outcome). A refusal throws before anything changes; the same pair again says so and changes nothing. Returns what the caller is told.
    /// </summary>
    public async Task<string?> HoldForUnblockerAsync(string target, string unblocker, CancellationToken cancellationToken)
    {
        await _one.WaitAsync(cancellationToken);
        try
        {
            var parts = target.Split('/');
            var holder = parts.Length == 2 ? state.Flights().FirstOrDefault(f => string.Equals(f.Code, parts[0], StringComparison.OrdinalIgnoreCase)) : null;
            var legName = parts.Length == 2 ? parts[1] : "";
            var prefix = $"held for unblocker {unblocker}";
            if (holder is not null && state.Legs(holder.Code).FirstOrDefault(l => l.Name == legName) is { State: LegState.Planned } already
                && HeldForLine(already.Report, unblocker))
            {
                return $"{holder.Code}/{already.Name} is already held for {unblocker}: nothing changed";
            }
            if (UnblockRefusal(state, target, unblocker) is { } refused)
            {
                throw new FlightException(refused);
            }
            holder = state.Flights().First(f => string.Equals(f.Code, parts[0], StringComparison.OrdinalIgnoreCase));
            var leg = state.Legs(holder.Code).First(l => l.Name == legName);
            // A refusal (the unblocker waits for the holder) throws before the leg is touched.
            if (!holder.Connections.Contains(unblocker, StringComparer.OrdinalIgnoreCase) && !holder.PeerConnections.Any(c => string.Equals(c.Code, unblocker, StringComparison.OrdinalIgnoreCase)))
            {
                await OffLockAsync(null, () => flights.ConnectToAsync(holder.Code, unblocker, null, cancellationToken));
            }
            (holder, leg) = LegOf(Verbs.LegTarget(holder.Code, legName));
            if (leg.State is not (LegState.Flying or LegState.Failed))
            {
                throw new FlightException($"{holder.Code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()} now: nothing to hold");
            }
            var legTarget = Verbs.LegTarget(holder.Code, leg.Name);
            if (state.Flights().FirstOrDefault(f => string.Equals(f.Code, unblocker, StringComparison.OrdinalIgnoreCase)) is { Unblocks: null } made)
            {
                state.PutFlight(made with { Unblocks = $"{holder.Code}/{leg.Name}" });
            }
            if (leg.WorkerJob is { } job)
            {
                // The worker ends as a go-around ends one: queued jobs dropped, the session stopped through the node's path.
                DropQueuedJobsOf(job, "its leg is held for an unblocker");
                await StopQuietly(job, cancellationToken);
            }
            leg = await StopTickerAsync(leg, "its leg is held for an unblocker", cancellationToken);
            var unblockerRepo = state.Flights().FirstOrDefault(f => string.Equals(f.Code, unblocker, StringComparison.OrdinalIgnoreCase))?.Repo;
            var line = unblockerRepo is null || string.Equals(unblockerRepo, holder.Repo, StringComparison.OrdinalIgnoreCase)
                ? $"{prefix}: the next worker merges origin/main before its first step, as {unblocker} lands first"
                : $"{prefix}: a fix in {unblockerRepo}{OtherRepoMarker}({holder.Repo}); it is not in this plane, so a package it released is taken by bumping the pin, and a fix in pilot is the node's own";
            state.PutLeg(leg with
            {
                State = LegState.Planned, Hold = null, Wait = null, WorkerJob = null, TickerJob = null, FinishedAt = null,
                Report = string.Join("\n", new[] { line, leg.Report }.Where(s => !string.IsNullOrEmpty(s))),
            });
            EndFixDue(holder.Code);
            // A flight whose hold waits on this leg says what the leg waits for, not that it is making the fixes (#1939).
            if (FlightOf(Verbs.FlightTarget(holder.Code)).Holding is { By: { } by } hold && string.Equals(by, leg.Name, StringComparison.Ordinal))
            {
                Record(holder.Code, f => f with { Holding = hold with { Reason = HoldReasonOfLeg(holder.Code, leg.Name) } });
            }
            state.CloseCardsAbout(legTarget, $"{holder.Code}/{leg.Name} is held for {unblocker}", LegWatch.Idle, "leg-failed", NoGoKind, ValidatingKind);
            var say = $"{holder.Code}/{leg.Name} is held for {unblocker}";
            state.RaiseCard(CardBin.Handled, UnblockerHoldKind, legTarget, say,
                $"{unblocker} was made to unblock this leg and would otherwise leave its worker carded after every investigator. {holder.Code} waits for it and holds no repo; the leg starts again with a fresh worker once {unblocker} has landed.");
            return say;
        }
        finally
        {
            _one.Release();
        }
    }
}
