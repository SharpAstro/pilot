using Pilot.Contracts;
using System.Text.RegularExpressions;

namespace Pilot.Node.Flights;

/// <summary>PIL987: a leg's check on CI, where it has room, in place of a run here.</summary>
public sealed partial class LegCommander
{
    /// <summary>The CI side of checks (<see cref="CiChecks"/>); null where none is wired, and every check then runs here.</summary>
    public CiChecks? CiChecks { get; set; }

    [GeneratedRegex(@"github\.com[:/]([^/\s]+)/([^/\s]+?)(?:\.git)?$")]
    private static partial Regex GitHubOrigin();

    /// <summary>
    /// Offers the leg's check to CI (<see cref="CiChecks.TryAsync"/>), once per rerun. Null where CI is not wired or the plane cannot say what it is
    /// (no head, no GitHub origin): the check then runs here. A flight on the owner's hold, one the loop guard stopped and a check planned to differ from
    /// CI are never sent.
    /// </summary>
    private async Task<CiCheckOutcome?> OnCiAsync(FlightRow flight, LegRow leg, string check, CancellationToken cancellationToken)
    {
        if (CiChecks is not { } ci)
        {
            return null;
        }
        var facts = await OffLockAsync(null, async Task<(string Head, string Repo, PullRequest? Pr)?> () =>
        {
            var head = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
            var origin = await git.RunAsync(["remote", "get-url", "origin"], flight.Worktree, cancellationToken);
            if (!head.Ok || !origin.Ok || GitHubOrigin().Match(origin.Output.Trim()) is not { Success: true } m)
            {
                return null;
            }
            PullRequest? pr = null;
            try
            {
                pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
            }
            catch (FlightException)
            {
                // No answer from GitHub: taken as no PR, so the run is dispatched, which only a workflow_dispatch trigger allows.
            }
            return (head.Output.Trim(), $"{m.Groups[1].Value}/{m.Groups[2].Value}", pr);
        });
        if (facts is not { } read)
        {
            return null;
        }
        var notSent = IsOnHold(flight.Code) ? $"{flight.Code} is on the owner's hold, so nothing is pushed"
            : CiStop(flight) is not null ? $"{flight.Code}'s CI is stopped by the loop guard, so nothing is pushed"
            : CheckScope.ReasonAfter(leg.DoneWhen, CiShape.DiffersMark) is not null ? "the check was planned to differ from CI"
            : null;
        var request = new CiCheckRequest(flight.Code, leg.Name, check, flight.Worktree, read.Repo, flight.RepoPath, flight.Branch, read.Head,
            read.Pr?.Base is { Length: > 0 } b ? b : BaseBranch(flight), read.Pr is { State: "OPEN" }, notSent,
            () => OffLockAsync(flight, () => PushAsync(flight, cancellationToken, brought: true, early: true, reserved: true)));
        return await ci.TryAsync(request, cancellationToken);
    }

    /// <summary>
    /// Pushes the plane's branch plain after disarming auto-merge, off the lock, so CI and the PR see the work of a finish attempt
    /// whose check failed. No PR is opened and no review started. Returns a note for the leg's report when the push failed
    /// (empty otherwise); a failed push never changes the outcome. A plane with no commits past its base has nothing to bring, so
    /// nothing is pushed.
    /// </summary>
    private async Task<string> PushEarlyAsync(FlightRow flight, CancellationToken cancellationToken)
    {
        // A finish is let through on the owner's hold (#771), so a running worker can report; its push is an outward step, and is not taken.
        if (IsOnHold(flight.Code))
        {
            return $"\nThe branch was not pushed early: {flight.Code} is on hold.";
        }
        try
        {
            var ahead = await OffLockAsync(null, () => git.RunAsync(["rev-list", "--count", $"{flight.Base}..HEAD"], flight.Worktree, cancellationToken));
            if (ahead.Ok && ahead.Output.Trim() == "0")
            {
                return "";
            }
            await OffLockAsync(flight, () => PushAsync(flight, cancellationToken, brought: true, early: true));
            return "";
        }
        catch (WaitsForCiException ex)
        {
            return $"\nThe branch was not pushed early: it {CiShare.Line(ex.Why)}, and the finish's outcome is unchanged.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"\nThe branch was not pushed early: {ex.Message}";
        }
    }
}
