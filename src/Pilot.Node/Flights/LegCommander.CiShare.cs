using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>PIL987: a flight's pushes keep to the fleet's CI share.</summary>
public sealed partial class LegCommander
{
    /// <summary>The share of CI flights' pushes keep to (<see cref="Flights.CiShare"/>); null where none is wired, and every push goes as it always did.</summary>
    public CiShare? CiShare { get; set; }

    /// <summary>
    /// Before a push that starts CI runs, with max-jobs auto: the reservation of those runs' jobs, or a <see cref="WaitsForCiException"/> while CI has no room.
    /// Nothing is asked for a push that starts no run (no workflow triggers on it, or the head is on origin already and no PR opens), nor of one whose caller
    /// holds its reservation. A push that opens the PR over a head already on origin reserves the PR's runs. Reads the plane's workflows and git, so never under the lock.
    /// </summary>
    private async Task TakeCiShareAsync(FlightRow flight, bool early, CancellationToken cancellationToken)
    {
        if (CiShare is not { Auto: true } share)
        {
            return;
        }
        var head = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
        var origin = await git.RunAsync(["remote", "get-url", "origin"], flight.Worktree, cancellationToken);
        if (!head.Ok || !origin.Ok || GitHubOrigin().Match(origin.Output.Trim()) is not { Success: true } m)
        {
            return;
        }
        var pushed = await git.RunAsync(["rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{flight.Branch}"], flight.Worktree, cancellationToken);
        var opensPr = flight.PullRequest is null && !early;
        var onOrigin = pushed.Ok && string.Equals(pushed.Output.Trim(), head.Output.Trim(), StringComparison.OrdinalIgnoreCase);
        if (onOrigin && !opensPr)
        {
            share.Done(flight.Code);
            return;
        }
        // A head an early push already put on origin starts no push run, but the PR this push opens starts its pull_request runs: those are reserved.
        var jobs = CiShare.JobsStarted(flight.Worktree, flight.Branch, BaseBranch(flight), prOpening: flight.PullRequest is not null || !early, pushes: !onOrigin);
        var rank = IssuePriorities.Rank(Slots?.LevelOf(flight));
        await share.TakeAsync(flight.Code, rank, $"{m.Groups[1].Value}/{m.Groups[2].Value}", flight.Branch, head.Output.Trim(), jobs, cancellationToken);
    }

    /// <summary>A step came back <see cref="RefusalWays.WaitsForCi"/>: the wait is stamped once and its words kept (the keeper's, with since when after an hour); the caller returns with no miss, no latch and no ring.</summary>
    private void WaitsForCi(FlightRow current, string? legName, bool review, bool hold = true)
    {
        if (CiShare?.WaitOf(current.Code) is not { } wait)
        {
            return;
        }
        Record(current.Code, f => f.CiWaitSince == wait.Since && f.CiWaitWhy == wait.Why ? f : f with { CiWaitSince = wait.Since, CiWaitWhy = wait.Why });
        if (hold)
        {
            HoldReplacesWait(current.Code, legName, CiShare.Line(wait.Why), review);
        }
    }

    /// <summary>The step answered anything else: the wait for CI ends.</summary>
    private void ClearCiWait(string code)
    {
        if (state.Flights().FirstOrDefault(f => f.Code == code) is { CiWaitSince: not null })
        {
            Record(code, f => f with { CiWaitSince = null, CiWaitWhy = null });
        }
    }
}
