using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// #2167: the watch ends a flight's wait for a fix PR by itself. Merged with the fix in it, the nothing-to-plan card comes with the merge as its evidence;
/// closed unmerged, or merged without the named commit, a fresh planner is started and told why. A PR is read at most once in <see cref="FixPrInterval"/>,
/// kept in memory, so a node restarted meanwhile reads at once. Nothing is concluded from a read GitHub would not answer.
/// </summary>
public sealed partial class LegWatch
{
    /// <summary>The least time between two reads of one awaited PR.</summary>
    public static readonly TimeSpan FixPrInterval = TimeSpan.FromMinutes(5);

    /// <summary>Reads the awaited PR of a repo and judges it; the node sets it, a watch without it looks at none.</summary>
    internal Func<string, int, string?, string, CancellationToken, Task<FixPrVerdict>>? ReadFixPr { get; set; }

    /// <summary>Writes the report of a PR that merged with the fix: the card, then the flight's row.</summary>
    internal Func<string, FixPrVerdict, CancellationToken, Task>? FixPrMerged { get; set; }

    private readonly ConcurrentDictionary<(string Code, int Number), DateTimeOffset> _fixPrRead = new();

    private async Task LookAtFixPrAsync(FlightRow flight, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (ReadFixPr is not { } read || !FlightWaiting.WaitsForFixPr(flight) || flight.PlannerAsks?.FixPr is not { } wait
            || (_fixPrRead.TryGetValue((flight.Code, wait.Number), out var last) && now - last < FixPrInterval))
        {
            return;
        }
        _fixPrRead[(flight.Code, wait.Number)] = now;
        var verdict = await read(flight.RepoPath, wait.Number, wait.Commit, flight.Base, cancellationToken);
        switch (verdict.Fate)
        {
            case FixPrFate.Merged when FixPrMerged is { } merged:
                await merged(flight.Code, verdict, cancellationToken);
                break;
            case FixPrFate.Closed:
                await ReplanAfterFixPrAsync(flight, wait, $"PR #{wait.Number} closed without merging, so its fix is not coming", cancellationToken);
                break;
            case FixPrFate.MergedWithoutFix:
                await ReplanAfterFixPrAsync(flight, wait, $"PR #{wait.Number} merged without commit {wait.Commit}, so the fix it was to hold may not be on main", cancellationToken);
                break;
            case FixPrFate.MergedElsewhere:
                await ReplanAfterFixPrAsync(flight, wait, $"PR #{wait.Number} merged into {verdict.Pull?.Base}, not this flight's base, so its fix is not on it", cancellationToken);
                break;
            case FixPrFate.Open or FixPrFate.NotKnown:
                break;
        }
    }

    // A fresh planner, told why, by the ordinary plan-flight: it keeps the words through a gate or an admission queue. A refused one leaves the wait as it
    // was, so a later look sends it again.
    private async Task ReplanAfterFixPrAsync(FlightRow flight, FixPrWait wait, string why, CancellationToken cancellationToken)
    {
        var result = await run(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(flight.Code), Args = [why], Who = Who }, cancellationToken);
        if (!result.Ok)
        {
            state.UpdateFlight(flight.Code, f => f.PlannerAsks is { FixPr: { MergedAs: null } kept, Answer: { } answer } asks && kept.Number == wait.Number && answer == why
                ? f with { PlannerAsks = asks with { Answer = null } }
                : null);
        }
    }
}
