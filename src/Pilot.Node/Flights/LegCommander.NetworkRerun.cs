using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A PR whose only red is a transient network error in a setup step (checkout, setup-*, cache) has nothing wrong with its code: its failed run is run
/// again once per head, and nothing is sent round or investigated (pilot #1992). The shape follows <see cref="OutsideReviewOnlyAsync"/>.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The card kind of a run run again after a network setup failure: raised once for a flight and a head, into the Handled bin.</summary>
    public const string NetworkRerunKind = "network-rerun";

    // A run's log verdict by run and attempt, so a log is read once per attempt however often the PR is looked at. Only a read gh answered is kept;
    // nothing a restart must keep lives here: the reruns so far are the run's attempt less one, as GitHub says it.
    private readonly ConcurrentDictionary<(long Run, int Attempt), NetworkSetupVerdict?> _networkVerdicts = new();

    /// <summary>
    /// True when every failed check of PR <paramref name="number"/> belongs to a run that failed only on a network error in a setup step
    /// (<see cref="NetworkSetupFailure"/>) and it is run again now (completed on attempt 1) or is already running again (its attempt is not
    /// completed): the caller sends nothing round and files nothing. False, today's path, when a run is completed on attempt 2 or later (run
    /// again at this head already), on any read gh could not make, on any other failure, or when the rerun is refused.
    /// </summary>
    public async Task<bool> NetworkRerunAsync(FlightRow flight, int number, string head, CancellationToken cancellationToken) =>
        await NetworkRerunStepAsync(flight, number, head, cancellationToken) is not null;

    /// <summary>As <see cref="NetworkRerunAsync"/>, naming the step the network failed in (null when the PR goes round as today).</summary>
    public async Task<string?> NetworkRerunStepAsync(FlightRow flight, int number, string head, CancellationToken cancellationToken)
    {
        FailedCheck[] failed;
        try
        {
            failed = await github.FailedChecksAsync(flight.RepoPath, number, cancellationToken);
        }
        catch (Exception ex) when (ex is FlightException or System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
        failed = [.. failed.Where(c => c.Name != PilotMarks.StatusContext)];
        if (failed.Length == 0 || failed.Any(c => c.RunId is null))
        {
            return null;
        }
        var found = new List<(FailedCheck Check, RunState State, NetworkSetupVerdict Verdict)>();
        foreach (var group in failed.GroupBy(c => c.RunId))
        {
            if (group.Key is not { } runId)
            {
                return null;
            }
            RunState? run;
            NetworkSetupVerdict? verdict;
            try
            {
                run = await github.RunStateAsync(flight.RepoPath, runId, cancellationToken);
                if (run is null)
                {
                    return null;
                }
                if (!_networkVerdicts.TryGetValue((runId, run.Attempt), out verdict))
                {
                    var log = await github.RunFailedLogAsync(flight.RepoPath, runId, cancellationToken);
                    if (log is null)
                    {
                        return null;
                    }
                    verdict = NetworkSetupFailure.Read(log, [.. group.Select(c => c.Name)]);
                    _networkVerdicts[(runId, run.Attempt)] = verdict;
                }
            }
            catch (Exception ex) when (ex is FlightException or System.ComponentModel.Win32Exception or IOException)
            {
                return null;
            }
            // Run again once already at this head (by the node or a person): a second red goes round as usual.
            if (verdict is null || (run.Completed && run.Attempt > 1))
            {
                return null;
            }
            found.Add((group.First(), run, verdict));
        }
        var cause = $"{flight.Code} {CommitRefs.Short(head)}";
        foreach (var (check, run, verdict) in found)
        {
            if (check.RunId is not { } runId)
            {
                return null;
            }
            // An attempt that is not completed is its rerun running: nothing more.
            if (!run.Completed)
            {
                continue;
            }
            try
            {
                await github.RerunRunAsync(flight.RepoPath, runId, cancellationToken);
            }
            catch (FlightException)
            {
                return null;
            }
            if (state.CardsOf(NetworkRerunKind, Verbs.FlightTarget(flight.Code)).All(c => c.Cause != cause))
            {
                state.RaiseCard(CardBin.Handled, NetworkRerunKind, Verbs.FlightTarget(flight.Code),
                    $"{flight.Code}'s PR #{number}: run {runId} failed on a network error in {verdict.Step}, running again once",
                    $"Job {verdict.Job} failed in {verdict.Step}: {verdict.Line}. Nothing was sent back or filed; a second failure at this head goes round as usual.",
                    link: check.Link ?? flight.PullRequestUrl, cause: cause);
            }
        }
        return found[0].Verdict.Step;
    }
}
