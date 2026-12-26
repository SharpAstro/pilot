using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Notices the time the machine slept (#1889) and gives it back to the jobs that ran across it, as a paused span is given back.
/// The source is the node's own steady tick arriving late, not an OS counter: on SE1 (2026-12-21) Windows' biased minus unbiased interrupt time
/// was 0.023 h since boot while Modern Standby (Kernel-Power 506 to 507) totalled 57.6 h, so <c>QueryUnbiasedInterruptTime</c> does not leave Modern
/// Standby out. node.log had no line for over two hours of the sleep that killed j11842 (a 2 h build, stopped 133 minutes after its start): the node
/// and its jobs were frozen, and its timers fire late on wake under Modern Standby, S3, hibernation and Linux suspend alike.
/// So a tick more than <see cref="Tick"/> plus <see cref="Slack"/> after the last look means the machine slept from the last look plus
/// <see cref="Tick"/> until now. The first look after the node starts records nothing: that gap is the node's downtime, not known to be sleep.
/// Any reader of the clock may call <see cref="Observe()"/> first (every read of <see cref="NodeState.Slept"/> does through
/// <see cref="NodeState.BeforeSleptRead"/>), so a loop that wakes before this tick still sees the span counted. A caller that goes on to decide on the
/// time, as the job loop does, reads the clock once and passes that reading to <see cref="Observe(DateTimeOffset)"/>.
/// A node tick stalled past that (a long GC, thread-pool starvation, a forward wall-clock correction) reads as sleep too, and extends the jobs' deadlines by the stall.
/// </summary>
public sealed class SleepClock(NodeState state, TimeProvider time) : BackgroundService
{
    /// <summary>How often the clock looks.</summary>
    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>How late a tick may be before the gap counts as sleep.</summary>
    public TimeSpan Slack { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>One line per span: the node's log. Nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    /// <summary>The lock the job runner writes a job's row under; the credit is a read-modify-write of that row, so it takes the same lock and loses no change of the runner's.</summary>
    public object RowLock { get; set; } = new();

    private readonly object _lock = new();
    private DateTimeOffset? _last;

    /// <summary>Looks at the clock now: a gap past <see cref="Tick"/> plus <see cref="Slack"/> since the last look is recorded as slept and given to the jobs it ran across.</summary>
    public void Observe() => Observe(time.GetUtcNow());

    /// <summary>
    /// Looks at the clock as of <paramref name="now"/>. A caller that decides on the time reads the clock once, passes that reading here and
    /// decides with the same one: with two reads, a sleep between them is past in the decision and not yet given back (#2158).
    /// </summary>
    public void Observe(DateTimeOffset now)
    {
        // The credit is written inside the lock: a second look (the job loop's) waits for it, so it never reads a job's time left before the span is given back.
        lock (_lock)
        {
            SleptSpan? span = null;
            if (_last is { } last && now - last > Tick + Slack)
            {
                span = new SleptSpan(last + Tick, now);
            }
            if (_last is not { } held || now > held || span is not null)
            {
                _last = now;
            }
            if (span is { } slept)
            {
                Record(slept);
            }
        }
    }

    private void Record(SleptSpan span)
    {
        state.PutSlept(span);
        Error.WriteLine($"slept: the machine slept {Format(span.To - span.From)} ({span.From:O} to {span.To:O}); running jobs are given that time back");
        foreach (var listed in state.LocalJobs())
        {
            lock (RowLock)
            {
                // The row as it is under the runner's lock, not as it was listed: a pause or a step written meanwhile is kept.
                if (state.Jobs().FirstOrDefault(j => j.Id == listed.Id) is { } job)
                {
                    Credit(job, span);
                }
            }
        }
    }

    private void Credit(JobRow job, SleptSpan span)
    {
        // A job on a cloud VM ran on, a queued one had not started; CI and mirror rows are not in LocalJobs.
        if (job.State != JobState.Running || job.BenchVm is not null)
        {
            return;
        }
        var from = job.StartedAt > span.From ? job.StartedAt : span.From;
        var to = span.To;
        // A job paused before or inside the span was frozen anyway: that part is already given back as paused time.
        if (job.PausedAt is { } pausedAt && pausedAt < to)
        {
            to = pausedAt;
        }
        if (to > from)
        {
            state.PutJob(job with { SleptFor = job.SleptFor + (to - from) });
        }
    }

    private static string Format(TimeSpan span) => span.TotalHours >= 1 ? $"{span.TotalHours:0.0} h" : $"{span.TotalMinutes:0.0} min";

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        try
        {
            Observe();
            while (!stopping.IsCancellationRequested)
            {
                await Task.Delay(Tick, time, stopping);
                Observe();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }
}

/// <summary>The node's registration of the <see cref="SleepClock"/>, kept out of NodeApp.Services.cs, which is at its size limit.</summary>
public static class SleepClockRegistration
{
    /// <summary>
    /// Registers the clock as a singleton and a hosted service (#1889). The slept spans survive a restart: the first request for the clock
    /// has the state keep them in the data folder, and the job runner asks for it when it is made, so they are read before any job looks.
    /// </summary>
    public static IServiceCollection AddSleepClock(this IServiceCollection services)
    {
        services.AddSingleton(provider =>
        {
            var state = provider.GetRequiredService<NodeState>();
            var log = provider.GetRequiredService<LogWriter>();
            state.KeepSleptIn(new SleepSpansFile(SleepSpansFile.FileIn(provider.GetRequiredService<NodeOptions>().DataFolder)) { Error = log });
            var clock = new SleepClock(state, provider.GetRequiredService<TimeProvider>()) { Error = log };
            // Every reader of the spans (the leg watch, the stale watch, the digest) looks at the clock first, so none runs ahead of it on wake.
            state.BeforeSleptRead = clock.Observe;
            return clock;
        });
        return services.AddHostedService(provider => provider.GetRequiredService<SleepClock>());
    }
}
