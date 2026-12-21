using System.Collections.Concurrent;
using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A run a session hands to another node (pilot #229): <c>pilot run --node X</c> from a session of this node. This node does not run it. It judges the rules
/// that depend on its owner (X cannot: the owner is no session of X's), hands the line to X as a node-owned job, and keeps a mirror row (<see cref="JobRow.Node"/>)
/// for it, so the owner's wait is counted here (<see cref="OwnJobWait"/>) while no local path runs, recovers, counts or kills the row (<see cref="NodeState.LocalJobs"/>).
/// </summary>
public sealed partial class JobRunner
{
    /// <summary>The fleet, looked at when a mirror row's cancel is sent to its peer; unset, no peer is known and such a cancel says so.</summary>
    public Func<IFleet?>? Fleet { get; set; }

    /// <summary>
    /// Raised once a hand-over has put its mirror row, with the peer's name: <see cref="RemoteJobs"/> follows it at once, not at its next look, and opens that peer's stream
    /// afresh, since one already open may have delivered the new job's rows before the mirror row was put.
    /// </summary>
    public event Action<string>? MirrorHandedOver;

    /// <summary>A mirror row's step from its hand-over until its peer says one: where it went and its id there.</summary>
    public static string HandedStep(string peer, string remoteId) => $"handed to {peer}, which runs it as {remoteId}";

    // Mirror rows being ended by RemoteJobs while their last lines are read: the untold sweep leaves them, so each is told once, with those lines.
    // Each one's task completes once that end is over, whether it ended the row or was cut, so another end of the same row can wait for it.
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _mirrorEnding = new(StringComparer.Ordinal);
    // The last lines read for an ended mirror row whose tell did not go yet (an outage, a throw): the sweep that tells it later has them too.
    private readonly ConcurrentDictionary<string, string[]> _mirrorLast = new(StringComparer.Ordinal);
    // Mirror rows whose cancel was sent to their peer and not refused: a landed flight and an ended owner do not send it twice.
    private readonly ConcurrentDictionary<string, byte> _mirrorCancelSent = new(StringComparer.Ordinal);
    // Cancels sent to peers from the node's own paths (an owner ended, a flight landed); the node's stop waits for them.
    private readonly ConcurrentDictionary<Task, byte> _mirrorCancels = new();

    /// <summary>
    /// <c>run --on-node &lt;peer&gt; …</c>: forwards the rest of the arguments to <paramref name="fleet"/>'s peer as a node-owned <see cref="Verbs.Run"/> and, once it
    /// accepted, puts the mirror row. The result's <see cref="CommandResult.Made"/> is this node's id of the row, and its way names the peer and the id there. The
    /// peer's refusal (a folder it lacks, a timeout over its limit, a line it will not run) is the refusal. Never blocks a thread: the send is awaited.
    /// </summary>
    public async Task<CommandResult> HandOverAsync(CommandRequest command, IFleet? fleet, CancellationToken cancellationToken)
    {
        var args = command.Args ?? [];
        if (args is not [Verbs.PeerArg, { Length: > 0 } named, ..])
        {
            return state.Complete(command, $"{Verbs.PeerArg} takes the peer node's name or endpoint, then the run's arguments");
        }
        var rest = args[2..];
        var flags = RunFlags.Read(rest);
        if (flags.Words.Length < 3)
        {
            return state.Complete(command, "run takes the folder, the timeout in seconds (0 for the default) and the command");
        }
        if (!long.TryParse(flags.Words[1], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return state.Complete(command, $"the timeout is in whole seconds, not {flags.Words[1]}");
        }

        SessionRow? owner = null;
        if (command.Target.StartsWith(Verbs.SessionTargetPrefix, StringComparison.Ordinal))
        {
            var id = command.Target[Verbs.SessionTargetPrefix.Length..];
            owner = state.Sessions().FirstOrDefault(s => s.Id == id);
            if (owner is null)
            {
                return state.Complete(command, $"There is no session {id} to wake with the result");
            }
        }
        else if (command.Target != Verbs.NodeTarget)
        {
            return state.Complete(command, $"run takes a session to wake ({Verbs.SessionTargetPrefix}<id>) or the node, not {command.Target}");
        }

        var peers = fleet?.Peers() ?? [];
        var peer = peers.FirstOrDefault(p => string.Equals(p.Name, named, StringComparison.OrdinalIgnoreCase) || string.Equals(p.Endpoint, named, StringComparison.OrdinalIgnoreCase));
        if (peer is null)
        {
            return state.Complete(command, $"this node does not know a node {named} to hand the run to: pilot connect {named} holds a grant for it (pilot nodes lists the ones it hears)");
        }
        if (!peer.HasGrant)
        {
            return state.Complete(command, $"this node holds no grant for {peer.Name}, so it cannot hand a run to it: pilot connect {peer.Name}");
        }

        // The rules that depend on the owner are judged here, as a local run judges them: on the peer the run is a node's own, and would pass them.
        if (flags.Keep && owner is { Role: SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner or SessionRole.Fixer })
        {
            return state.Complete(command, $"{Verbs.KeepArg}: a kept job outlives its flight: start it from your own session or a terminal");
        }
        var line = ShellLine.JoinForJob([.. flags.Words.Skip(2)]);
        if (flags.WholeSuiteWhy is not null && CheckScope.WholeSuite(line) is { } whole && owner is { Role: SessionRole.Worker or SessionRole.Reviewer or SessionRole.Planner } asker && !LegAllowsWholeSuite(asker))
        {
            return state.Complete(command, $"{CheckScope.Refusal(whole, null)}. A flight's session can't approve its own whole suite: its leg must be planned with {CheckScope.WholeSuiteKey}=<why>, or the owner runs it");
        }

        // Sent as the node's own run: the peer judges the folder, the timeout and the line, and has no session of its own to wake. The request id is the caller's,
        // made the peer's, so a retry of this command after a lost answer does not make a second job there.
        var forwarded = command with
        {
            Target = Verbs.NodeTarget,
            Args = rest,
        };
        // PeerCommands scopes the id to the peer (minting one when the caller gave none) and asks again once by it when the answer is late.
        var outcome = await PeerCommands.SendAsync(peer, forwarded, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case PeerOutcome.NotConnected notConnected:
                return state.Complete(command, $"{peer.Name} could not be reached ({notConnected.Why}): nothing runs there");
            case PeerOutcome.Silent silent:
                return state.Complete(command, TookTheRun(peer.Name, silent.Waited));
            case PeerOutcome.Answered { Result: { Ok: true, Waiting: { Length: > 0 } } }:
                return state.Complete(command, TookTheRun(peer.Name, null));
        }
        var answer = ((PeerOutcome.Answered)outcome).Result;
        if (!answer.Ok || answer.Made is not { Length: > 0 } remoteId)
        {
            return state.Complete(command, answer.Error ?? $"{peer.Name} refused the run");
        }

        var now = time.GetUtcNow();
        var timeout = seconds == 0 ? (flags.Keep ? KeptJob.DefaultTimeout : DefaultTimeout) : TimeSpan.FromSeconds(seconds);
        var jobId = state.NextJobId();
        state.PutJob(new JobRow
        {
            Id = jobId,
            Node = peer.Name,
            RemoteId = remoteId,
            Command = line,
            Cwd = flags.Words[0],
            Owner = owner?.Id,
            OwnerName = owner?.Name,
            Flight = owner?.Flight,
            Leg = owner?.Leg,
            Kind = JobKind.Run,
            State = JobState.Queued,
            Step = HandedStep(peer.Name, remoteId),
            LogPath = "",
            Timeout = timeout,
            StartedAt = now,
            QueuedAt = now,
        });
        MirrorHandedOver?.Invoke(peer.Name);
        return state.Complete(command, null, way: $"runs on {peer.Name} as {remoteId}", made: jobId);
    }

    private static string TookTheRun(string peer, TimeSpan? waited) =>
        $"{peer} took the run and has not answered{(waited is { } w ? $" within {w.TotalSeconds:0} s" : "")}: it may be running it; pilot jobs --node {peer} shows whether it is; a retry of this command by its request id does not run it twice";

    /// <summary>
    /// Puts the end of the mirror row <paramref name="id"/> as its peer reported it (<paramref name="end"/> turns the row as it is now into the ended one) and tells its owner,
    /// once, with the peer's last lines <paramref name="readLast"/> reads first: the row is held from the untold sweep meanwhile, so it is never told without them or twice.
    /// A row that is no longer an open mirror (it ended another way meanwhile) is left. A read that fails tells without the lines; the tell names the command that reads them.
    /// An end that meets another of the same row under way waits for it and takes the row over if that one was cut: a hand-over stops the peer's stream, with the end it was
    /// reading, and the fresh stream's one snapshot may come before that end has let go. Leaving the row to it would leave it open for good, its owner never told.
    /// </summary>
    internal async Task EndMirrorAsync(string id, Func<JobRow, JobRow> end, Func<CancellationToken, Task<string[]>> readLast, CancellationToken cancellationToken)
    {
        bool IsOpen() => state.Jobs().FirstOrDefault(j => j.Id == id) is { IsMirror: true, EndedAt: null };
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        while (_mirrorEnding.GetOrAdd(id, mine) is var under && under != mine)
        {
            if (!IsOpen())
            {
                // Its end is put and only its tell is under way: nothing is left to take over.
                return;
            }
            await under.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        try
        {
            if (!IsOpen())
            {
                return;
            }
            string[] last;
            try
            {
                last = await readLast(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                last = [];
                await Log.WriteLineAsync($"jobs: the last lines of mirror job {id} could not be read from its peer, its owner is told without them: {ex.Message}").ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            JobRow ended;
            lock (_rowLock)
            {
                if (state.Jobs().FirstOrDefault(j => j.Id == id) is not { IsMirror: true, EndedAt: null } current)
                {
                    return;
                }
                ended = end(current);
                state.PutJob(ended);
            }
            _mirrorLast[id] = last;
            await TellAsync(ended, cancellationToken, last).ConfigureAwait(false);
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is { Told: true })
            {
                _mirrorLast.TryRemove(id, out _);
            }
        }
        finally
        {
            // Removed before it is said to be over, so one that waited finds the row free.
            _mirrorEnding.TryRemove(id, out _);
            mine.TrySetResult();
        }
    }

    /// <summary>Changes the open mirror row <paramref name="id"/> as its peer says its job stands, under the row lock so it never undoes an end put meanwhile; a row that is not an open mirror is left.</summary>
    internal void UpdateMirror(string id, Func<JobRow, JobRow> change)
    {
        lock (_rowLock)
        {
            if (state.Jobs().FirstOrDefault(j => j.Id == id) is { IsMirror: true, EndedAt: null } current && change(current) is var changed && changed != current)
            {
                state.PutJob(changed);
            }
        }
    }

    private IFleetPeer? PeerOf(string node) => Fleet?.Invoke()?.Peers().FirstOrDefault(p => string.Equals(p.Name, node, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Sends the cancel of the mirror row <paramref name="mirror"/> to its peer, which ends the job there; the row ends when the peer says it did (<see cref="RemoteJobs"/> follows it).
    /// Null when the peer took it, else why not (no grant for it, it refused, it did not answer): the row is left as it is, and the job may still run there.
    /// </summary>
    internal async Task<string?> CancelMirrorAsync(JobRow mirror, string who, CancellationToken cancellationToken)
    {
        if (mirror.EndedAt is not null)
        {
            return $"job {mirror.Id} is not running";
        }
        if (mirror is not { Node: { } node, RemoteId: { } remoteId })
        {
            return $"job {mirror.Id} is no mirror row";
        }
        var peer = PeerOf(node);
        if (peer is null || !peer.HasGrant)
        {
            return $"job {mirror.Id} runs on {node} (as {remoteId} there), and this node holds no grant for {node}, so it cannot cancel it: pilot connect {node}, then pilot job {remoteId} cancel --node {node}";
        }
        CommandResult answer;
        try
        {
            answer = await peer.CancelJobAsync(remoteId, who, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or System.Net.WebSockets.WebSocketException)
        {
            return $"{node} did not answer the cancel of job {mirror.Id} ({remoteId} there): {ex.Message}. The row is left as it is and the job may still run there";
        }
        return answer.Ok ? null : $"{node} refused the cancel of job {mirror.Id} ({remoteId} there): {answer.Error ?? "no reason given"}. The row is left as it is";
    }

    /// <summary>
    /// <see cref="Cancel"/> for a command that may name a mirror row: the cancel goes to the row's peer and says so; any other job is cancelled as ever. A refusal or an
    /// unreachable peer leaves the row as it is and says why.
    /// </summary>
    public async Task<CommandResult> CancelAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var id = command.Target.StartsWith(Verbs.JobTargetPrefix, StringComparison.Ordinal) ? command.Target[Verbs.JobTargetPrefix.Length..] : command.Target;
        if (state.Jobs().FirstOrDefault(j => j.Id == id) is not { IsMirror: true } mirror)
        {
            return Cancel(command);
        }
        var error = await CancelMirrorAsync(mirror, command.Who, cancellationToken).ConfigureAwait(false);
        if (error is null)
        {
            _mirrorCancelSent[mirror.Id] = 0;
        }
        return state.Complete(command, error, way: error is null ? $"asked {mirror.Node} to cancel {mirror.RemoteId}; job {mirror.Id} ends when it says the job did" : null);
    }

    /// <summary>
    /// Sends the cancels of <paramref name="mirrors"/> (open mirror rows an owner's end or a landed flight left) to their peers, so nothing runs on another node for a session that is gone.
    /// Each is sent once, in the background; a failure is written to the node's log and the row is left. Returns how many are being sent.
    /// </summary>
    private int ForwardMirrorCancels(IEnumerable<JobRow> mirrors, string who)
    {
        var count = 0;
        foreach (var mirror in mirrors.Where(j => j is { IsMirror: true, EndedAt: null }).ToList())
        {
            if (!_mirrorCancelSent.TryAdd(mirror.Id, 0))
            {
                continue;
            }
            count++;
            var send = Task.Run(async () =>
            {
                string? error;
                try
                {
                    error = await CancelMirrorAsync(mirror, who, _stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
                {
                    _mirrorCancelSent.TryRemove(mirror.Id, out _);
                    return;
                }
                if (error is not null)
                {
                    _mirrorCancelSent.TryRemove(mirror.Id, out _);
                    await Log.WriteLineAsync($"jobs: the cancel of mirror job {mirror.Id} was not delivered: {error}").ConfigureAwait(false);
                }
            }, CancellationToken.None);
            _mirrorCancels[send] = 0;
            _ = send.ContinueWith(done => _mirrorCancels.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        return count;
    }

    /// <summary>Completes once every cancel sent to a peer so far has been answered or has failed: what a test waits on, and the node's stop.</summary>
    internal Task MirrorCancelsSent() => Task.WhenAll(_mirrorCancels.Keys);

    /// <summary>
    /// The leading flags of a run's arguments, read as <see cref="Run"/> reads them (this one only needs what the owner's rules and the mirror row say), and
    /// what follows them: the folder, the timeout in seconds and the command's words.
    /// </summary>
    private readonly record struct RunFlags(string[] Words, string? WholeSuiteWhy, bool Keep)
    {
        internal static RunFlags Read(string[] args)
        {
            string? why = null;
            var keep = false;
            var at = 0;
            while (at < args.Length)
            {
                var arg = args[at];
                if (arg is Verbs.FailFastArg or Verbs.GuiArg or Verbs.AloneArg or Verbs.LocalArg)
                {
                    at++;
                }
                else if (arg == Verbs.KeepArg)
                {
                    keep = true;
                    at++;
                }
                else if (arg is Verbs.WholeSuiteArg or Verbs.RestartIfArg or Verbs.RestartsArg or Verbs.StopFileArg or Verbs.WakeWhenArg or Verbs.WakeFileArg && at + 1 < args.Length)
                {
                    if (arg == Verbs.WholeSuiteArg && args[at + 1].Trim().Length > 0)
                    {
                        why = args[at + 1].Trim();
                    }
                    at += 2;
                }
                else
                {
                    break;
                }
            }
            return new RunFlags(args[at..], why, keep);
        }
    }
}
