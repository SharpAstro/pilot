using System.Globalization;
using System.Runtime.CompilerServices;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The commands the node is running now, and the one stop it may be making (#2126). An update and a restart wait for them,
/// <see cref="WaitLimit"/> at most, so a command that is half way (a flight create making its worktree) is not cut off.
/// Jobs are not commands and are never waited for: they run detached and the next node follows them.
/// </summary>
public sealed class RunningCommands(TimeProvider time, ILogger<RunningCommands>? logger = null)
{
    /// <summary>The verbs a stop never waits for, each with why.</summary>
    private static readonly Dictionary<string, string> NotWaitedFor = new(StringComparer.Ordinal)
    {
        [Verbs.FinishLeg] = "its check runs for as long as a build does, and the finish carries it to the next node",
        [Verbs.Merge] = "a merge waiting its turn drops its entry with a word to whoever pressed it",
        [Verbs.Update] = "it is the stop",
        [Verbs.RestartNode] = "it is the stop",
    };

    /// <summary>How long a stop waits at most.</summary>
    public TimeSpan WaitLimit { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a stopping node gives the commands still running before it records them as cut off; well inside the host's shutdown time.</summary>
    public TimeSpan CutOffGrace { get; set; } = TimeSpan.FromSeconds(3);

    private sealed class Entry
    {
        public required CommandRequest Request { get; init; }
        // An update or a restart itself, or a command that runs one: the stop is its own doing, so it is never cut off by it.
        public bool IsStop { get; set; }
        public required string Verb { get; init; }
        public required string Target { get; init; }
        public required string Who { get; init; }
        public required DateTimeOffset Since { get; init; }

        // The command itself and every command it runs nested; it has ended when none holds it.
        public int Holds { get; set; } = 1;

        public bool Counted { get; set; } = true;
    }

    private readonly Lock _gate = new();
    private readonly List<Entry> _running = [];
    private readonly AsyncLocal<Entry?> _current = new();
    private TaskCompletionSource _ended = NewSignal();
    private bool _stopping;
    private readonly Lock _cutOffGate = new();
    // What each cut-off command was recorded with, so it is recorded once however many places see it end.
    private readonly ConditionalWeakTable<CommandRequest, CommandResult> _cutOff = [];

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Enters a command; disposing what it returns leaves it, once. A command run by another that is still running (answer runs its
    /// card's choice) is part of that one, and one the stop does not wait for takes that one out of the wait too.
    /// Called from the command's own async method, so what it runs is nested in it and its caller is not.
    /// </summary>
    /// <param name="request">The command as it arrived, which a cut-off is recorded as; made of the other three when not given.</param>
    public Hold Enter(string verb, string target, string who, CommandRequest? request = null)
    {
        lock (_gate)
        {
            var entry = _current.Value;
            var outermost = entry is not { Holds: > 0 };
            if (entry is { Holds: > 0 })
            {
                entry.Holds++;
            }
            else
            {
                entry = new Entry { Request = request ?? new CommandRequest { Verb = verb, Target = target, Who = who }, Verb = verb, Target = target, Who = who, Since = time.GetUtcNow() };
                _running.Add(entry);
                _current.Value = entry;
            }
            if (NotWaitedFor.ContainsKey(verb))
            {
                entry.Counted = false;
            }
            if (verb is Verbs.Update or Verbs.RestartNode)
            {
                entry.IsStop = true;
            }
            return new Hold(this, entry, outermost);
        }
    }

    /// <summary>One command's place among the running ones.</summary>
    public sealed class Hold : IDisposable
    {
        private readonly RunningCommands owner;
        private readonly object entry;
        private int _left;

        internal Hold(RunningCommands owner, object entry, bool outermost)
        {
            this.owner = owner;
            this.entry = entry;
            Outermost = outermost;
        }

        /// <summary>Whether this is the command itself, not one that another command runs.</summary>
        public bool Outermost { get; }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 0)
            {
                owner.Leave((Entry)entry);
            }
        }
    }

    private void Leave(Entry entry)
    {
        TaskCompletionSource ended;
        lock (_gate)
        {
            if (--entry.Holds > 0)
            {
                return;
            }
            _running.Remove(entry);
            ended = _ended;
            _ended = NewSignal();
        }
        ended.SetResult();
    }

    /// <summary>
    /// Records that the stop cut <paramref name="command"/> off, once, and answers what was recorded (#2126). A finish whose check
    /// rerun is left open is not cut off: the next node carries the check on and tells the outcome.
    /// </summary>
    public CommandResult CutOff(CommandRequest command, NodeState state)
    {
        lock (_cutOffGate)
        {
            if (_cutOff.TryGetValue(command, out var recorded))
            {
                return recorded;
            }
            var ran = $"the node restarted while {command.Verb} {command.Target} ran";
            recorded = CheckCarriesOn(command, state)
                ? state.Complete(command, null, waiting: $"{ran}; its check carries on under the next node, which tells you the outcome: end your turn")
                : state.Complete(command, $"{ran}, so it was cut off: run it again", way: RefusalWays.CutOff);
            logger?.LogWarning("{Ran}: {Outcome}", ran, recorded.Waiting ?? recorded.Error);
            _cutOff.Add(command, recorded);
            return recorded;
        }
    }

    private static bool CheckCarriesOn(CommandRequest command, NodeState state) =>
        command.Verb == Verbs.FinishLeg
        && command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
        && command.Target[Verbs.FlightTargetPrefix.Length..].Split('/', 2) is [var flight, var name]
        && state.Legs(flight).Any(l => l.Name == name && l.Recheck is { Outcome: null });

    /// <summary>
    /// What a stopping node does with the commands still running: it gives them <see cref="CutOffGrace"/> to end with their own result,
    /// then records each that has not as cut off. It waits for none of them past that, as a queued one runs on a token the stop does not reach.
    /// </summary>
    /// <param name="cancellationToken">The host's shutdown time running out: what is left is recorded at once.</param>
    public async Task CutOffRemainingAsync(NodeState state, CancellationToken cancellationToken)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? grace = null;
        while (true)
        {
            Task ended;
            List<Entry> left;
            lock (_gate)
            {
                left = [.. _running.Where(e => !e.IsStop)];
                ended = _ended.Task;
            }
            if (left.Count == 0)
            {
                break;
            }
            grace ??= Task.Delay(CutOffGrace, time, over.Token);
            if (await Task.WhenAny(ended, grace) == grace)
            {
                lock (_gate)
                {
                    left = [.. _running.Where(e => !e.IsStop)];
                }
                left.ForEach(e => CutOff(e.Request, state));
                break;
            }
        }
        await over.CancelAsync();
    }

    /// <summary>Whether an update or a restart is under way.</summary>
    public bool Stopping
    {
        get
        {
            lock (_gate)
            {
                return _stopping;
            }
        }
    }

    /// <summary>Takes the node's one stop; false when an update or a restart has it already.</summary>
    public bool TryClaimStop()
    {
        lock (_gate)
        {
            if (_stopping)
            {
                return false;
            }
            _stopping = true;
            return true;
        }
    }

    /// <summary>Gives the stop back: it did not happen, so the node runs on.</summary>
    public void ReleaseStop()
    {
        lock (_gate)
        {
            _stopping = false;
        }
    }

    // Under _gate: what a stop asked for by this flow waits for.
    private List<Entry> Waited(Entry? asker) => [.. _running.Where(e => e.Counted && e != asker)];

    /// <summary>What a stop asked for here would wait for, in words (<c>create-flight repo</c>); null when there is nothing.</summary>
    public string? Waiting()
    {
        lock (_gate)
        {
            var waited = Waited(_current.Value);
            return waited.Count == 0 ? null : string.Join(" and ", waited.Select(e => $"{e.Verb} {e.Target}"));
        }
    }

    /// <summary><see cref="WaitLimit"/> in words.</summary>
    public string LimitWords => WaitLimit.TotalMinutes.ToString("0.#", CultureInfo.InvariantCulture) + " minutes at most";

    /// <summary>
    /// Completes when no command that counts is running, or <see cref="WaitLimit"/> is over, whichever is first. A command that starts
    /// during the wait is waited for too, inside the same limit. The flow that asks is never counted.
    /// </summary>
    /// <param name="why">What the node stops for, as the log says it.</param>
    public async Task WaitAsync(string why, CancellationToken cancellationToken)
    {
        var asker = _current.Value;
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? limit = null;
        var said = new HashSet<Entry>();
        try
        {
            while (true)
            {
                Task ended;
                List<Entry> waited;
                lock (_gate)
                {
                    waited = Waited(asker);
                    ended = _ended.Task;
                }
                if (waited.Count == 0)
                {
                    return;
                }
                if (waited.Where(said.Add).ToList() is { Count: > 0 } news)
                {
                    logger?.LogInformation("{Why}: waiting for {Commands}, {Limit}", why, Words(news), LimitWords);
                }
                limit ??= Task.Delay(WaitLimit, time, over.Token);
                if (await Task.WhenAny(ended, limit) == limit)
                {
                    await limit;
                    List<Entry> left;
                    lock (_gate)
                    {
                        left = Waited(asker);
                    }
                    if (left.Count > 0)
                    {
                        logger?.LogWarning("{Why}: gave up on {Commands} after {Limit}; the node stops anyway", why, Words(left), WaitLimit);
                    }
                    return;
                }
            }
        }
        finally
        {
            await over.CancelAsync();
        }
    }

    private string Words(IEnumerable<Entry> entries) => string.Join(", ", entries.Select(e =>
        $"{e.Verb} {e.Target} (from {e.Who}, running {(int)(time.GetUtcNow() - e.Since).TotalSeconds} s)"));
}
