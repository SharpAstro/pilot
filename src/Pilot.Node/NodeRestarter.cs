using System.Diagnostics;
using Node.Lib.Processes;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Restarts the node to run with what changed under it (a saved setting): it starts a new <c>pilot-node</c> with its own
/// arguments and <c>--after &lt;its pid&gt;</c>, and stops; the new one waits for it to exit and takes the socket, as a
/// self-update's successor does. At once, whatever jobs run or wait: a job runs detached from the node and the next node
/// follows it again, so a restart says how many carry on instead of waiting for them. Only the commands running are waited
/// for, 2 minutes at most (<see cref="RunningCommands"/>): the restart then answers at once and happens off the reply. Under a systemd unit it starts no
/// successor: the node only stops, and the unit's <c>Restart=always</c> starts it again on the binaries now in place.
/// </summary>
public sealed class NodeRestarter(IHostApplicationLifetime lifetime, ILogger<NodeRestarter> logger, RunningCommands? running = null, NodeState? state = null)
{
    /// <summary>The kind of the card a restart raises when its successor does not start after the reply has gone.</summary>
    public const string FailedKind = "restart-failed";

    /// <summary>What the second of two stops is told.</summary>
    public const string AlreadyRestarting = "the node is restarting already";

    /// <summary>The run record a restart gives its reason to; null gives a restart no record (the node registers its own).</summary>
    internal NodeExitRecord? Exit { get; set; }

    /// <summary>The binary a successor is started from: this process's own.</summary>
    public string NodePath { get; init; } = Environment.ProcessPath ?? "";

    /// <summary>Starts the successor; false if it did not start. A test replaces it.</summary>
    public Func<string, bool> StartSuccessor { get; init; } = Start;

    /// <summary>Whether the node's unit restarts it, so no successor is started. A test replaces it.</summary>
    public Func<string, bool> RestartedBySystemd { get; init; } = UnderSystemdUnit;

    /// <summary>
    /// The node runs as <paramref name="nodePath"/> as the main process of a systemd unit (see <see cref="IsUnitMainProcess()"/>,
    /// and it is pilot-node): the unit restarts it when it exits, whatever the exit code but those in
    /// <c>RestartPreventExitStatus</c>, so a clean stop is a restart and a successor would only fight the unit for the socket.
    /// </summary>
    public static bool UnderSystemdUnit(string nodePath) => IsNode(nodePath) && IsUnitMainProcess();

    /// <summary>
    /// A test's answer to <see cref="IsUnitMainProcess()"/>, in place of the real process's; null reads the process. It holds
    /// for the flow that set it only: a static one leaked into a restart test running beside it on Linux CI, which then
    /// read "under systemd" and started no successor.
    /// </summary>
    internal static bool? UnitMainProcessOverride
    {
        get => UnitMainProcessOverrideFlow.Value;
        set => UnitMainProcessOverrideFlow.Value = value;
    }

    private static readonly AsyncLocal<bool?> UnitMainProcessOverrideFlow = new();

    /// <summary>
    /// This process is the main process of a systemd service. <c>INVOCATION_ID</c> alone is not enough: every child inherits it,
    /// so a node started from a job of a systemd node sees it, and would stop on a restart with nothing to bring it back.
    /// </summary>
    internal static bool IsUnitMainProcess() => UnitMainProcessOverride ?? IsUnitMainProcess(
        Environment.GetEnvironmentVariable("INVOCATION_ID"), OwnProcess.Cgroup(),
        Environment.GetEnvironmentVariable("SYSTEMD_EXEC_PID"), Environment.ProcessId);

    /// <summary>
    /// The pure rule: an invocation id; a cgroup whose last segment is a <c>.service</c> (a job's scope or a login session is not);
    /// and, where systemd gives <c>SYSTEMD_EXEC_PID</c>, that it is this process's pid, not an ancestor's inherited copy.
    /// </summary>
    internal static bool IsUnitMainProcess(string? invocationId, string? cgroup, string? execPid, int pid)
    {
        if (string.IsNullOrEmpty(invocationId) || string.IsNullOrWhiteSpace(cgroup))
        {
            return false;
        }
        var lines = cgroup.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var line = lines.FirstOrDefault(l => l.StartsWith("0::", StringComparison.Ordinal)) ?? lines[^1];
        var path = line[(line.LastIndexOf(':') + 1)..].TrimEnd('/');
        if (!path[(path.LastIndexOf('/') + 1)..].EndsWith(".service", StringComparison.Ordinal))
        {
            return false;
        }
        return string.IsNullOrEmpty(execPid) || execPid == pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// What became of a restart: <paramref name="Refused"/> says why it cannot; <paramref name="After"/> what it waits for first
    /// (<c>once create-flight repo is done, 2 minutes at most</c>); <paramref name="Already"/> that another stop is under way.
    /// With none of them the node is stopping.
    /// </summary>
    public sealed record Outcome(string? Refused = null, string? After = null, bool Already = false);

    /// <summary>
    /// Restarts the node for <paramref name="why"/>, a saved setting. With another stop under way that one applies it; should that stop
    /// not happen after all (an update that could not go in), this restart is made then.
    /// </summary>
    public Outcome Request(string why) => RequestSaved(why, () => RequestAfterFailedStop(why));

    private Outcome RequestSaved(string why, Action? ifOtherStopFails) => Restart(why,
        $"saved; it applies at the node's next start ({Path.GetFileName(NodePath)} is not pilot-node, so it does not restart itself)",
        $"saved, but {NodePath} did not start; it applies at the node's next start",
        null, ifOtherStopFails);

    private void RequestAfterFailedStop(string why)
    {
        logger.LogInformation("restart: for {Why}, as the stop it was left to did not happen", why);
        // Its command was answered long ago, so a refusal is a card. Asked once: a stop that has begun meanwhile applies it.
        if (RequestSaved(why, null).Refused is { } refused)
        {
            RaiseFailed($"A restart for {why} was left to another stop, which did not happen: {refused}.");
        }
    }

    private void RaiseFailed(string detail) =>
        state?.RaiseCard(CardBin.Ring, FailedKind, Verbs.NodeTarget, $"the node did not restart: {NodePath} did not start", detail,
            [new CardChoice { Label = "Restart the node again", Verb = Verbs.RestartNode, Target = Verbs.NodeTarget }]);

    /// <summary>
    /// Restarts the node because someone asked (<c>pilot node restart</c>): as <see cref="Request"/>, but the refusals say
    /// nothing was saved. <paramref name="beforeStop"/> runs once the successor has started and before this node stops, so what
    /// it records is there for the next node.
    /// </summary>
    public Outcome Restart(string why, Action? beforeStop = null) => Restart(why,
        $"the node did not restart: {Path.GetFileName(NodePath)} is not pilot-node, so it cannot start a successor of itself",
        $"the node did not restart: {NodePath} did not start, so this node runs on",
        beforeStop);

    private Outcome Restart(string why, string notNode, string notStarted, Action? beforeStop, Action? ifOtherStopFails = null)
    {
        if (!IsNode(NodePath))
        {
            return new(Refused: notNode);
        }
        if (running is null)
        {
            return HandOver(why, beforeStop) ? new() : new(Refused: notStarted);
        }
        if (!running.TryClaimStop(ifOtherStopFails))
        {
            return new(Already: true);
        }
        if (running.Waiting() is { } waiting)
        {
            _ = HandOverWhenDoneAsync(running, why, beforeStop);
            return new(After: $"once {waiting} is done, {running.LimitWords}");
        }
        if (HandOver(why, beforeStop))
        {
            return new();
        }
        running.ReleaseStop();
        return new(Refused: notStarted);
    }

    // Starts the successor and stops this node; false, and nothing stopped, if it did not start.
    private bool HandOver(string why, Action? beforeStop)
    {
        // A clean stop (exit 0) is one Restart=always restarts: the unit starts the node again after RestartSec.
        if (!RestartedBySystemd(NodePath) && !StartSuccessor(NodePath))
        {
            return false;
        }
        logger.LogInformation("restart: for {Why}", why);
        Exit?.Planned($"restart: {why}");
        // An earlier restart's card that says it did not start is answered by this one, whichever way it was asked for.
        state?.CloseCardsAbout(Verbs.NodeTarget, $"restarted for {why}", FailedKind);
        beforeStop?.Invoke();
        lifetime.StopApplication();
        return true;
    }

    // The restart of a command that has been answered already: a successor that does not start is a card, as there is no reply left to say it.
    private async Task HandOverWhenDoneAsync(RunningCommands commands, string why, Action? beforeStop)
    {
        // Off the reply, whatever has ended meanwhile.
        await Task.Yield();
        try
        {
            await commands.WaitAsync($"restart: for {why}", lifetime.ApplicationStopping);
            if (HandOver(why, beforeStop))
            {
                return;
            }
            commands.ReleaseStop();
            RaiseFailed($"The restart for {why} waited for the running commands, and then the new node did not start. This node runs on until it is restarted.");
            logger.LogWarning("restart: {Node} did not start, so this node runs on", NodePath);
        }
        catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // The node is stopping for something else.
        }
        catch (Exception ex)
        {
            commands.ReleaseStop();
            logger.LogError(ex, "restart: for {Why} failed; this node runs on", why);
        }
    }

    /// <summary>The jobs running or waiting their turn, in words, or null when there are none: the next node carries them on.</summary>
    public static string? JobsCarryOn(NodeState state)
    {
        var jobs = state.LocalJobs().Count(j => j.State is JobState.Running or JobState.Queued);
        return jobs == 0 ? null : $"{jobs} job{(jobs == 1 ? " carries" : "s carry")} on";
    }

    internal static bool IsNode(string path) =>
        string.Equals(Path.GetFileNameWithoutExtension(path), "pilot-node", StringComparison.OrdinalIgnoreCase);

    /// <summary>Starts <paramref name="node"/> windowless with this node's own arguments, to take over once it exits.</summary>
    public static bool Start(string node)
    {
        try
        {
            var start = new ProcessStartInfo(node)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = PathFolder.Of(node),
            };
            start.ArgumentList.Add(NodeCommandLine.AfterOption);
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // This node's own arguments, less an --after it was started with.
            var own = Environment.GetCommandLineArgs().Skip(1).ToList();
            for (var i = 0; i < own.Count; i++)
            {
                if (own[i] == NodeCommandLine.AfterOption)
                {
                    i++;
                    continue;
                }
                start.ArgumentList.Add(own[i]);
            }
            using var process = Process.Start(start);
            // The successor keeps this node's number taken while it runs (#2299).
            StarterNumber.KeepIn(process);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}
