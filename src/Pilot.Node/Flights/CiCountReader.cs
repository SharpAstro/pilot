using System.Collections.Concurrent;

namespace Pilot.Node.Flights;

/// <summary>
/// Reads the CI count of an owner from GitHub's Actions API (PIL987), only when asked: the live runs of the owner's recently pushed repos and the
/// jobs each still has to finish (<see cref="CiCapacity.JobsToFinish"/>). A read is made at most once in <see cref="MinGap"/> per owner, and callers
/// that ask together share one. A read GitHub refused is no count, never a guess.
/// </summary>
/// <remarks>
/// What a read costs in gh calls: the owner's repo list (1 call, kept <see cref="ReposKept"/>), the newest runs of each repo pushed to within
/// <see cref="RecentPush"/> (1 call each), the jobs of each live run (1 call each), and, once per workflow and event, the jobs of a past completed
/// run that says how many jobs a run of it has (kept for the node's life). All REST, so none spends a GraphQL point.
/// </remarks>
public sealed class CiCountReader(IGitHub github, TimeProvider time)
{
    /// <summary>The least time between two reads of one owner.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromSeconds(30);

    /// <summary>How long the owner's repo list is kept.</summary>
    public static readonly TimeSpan ReposKept = TimeSpan.FromMinutes(10);

    /// <summary>How long ago a repo may have been pushed to for its runs to be read: a live run in a repo idle for longer is a schedule's, which the count leaves out.</summary>
    public static readonly TimeSpan RecentPush = TimeSpan.FromDays(1);

    private sealed class Owner
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public CiRepo[]? Repos;
        public DateTimeOffset ReposAt;
        public Read? Last;
    }

    private sealed record Read(DateTimeOffset At, CiCapacity.Count? Count);

    private readonly ConcurrentDictionary<string, Owner> _owners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Repo, long Workflow, string Event), int> _past = new();
    private volatile CiCapacity.Count? _last;

    /// <summary>The newest count any read made, for <c>pilot status</c>; null before one. It makes no read.</summary>
    public CiCapacity.Count? Latest => _last;

    /// <summary>The count of <paramref name="owner"/>: read now, or the read of the last <see cref="MinGap"/> (a refused one included); null when GitHub would not say.</summary>
    public async Task<CiCapacity.Count?> CountAsync(string owner, CancellationToken cancellationToken)
    {
        var state = _owners.GetOrAdd(owner, _ => new Owner());
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = time.GetUtcNow();
            if (state.Last is { } last && now - last.At < MinGap && now >= last.At)
            {
                return last.Count;
            }
            var count = await ReadAsync(owner, state, now, cancellationToken).ConfigureAwait(false);
            state.Last = new Read(now, count);
            if (count is not null)
            {
                _last = count;
            }
            return count;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<CiCapacity.Count?> ReadAsync(string owner, Owner state, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (state.Repos is null || now - state.ReposAt >= ReposKept)
        {
            if (await github.OwnerReposAsync(owner, cancellationToken).ConfigureAwait(false) is not { } repos)
            {
                return null;
            }
            state.Repos = repos;
            state.ReposAt = now;
        }
        var recent = state.Repos.Where(r => now - r.PushedAt <= RecentPush).ToArray();
        var perRepo = await Task.WhenAll(recent.Select(r => RunsOfAsync(r, cancellationToken))).ConfigureAwait(false);
        if (perRepo.Any(r => r is null))
        {
            return null;
        }
        return new CiCapacity.Count(now, [.. perRepo.SelectMany(r => r ?? [])]);
    }

    private async Task<CiCapacity.LiveRun[]?> RunsOfAsync(CiRepo repo, CancellationToken cancellationToken)
    {
        if (await github.RepoRunsAsync(repo.Name, cancellationToken).ConfigureAwait(false) is not { } runs)
        {
            return null;
        }
        var live = new List<CiCapacity.LiveRun>();
        foreach (var run in runs.Where(r => r.Live))
        {
            if (await github.CiRunJobsAsync(repo.Name, run.Id, cancellationToken).ConfigureAwait(false) is not { } jobs)
            {
                return null;
            }
            var hosted = jobs.Where(j => !j.SelfHosted).ToArray();
            var past = await PastAsync(repo.Name, run, runs, cancellationToken).ConfigureAwait(false);
            var jobsToFinish = CiCapacity.JobsToFinish(hosted.Count(j => j.Live), hosted.Count(j => !j.Live && !j.Skipped), past);
            live.Add(new CiCapacity.LiveRun(repo.Name, run.Id, run.Branch, run.Head, run.Event, jobsToFinish, CiCapacity.Classify(run.Event, run.Branch, repo.DefaultBranch)));
        }
        return [.. live];
    }

    // How many not-skipped hosted jobs a run of this workflow and event has: from the newest completed run of it in the list, read once and kept; null when none is known.
    private async Task<int?> PastAsync(string repo, CiCountRun live, CiCountRun[] runs, CancellationToken cancellationToken)
    {
        var key = (repo, live.WorkflowId, live.Event);
        if (_past.TryGetValue(key, out var known))
        {
            return known;
        }
        if (runs.FirstOrDefault(r => !r.Live && r.WorkflowId == live.WorkflowId && r.Event == live.Event) is not { } done
            || await github.CiRunJobsAsync(repo, done.Id, cancellationToken).ConfigureAwait(false) is not { } jobs)
        {
            return null;
        }
        var count = jobs.Count(j => !j.SelfHosted && !j.Skipped);
        _past[key] = count;
        return count;
    }
}
