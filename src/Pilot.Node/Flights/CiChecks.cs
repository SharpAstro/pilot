using System.Collections.Concurrent;
using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What a finish tells <see cref="CiChecks"/> about the check it is about to run (PIL987).</summary>
/// <param name="Flight">The flight's code.</param>
/// <param name="Leg">The leg whose check it is.</param>
/// <param name="Command">The leg's check, as the node would run it here.</param>
/// <param name="Plane">The flight's worktree, where the workflows are read.</param>
/// <param name="Repo"><c>owner/name</c>, which the reservation and the Actions API use.</param>
/// <param name="RepoPath">The repo's clone, where gh runs.</param>
/// <param name="Branch">The flight's branch.</param>
/// <param name="Head">The plane's head, which CI is to check.</param>
/// <param name="BaseBranch">The PR's base branch; null when not known.</param>
/// <param name="PrOpen">Whether the flight's PR is open.</param>
/// <param name="NotSent">Why the flight may not be sent to CI at all (the owner's hold, the loop guard's stop, a check planned to differ from CI); null when nothing forbids it.</param>
/// <param name="Push">Pushes the plane's head early and never forced (<c>PushAsync</c>).</param>
public sealed record CiCheckRequest(string Flight, string Leg, string Command, string Plane, string Repo, string RepoPath, string Branch, string Head,
    string? BaseBranch, bool PrOpen, string? NotSent, Func<Task> Push);

/// <summary>Where a check ran or will run: the choice and its words, and for a check that went to CI, how it ended.</summary>
/// <param name="Choice">The side and why.</param>
/// <param name="Run">CI's result as a check run, when the check ran on CI and ended there; null when it runs here.</param>
/// <param name="FellBack">Why a check that went to CI is to run here after all (cancelled, never started in 10 minutes, not ended in 60, the push refused); null otherwise.</param>
public sealed record CiCheckOutcome(CheckSide.Choice Choice, CheckRun? Run, string? FellBack)
{
    /// <summary>The words a local run's tail starts with so the leg's report says why it ran here.</summary>
    public string Words => FellBack is { } why ? $"here: the check was sent to CI and ran here instead: {why}" : Choice.Words;

    public string? Note => FellBack is { } why ? $"the check was sent to CI and ran here instead: {why}" : null;
}

/// <summary>
/// PIL987: runs a leg's check on GitHub's CI when that is the better side. It chooses once (<see cref="CheckSide"/>), reserves room with the keeper,
/// pushes the head, finds the covering workflow's run for that head or dispatches it, and waits on a timer for its result, which is the check's. The
/// run is a job row marked <see cref="JobRow.Ci"/>: it takes no slot, memory or core here. A node that restarts finds the run again by its head.
/// </summary>
public sealed class CiChecks(IGitHub github, CiKeeper keeper, NodeState state, TimeProvider time, CiChecks.Host host)
{
    /// <summary>What the node tells <see cref="CiChecks"/> of the machine, as delegates so a test decides each.</summary>
    /// <param name="Auto">max-jobs is auto.</param>
    /// <param name="Slowest">The slowest past pass of the command in the folder (<see cref="CheckLimit.Slowest"/>); null with none.</param>
    /// <param name="WaitsHere">Why the check would wait here, asked of the job runner without queueing it; null when it would start at once.</param>
    /// <param name="Stopping">Whether the node is stopping (an update, a restart): a run whose finish is cancelled then is left for the next node, which takes it up by its head; null for never.</param>
    public sealed record Host(Func<bool> Auto, Func<string, string, TimeSpan?> Slowest, Func<string, string, string?> WaitsHere, Func<bool>? Stopping = null);

    /// <summary>How often a run's state is read.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(30);

    /// <summary>How long CI has to show the run running before it is given up on.</summary>
    public static readonly TimeSpan StartWithin = TimeSpan.FromMinutes(10);

    /// <summary>How long the run has to end.</summary>
    public static readonly TimeSpan EndWithin = TimeSpan.FromMinutes(60);

    private readonly ConcurrentDictionary<string, CancellationTokenSource> _live = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _cancelledBy = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<Task> _background = [];

    /// <summary>The open check rows that run on CI, for a status line.</summary>
    public bool Auto => host.Auto();

    public IReadOnlyList<JobRow> Open() => [.. state.Jobs().Where(j => j is { IsOnCi: true, EndedAt: null })];

    /// <summary>
    /// Chooses the side of the check and, for CI, runs it there. A check that stays here (or falls back) comes back with a null run and the words
    /// to say; the caller then runs it here once.
    /// </summary>
    public async Task<CiCheckOutcome> TryAsync(CiCheckRequest request, CancellationToken cancellationToken)
    {
        var auto = host.Auto();
        if (!auto)
        {
            return new CiCheckOutcome(CheckSide.Decide(new CheckSide.Inputs(false, null, null, null), null), null, null);
        }
        // A run of this head already stands (a node that restarted, a second finish): it is taken up, never started twice.
        if (OpenRowOf(request) is { } open)
        {
            return await RunOnCiAsync(request, new CheckSide.Choice(CheckSide.Side.Ci, $"on CI: taking up the run of {Short(request.Head)} again"), open, cancellationToken);
        }
        var notCovered = request.NotSent
            ?? CiCovers.WhyNot(request.Command, request.Plane, request.PrOpen, request.BaseBranch)
            ?? (await github.RepoPublicAsync(request.RepoPath, cancellationToken) ? null : $"{request.Repo} is private, where CI minutes cost money");
        var inputs = new CheckSide.Inputs(true, host.Slowest(request.Command, request.Plane), host.WaitsHere(request.Command, request.Plane), notCovered);
        CiCapacity.Verdict? reservation = null;
        if (CheckSide.WantsCi(inputs))
        {
            reservation = await keeper.ReserveAsync(request.Repo, request.Branch, request.Head, JobsOf(request), cancellationToken);
        }
        var choice = CheckSide.Decide(inputs, reservation);
        return choice.OnCi
            ? await RunOnCiAsync(request, choice, null, cancellationToken)
            : new CiCheckOutcome(choice, null, null);
    }

    private JobRow? OpenRowOf(CiCheckRequest request) =>
        state.Jobs().FirstOrDefault(j => j is { IsOnCi: true, EndedAt: null } && j.Flight == request.Flight && j.Leg == request.Leg && j.Ci?.Head == request.Head);

    private static int JobsOf(CiCheckRequest request) =>
        CiCovers.WorkflowFile(request.Plane) is { } file ? CiCovers.JobsOf(request.Plane, file) : 1;

    private async Task<CiCheckOutcome> RunOnCiAsync(CiCheckRequest request, CheckSide.Choice choice, JobRow? existing, CancellationToken cancellationToken)
    {
        // A newer finish of the leg cancels the run of its older head.
        foreach (var older in state.Jobs().Where(j => j is { IsOnCi: true, EndedAt: null } && j.Flight == request.Flight && j.Leg == request.Leg && j.Ci?.Head != request.Head).ToList())
        {
            await CancelRowAsync(older, "a newer finish of the leg", cancellationToken);
        }
        var row = existing ?? Begin(request, choice);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _live[row.Id] = cancel;
        try
        {
            if (existing is null)
            {
                try
                {
                    await request.Push();
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    End(row, JobState.Failed, $"the branch could not be pushed for CI: {ex.Message}");
                    return new CiCheckOutcome(choice, null, $"the push for CI was refused ({ex.Message})");
                }
            }
            var result = await WaitAsync(request, row, cancel.Token);
            return new CiCheckOutcome(choice, result.Run, result.FellBack);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && _cancelledBy.TryRemove(row.Id, out var who))
        {
            await CancelRunOfAsync(request.RepoPath, Current(row));
            End(row, JobState.Cancelled, $"cancelled by {who}");
            return new CiCheckOutcome(choice, null, $"the CI run was cancelled by {who}");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && host.Stopping?.Invoke() != true)
        {
            // The finish itself was cancelled while the node keeps running: nothing will wait on this run, so it is cancelled and its row ends,
            // and the finish records its threw outcome as before. A node that is stopping leaves both for the next node instead.
            await CancelRunOfAsync(request.RepoPath, Current(row));
            End(row, JobState.Cancelled, "cancelled: the finish that waited on it was cancelled");
            throw;
        }
        finally
        {
            _live.TryRemove(row.Id, out _);
        }
    }

    private async Task<(CheckRun? Run, string? FellBack)> WaitAsync(CiCheckRequest request, JobRow row, CancellationToken cancellationToken)
    {
        var workflow = CiCovers.WorkflowFile(request.Plane) ?? "";
        var name = CiCovers.WorkflowName(request.Plane, workflow);
        var began = row.StartedAt;
        var dispatched = false;
        while (true)
        {
            WorkflowRun? run = null;
            try
            {
                run = (await github.WorkflowRunsAsync(request.RepoPath, request.Head, cancellationToken))
                    .Where(r => string.Equals(r.Name, name, StringComparison.Ordinal) && r.Event is "pull_request" or "push" or "workflow_dispatch" or "merge_group")
                    .OrderByDescending(r => r.Id).FirstOrDefault();
            }
            catch (FlightException)
            {
                // GitHub would not list them this time: asked again at the next poll, within the deadlines.
            }
            var now = time.GetUtcNow();
            if (run is null)
            {
                Show(row, null, "waiting for a run", null, null);
                if (!request.PrOpen && !dispatched)
                {
                    try
                    {
                        await github.DispatchWorkflowAsync(request.RepoPath, workflow, request.Branch, cancellationToken);
                        dispatched = true;
                    }
                    catch (FlightException ex)
                    {
                        End(row, JobState.Failed, $"CI would not start the workflow: {ex.Message}");
                        return (null, $"the workflow could not be dispatched ({ex.Message})");
                    }
                }
                if (now - began >= StartWithin)
                {
                    End(row, JobState.Failed, "CI started no run in 10 minutes");
                    return (null, "CI started no run of it in 10 minutes");
                }
            }
            else
            {
                var (done, total) = await JobsAsync(request, run, cancellationToken);
                Show(row, run, run.Status.Replace('_', ' '), done, total);
                if (run.Status == "completed")
                {
                    return await EndedAsync(request, row, run, cancellationToken);
                }
                if (run.Status is "queued" or "waiting" or "pending" && now - began >= StartWithin)
                {
                    await CancelRunOfAsync(request.RepoPath, Current(row));
                    End(row, JobState.Failed, "the CI run never started in 10 minutes");
                    return (null, "the CI run never started in 10 minutes");
                }
                if (now - began >= EndWithin)
                {
                    await CancelRunOfAsync(request.RepoPath, Current(row));
                    End(row, JobState.Failed, "the CI run did not end in 60 minutes");
                    return (null, "the CI run did not end in 60 minutes");
                }
            }
            await Task.Delay(Poll, time, cancellationToken);
        }
    }

    private async Task<(int? Done, int? Total)> JobsAsync(CiCheckRequest request, WorkflowRun run, CancellationToken cancellationToken)
    {
        try
        {
            return await github.CiRunJobsAsync(request.Repo, run.Id, cancellationToken) is { Length: > 0 } jobs
                ? (jobs.Count(j => !j.Live), jobs.Length)
                : (null, null);
        }
        catch (FlightException)
        {
            return (null, null);
        }
    }

    private async Task<(CheckRun? Run, string? FellBack)> EndedAsync(CiCheckRequest request, JobRow row, WorkflowRun run, CancellationToken cancellationToken)
    {
        switch (run.Conclusion)
        {
            case "success":
                End(row, JobState.Succeeded, $"passed on CI: {run.Url}", 0);
                return (new CheckRun(0, $"passed on CI: {run.Url}"), null);
            case "cancelled" or "skipped" or "stale" or null:
                End(row, JobState.Failed, $"the CI run was {run.Conclusion ?? "ended without a result"}");
                return (null, $"the CI run was {run.Conclusion ?? "ended without a result"}: {run.Url}");
            default:
                string log;
                try
                {
                    log = await github.RunFailedLogAsync(request.RepoPath, run.Id, cancellationToken) ?? "";
                }
                catch (FlightException)
                {
                    log = "";
                }
                var tail = $"failed on CI ({run.Conclusion}): {run.Url}{(log.Length > 0 ? $"\n{log}" : "\n(its failed log could not be read)")}";
                End(row, JobState.Failed, $"failed on CI: {run.Url}", 1);
                return (new CheckRun(1, tail), null);
        }
    }

    private JobRow Begin(CiCheckRequest request, CheckSide.Choice choice)
    {
        var now = time.GetUtcNow();
        var row = new JobRow
        {
            Id = state.NextJobId(),
            Command = request.Command,
            Cwd = request.Plane,
            Kind = JobKind.Check,
            Flight = request.Flight,
            Leg = request.Leg,
            State = JobState.Running,
            Step = "on CI: waiting for a run",
            LogPath = "",
            Timeout = EndWithin,
            StartedAt = now,
            Ci = new JobCi { Repo = request.Repo, Head = request.Head, RunState = "waiting for a run" },
            Side = choice.Words,
        };
        state.PutJob(row);
        return row;
    }

    private JobRow Current(JobRow row) => state.Jobs().FirstOrDefault(j => j.Id == row.Id) ?? row;

    private void Show(JobRow row, WorkflowRun? run, string runState, int? done, int? total)
    {
        var current = Current(row);
        if (current.EndedAt is not null || current.Ci is not { } ci)
        {
            return;
        }
        var next = ci with { RunId = run?.Id ?? ci.RunId, Url = run?.Url ?? ci.Url, RunState = runState, JobsDone = done, JobsTotal = total };
        if (next.Url is { } url && ci.Url != url && current.Flight is { } flight && state.Legs(flight).FirstOrDefault(l => l.Name == current.Leg) is { } leg)
        {
            // The leg carries the run's page too, for the flight's page, which reads legs and no jobs.
            state.PutLeg(leg with { CheckUrl = url });
        }
        var counts = done is { } d && total is { } t ? string.Create(CultureInfo.InvariantCulture, $", {d} of {t} jobs done") : "";
        state.PutJob(current with { Ci = next, Step = $"on CI: {runState}{counts}" });
    }

    private void End(JobRow row, JobState outcome, string step, int? exit = null)
    {
        var current = Current(row);
        if (current.EndedAt is not null)
        {
            return;
        }
        state.PutJob(current with { State = outcome, Step = step, Error = outcome == JobState.Succeeded ? null : step, ExitCode = exit, EndedAt = time.GetUtcNow(), Told = true });
    }

    private async Task CancelRunOfAsync(string repoPath, JobRow row)
    {
        if (row.Ci is { RunId: { } id })
        {
            try
            {
                await github.CancelRunAsync(repoPath, id, CancellationToken.None);
            }
            catch (FlightException)
            {
                // GitHub would not cancel it (it ended meanwhile): the row ends all the same.
            }
        }
    }

    private async Task CancelRowAsync(JobRow row, string by, CancellationToken cancellationToken)
    {
        if (_live.TryGetValue(row.Id, out var loop))
        {
            _cancelledBy[row.Id] = by;
            await loop.CancelAsync();
            return;
        }
        if (row.Ci is { RunId: { } id })
        {
            try
            {
                await github.CancelRunAsync(row.Cwd, id, cancellationToken);
            }
            catch (FlightException)
            {
                // Ended already.
            }
        }
        End(row, JobState.Cancelled, $"cancelled by {by}");
    }

    /// <summary>
    /// <c>pilot job cancel</c> of a row that runs on CI: the run is cancelled and the row ends cancelled. Null when it did, else why not. A run this node
    /// is waiting on is cancelled by its loop; one left by a node that restarted, here, in the background.
    /// </summary>
    public string? Cancel(string id, string who)
    {
        if (state.Jobs().FirstOrDefault(j => j.Id == id) is not { IsOnCi: true, EndedAt: null } row)
        {
            return $"job {id} is not running";
        }
        if (_live.TryGetValue(id, out var loop))
        {
            _cancelledBy[id] = who;
            loop.Cancel();
            return null;
        }
        _background.Add(Task.Run(async () =>
        {
            await CancelRunOfAsync(row.Cwd, row);
            End(row, JobState.Cancelled, $"cancelled by {who}");
        }));
        return null;
    }

    /// <summary>
    /// Ends each open CI check row no finish waits on any longer, and cancels its run: its flight landed or is gone (withdrawn), its leg is gone or no longer flying (done, failed, sent round), or the leg has no recheck (its finish ended). A row this node's loop
    /// waits on is left to that loop. Run at each look, so a row never stays "running" in <c>pilot jobs</c> after its flight or finish is over.
    /// </summary>
    public async Task EndOrphansAsync(CancellationToken cancellationToken)
    {
        foreach (var row in state.Jobs().Where(j => j is { IsOnCi: true, EndedAt: null }).ToList())
        {
            if (_live.ContainsKey(row.Id) || OrphanWhy(row) is not { } why)
            {
                continue;
            }
            cancellationToken.ThrowIfCancellationRequested();
            await CancelRunOfAsync(RepoPathOf(row), row);
            End(row, JobState.Cancelled, $"cancelled: {why}");
        }
    }

    // Why no finish waits on a CI row any more; null while its leg's recheck is open.
    private string? OrphanWhy(JobRow row)
    {
        if (row.Flight is not { } code || state.Flights().FirstOrDefault(f => f.Code == code) is not { } flight)
        {
            return "its flight is gone";
        }
        if (flight.State == FlightState.Landed)
        {
            return $"{code} landed";
        }
        if (state.Legs(code).FirstOrDefault(l => l.Name == row.Leg) is not { } leg)
        {
            return $"{code}/{row.Leg} is gone";
        }
        if (leg.State != LegState.Flying)
        {
            return $"{code}/{leg.Name} is {leg.State.ToString().ToLowerInvariant()}";
        }
        // A recheck with an outcome (the node restarted under it) still waits: the worker's next finish takes the run up by its head, or cancels it for a newer one.
        return leg.Recheck is null ? $"{code}/{leg.Name}'s finish no longer waits on it" : null;
    }

    // Where gh runs for a row's repo: the flight's clone when known, else the plane the row names.
    private string RepoPathOf(JobRow row) =>
        row.Flight is { } code && state.Flights().FirstOrDefault(f => f.Code == code) is { } flight ? flight.RepoPath : row.Cwd;

    private static string Short(string head) => head.Length > 8 ? head[..8] : head;
}
