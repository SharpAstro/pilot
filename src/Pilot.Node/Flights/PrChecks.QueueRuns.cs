using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Merge-group runs whose group has left GitHub's merge queue (#867). When the queue drops or reorders an entry it rebuilds the groups behind
/// it on new <c>gh-readonly-queue/…</c> branches and deletes the old ones, but the old groups' runs keep their place: on 2026-12-01 five
/// unfinished runs belonged to branches that no longer existed, each holding or waiting for a runner, while #1599's live group waited 45
/// minutes for one and was dropped for the queue's check timeout. Their result can never be used, so the node cancels them and says so on
/// one Handled line per repo and look.
/// </summary>
public sealed partial class PrChecks
{
    /// <summary>The Handled card kind that says the node cancelled merge-group runs whose queue group is gone.</summary>
    public const string QueueRunsCancelled = "queue-runs-cancelled";

    /// <summary>How often a repo's merge-group runs are read (two REST calls; a third per run cancelled).</summary>
    public TimeSpan QueueRunsEvery { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>A run this young is left alone, whatever the branch listing says: its group's branch may not be listed yet.</summary>
    internal static readonly TimeSpan QueueRunMinAge = TimeSpan.FromMinutes(2);

    private readonly Dictionary<string, DateTimeOffset> _queueRunsRead = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<long> _queueRunsCancelled = [];

    /// <summary>
    /// For each repo a flight of the node has a PR in (the repos whose merge queue it uses): the merge-group runs not completed whose
    /// queue branch no longer exists are cancelled. Nothing is cancelled when either read fails, and a run is cancelled once.
    /// </summary>
    private async Task CancelLeftQueueRunsAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var repos = state.Flights().Where(f => f is { State: not FlightState.Landed, PullRequest: not null })
            .GroupBy(f => f.RepoPath, StringComparer.OrdinalIgnoreCase).Select(g => (Path: g.Key, Name: g.First().Repo));
        foreach (var (path, name) in repos)
        {
            if (_queueRunsRead.TryGetValue(path, out var read) && now - read < QueueRunsEvery)
            {
                continue;
            }
            _queueRunsRead[path] = now;
            // The runs before the branches: a group made between the two reads is not among the runs, so its new branch is never missed.
            if (await github.OpenQueueRunsAsync(path, cancellationToken) is not { Length: > 0 } runs
                || await github.QueueBranchesAsync(path, cancellationToken) is not { } branches)
            {
                continue;
            }
            var live = branches.ToHashSet(StringComparer.Ordinal);
            var cancelled = new List<MergeGroupRun>();
            foreach (var run in runs.Where(r => r.Branch.StartsWith(MergeGroupRun.BranchPrefix, StringComparison.Ordinal) && !live.Contains(r.Branch)
                && now - r.CreatedAt >= QueueRunMinAge && !_queueRunsCancelled.Contains(r.Id)))
            {
                try
                {
                    await github.CancelRunAsync(path, run.Id, cancellationToken);
                    _queueRunsCancelled.Add(run.Id);
                    cancelled.Add(run);
                }
                catch (FlightException ex)
                {
                    // Another node cancelled it first, or it completed meanwhile: read again at the next look, when it is no longer open.
                    await Error.WriteLineAsync($"pr checks: run {run.Id} of {name}'s dropped queue group {run.Branch} was not cancelled: {ex.Message}");
                }
            }
            if (cancelled.Count == 0)
            {
                continue;
            }
            var each = string.Join("; ", cancelled.Select(r => $"run {r.Id} on {r.Branch} ({r.Status.Replace('_', ' ')} since {r.CreatedAt.ToLocalTime():HH:mm})"));
            state.RaiseCard(CardBin.Handled, QueueRunsCancelled, Verbs.RepoTarget(path),
                $"{cancelled.Count} merge-group {(cancelled.Count == 1 ? "run" : "runs")} of {name} cancelled: {(cancelled.Count == 1 ? "its queue group is" : "their queue groups are")} gone",
                $"GitHub's merge queue dropped or rebuilt {(cancelled.Count == 1 ? "this group" : "these groups")} and deleted {(cancelled.Count == 1 ? "its branch" : "their branches")}, "
                + $"so {(cancelled.Count == 1 ? "its result" : "their results")} could never be used, while each held or waited for a runner the live groups need: {each}.",
                summary: $"The node cancelled merge-group runs of {name} whose queue group GitHub had already dropped. Nothing to do.");
        }
    }
}
