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
        var line = ShellLine.Join([.. flags.Words.Skip(2)], OperatingSystem.IsWindows());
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
            RequestId = command.RequestId is { Length: > 0 } requestId ? $"{requestId}@{peer.Name}" : null,
        };
        CommandResult answer;
        try
        {
            answer = await peer.SendAsync(forwarded, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or IOException or System.Net.WebSockets.WebSocketException)
        {
            return state.Complete(command, $"{peer.Name} did not take the run: {ex.Message}. Nothing is known to be running there; a retry of this command by its request id does not run it twice");
        }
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
            Step = $"handed to {peer.Name}, which runs it as {remoteId}",
            LogPath = "",
            Timeout = timeout,
            StartedAt = now,
            QueuedAt = now,
        });
        return state.Complete(command, null, way: $"runs on {peer.Name} as {remoteId}", made: jobId);
    }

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
