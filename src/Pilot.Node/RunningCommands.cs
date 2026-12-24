using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Sessions;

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

    /// <summary>
    /// How long a stopping node waits for the resumes in flight, counted from the stop's beginning: <see cref="ResumeDrain"/> and the
    /// commands that run them give up at the same moment.
    /// </summary>
    public TimeSpan ResumeLimit { get; set; } = ResumeDrain.Budget;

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

        // Its own verb and those of the commands it ran.
        public HashSet<string> Verbs { get; } = new(StringComparer.Ordinal);

        public List<Resume> Resumes { get; } = [];
        public DateTimeOffset? ResumeEndedAt { get; set; }
        public bool Delivered { get; set; }

        public CommandResult? Result { get; set; }
        public TaskCompletionSource Ended { get; } = NewSignal();
    }

    private readonly Lock _gate = new();
    private readonly List<Entry> _running = [];
    private readonly AsyncLocal<Entry?> _current = new();
    private TaskCompletionSource _ended = NewSignal();
    private bool _stopping;
    private readonly Lock _cutOffGate = new();
    // What each cut-off command was recorded with, so it is recorded once however many places see it end. Filled only as the node stops.
    private readonly List<(CommandRequest Command, CommandResult Result)> _cutOff = [];
    private DateTimeOffset? _stopBegan;
    private Action? _onRelease;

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
            entry.Verbs.Add(verb);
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

        /// <summary>Notes what the command came to, before it is left: a retry of it that the stop cancelled is answered with that.</summary>
        public void EndsWith(CommandResult result)
        {
            if (Outermost)
            {
                ((Entry)entry).Result = result;
            }
        }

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
        entry.Ended.TrySetResult();
        ended.SetResult();
    }

    /// <summary>
    /// Records that the stop cut <paramref name="command"/> off, once, and answers what was recorded (#2126). A finish whose check
    /// rerun is left open is not cut off: the next node carries the check on and tells the outcome. Neither is a say whose resume has
    /// begun: its words reach the session, from the next node if not from this one, so its caller must not send them twice.
    /// </summary>
    public CommandResult CutOff(CommandRequest command, NodeState state)
    {
        lock (_cutOffGate)
        {
            if (RecordOf(command) is { } earlier)
            {
                return earlier;
            }
            var ran = $"the node restarted while {command.Verb} {command.Target} ran";
            var entry = EntryOf(command);
            CommandResult recorded;
            if (CheckCarriesOn(command, state))
            {
                recorded = state.Complete(command, null, waiting: $"{ran}; its check carries on under the next node, which tells you the outcome: end your turn");
            }
            else if (entry is not null && WordsOnly(entry) && (WordsKept(entry) || Delivered(entry)))
            {
                recorded = state.Complete(command, null, waiting: $"{ran}; its words still reach the session, from the next node if not from this one: do not send them again");
            }
            else if (entry is not null && WordsKept(entry))
            {
                recorded = state.Complete(command, $"{ran}, so it was cut off, though its words still reach the session from the next node: see pilot status for what is left to do", way: RefusalWays.CutOff);
            }
            else
            {
                recorded = state.Complete(command, $"{ran}, so it was cut off: run it again", way: RefusalWays.CutOff);
            }
            logger?.LogWarning("{Ran}: {Outcome}", ran, recorded.Waiting ?? recorded.Error);
            _cutOff.Add((command, recorded));
            return recorded;
        }
    }

    // Under _cutOffGate.
    private CommandResult? RecordOf(CommandRequest command) => _cutOff.Where(c => Same(c.Command, command)).Select(c => c.Result).FirstOrDefault();

    // One command: the same request, or a client's retry of it by its request id.
    private static bool Same(CommandRequest one, CommandRequest other) =>
        ReferenceEquals(one, other)
        || one.RequestId is { Length: > 0 } id && id == other.RequestId && one.Verb == other.Verb && one.Target == other.Target;

    private Entry? EntryOf(CommandRequest command)
    {
        lock (_gate)
        {
            return _running.FirstOrDefault(e => Same(e.Request, command));
        }
    }

    private static bool CheckCarriesOn(CommandRequest command, NodeState state) =>
        command.Verb == Verbs.FinishLeg
        && command.Target.StartsWith(Verbs.FlightTargetPrefix, StringComparison.Ordinal)
        && command.Target[Verbs.FlightTargetPrefix.Length..].Split('/', 2) is [var flight, var name]
        && state.Legs(flight).Any(l => l.Name == name && l.Recheck is { Outcome: null });

    // Whether carrying words to a session is all the command does (a card's answer whose choice is a say too).
    private bool WordsOnly(Entry entry)
    {
        lock (_gate)
        {
            return entry.Verbs.All(v => v is Verbs.Say or Verbs.Tell or Verbs.Answer);
        }
    }

    // Whether the next node delivers the words of a resume in flight. Asked off the gate: it reads the session ledger.
    private bool WordsKept(Entry entry)
    {
        List<Resume> resumes;
        lock (_gate)
        {
            resumes = [.. entry.Resumes];
        }
        return resumes.Any(r => r.KeptForNextNode());
    }

    private bool Delivered(Entry entry)
    {
        lock (_gate)
        {
            return entry.Delivered;
        }
    }

    /// <summary>
    /// Notes that the command running here resumes a session now (null outside a command); disposed when the resume has ended. No stop
    /// cancels a resume, so a stopping node waits for it, <see cref="ResumeLimit"/> at most.
    /// </summary>
    /// <param name="keptForNextNode">Whether the next node would deliver the words, asked when this one gives up on the resume.</param>
    public Resume? Resuming(Func<bool> keptForNextNode)
    {
        lock (_gate)
        {
            if (_current.Value is not { Holds: > 0 } entry)
            {
                return null;
            }
            var resume = new Resume(this, entry, keptForNextNode);
            entry.Resumes.Add(resume);
            return resume;
        }
    }

    /// <summary>One resume of a session that a command has under way.</summary>
    public sealed class Resume : IDisposable
    {
        private readonly RunningCommands owner;
        private readonly object entry;
        private readonly TaskCompletionSource _over = NewSignal();

        internal Resume(RunningCommands owner, object entry, Func<bool> keptForNextNode)
        {
            this.owner = owner;
            this.entry = entry;
            KeptForNextNode = keptForNextNode;
        }

        internal Func<bool> KeptForNextNode { get; }

        internal Task Over => _over.Task;

        /// <summary>The session has the words: called before the mark that keeps them for the next node is cleared.</summary>
        public void Delivered()
        {
            lock (owner._gate)
            {
                ((Entry)entry).Delivered = true;
            }
        }

        public void Dispose()
        {
            lock (owner._gate)
            {
                var command = (Entry)entry;
                if (command.Resumes.Remove(this))
                {
                    command.ResumeEndedAt = owner.Now();
                }
            }
            _over.TrySetResult();
        }
    }

    private DateTimeOffset Now() => time.GetUtcNow();

    // When this node's stop began: what ResumeLimit is counted from, wherever the stop is first seen.
    private DateTimeOffset StopBegan()
    {
        lock (_gate)
        {
            return _stopBegan ??= time.GetUtcNow();
        }
    }

    /// <summary>What is left of <see cref="ResumeLimit"/> in the stop under way, never below zero.</summary>
    public TimeSpan ResumeLeft()
    {
        var left = StopBegan() + ResumeLimit - time.GetUtcNow();
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    /// <summary>
    /// Waits for <paramref name="command"/> at a stopping node: <see cref="CutOffGrace"/>, and longer while it has a resume under way.
    /// Null when it ended by itself (<paramref name="ended"/>), else what its cut-off was recorded as.
    /// </summary>
    public async Task<CommandResult?> AtStopAsync(CommandRequest command, Task ended, NodeState state, CancellationToken outOfTime = default)
    {
        StopBegan();
        var entry = EntryOf(command);
        var grace = CutOffGrace;
        while (!await EndsWithinAsync(ended, grace, outOfTime))
        {
            Resume? resume = null;
            DateTimeOffset? resumeEnded = null;
            if (entry is not null)
            {
                lock (_gate)
                {
                    resume = entry.Resumes.FirstOrDefault();
                    resumeEnded = entry.ResumeEndedAt;
                }
            }
            if (resume is not null)
            {
                logger?.LogInformation("the node stops: {Verb} {Target} is resuming a session, waited for {Left:0} s at most", command.Verb, command.Target, ResumeLeft().TotalSeconds);
                if (!await EndsWithinAsync(Task.WhenAny(resume.Over, ended), ResumeLeft(), outOfTime))
                {
                    return CutOff(command, state);
                }
                // Its resume is over: a moment to end with its own result.
                grace = CutOffGrace;
                continue;
            }
            // A resume that ended just before the grace did gives it that moment too.
            grace = resumeEnded is { } at ? at + CutOffGrace - time.GetUtcNow() : TimeSpan.Zero;
            if (grace <= TimeSpan.Zero || outOfTime.IsCancellationRequested)
            {
                return CutOff(command, state);
            }
        }
        return null;
    }

    /// <summary>
    /// The outcome of a command whose own wait the stop cancelled: what it was recorded with, or, for a retry by request id of a command
    /// still running, what that one comes to.
    /// </summary>
    public async Task<CommandResult> AfterStopAsync(CommandRequest command, NodeState state)
    {
        lock (_cutOffGate)
        {
            if (RecordOf(command) is { } recorded)
            {
                return recorded;
            }
        }
        return EntryOf(command) is { } entry
            ? await AtStopAsync(command, entry.Ended.Task, state) ?? entry.Result ?? CutOff(command, state)
            : CutOff(command, state);
    }

    private async Task<bool> EndsWithinAsync(Task ended, TimeSpan limit, CancellationToken outOfTime)
    {
        if (!ended.IsCompleted && limit > TimeSpan.Zero && !outOfTime.IsCancellationRequested)
        {
            using var over = CancellationTokenSource.CreateLinkedTokenSource(outOfTime);
            // Whole milliseconds, rounded up: a timer cut to none would come back before the limit is over.
            await Task.WhenAny(ended, Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(limit.TotalMilliseconds)), time, over.Token));
            await over.CancelAsync();
        }
        return ended.IsCompleted;
    }

    /// <summary>
    /// What a stopping node does with the commands still running: each gets the time of <see cref="AtStopAsync"/> to end with its own
    /// result, and is then recorded as cut off. None is waited for past that, as a queued one runs on a token the stop does not reach.
    /// </summary>
    /// <param name="outOfTime">The host's shutdown time running out: what is left is recorded at once.</param>
    public async Task CutOffRemainingAsync(NodeState state, CancellationToken outOfTime)
    {
        StopBegan();
        var seen = new HashSet<Entry>();
        var waits = new List<Task>();
        while (true)
        {
            List<Entry> fresh;
            lock (_gate)
            {
                fresh = [.. _running.Where(e => !e.IsStop && seen.Add(e))];
            }
            waits.AddRange(fresh.Select(e => AtStopAsync(e.Request, e.Ended.Task, state, outOfTime)));
            if (waits.Count == 0)
            {
                return;
            }
            var over = await Task.WhenAny(waits);
            waits.Remove(over);
            await over;
        }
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
    /// <param name="onRelease">Run once, when the stop that has it does not happen: what was asked for still needs one. The last asked is kept.</param>
    public bool TryClaimStop(Action? onRelease = null)
    {
        lock (_gate)
        {
            if (_stopping)
            {
                _onRelease = onRelease ?? _onRelease;
                return false;
            }
            _stopping = true;
            return true;
        }
    }

    /// <summary>Gives the stop back: it did not happen, so the node runs on.</summary>
    public void ReleaseStop()
    {
        Action? next;
        lock (_gate)
        {
            _stopping = false;
            (next, _onRelease) = (_onRelease, null);
        }
        if (next is not null)
        {
            // Off the releasing flow, which may still be answering.
            _ = Task.Run(next);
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
