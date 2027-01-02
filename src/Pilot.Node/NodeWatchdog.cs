using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>How the watchdog starts a node again: what it tells the node about the gap (<see cref="NodeWatchdog.Variable"/>).</summary>
/// <param name="SecondsDown">How long no node answered before this start; 0 for the first start.</param>
/// <param name="PreviousExit">The exit code the dead node was seen to leave; null when none was seen (a first start, or a code the OS would not give).</param>
/// <param name="FastDeaths">How many nodes died within <see cref="NodeWatchdog.FastWindow"/> up to this start.</param>
internal sealed record WatchdogStart(int SecondsDown, int? PreviousExit, int FastDeaths);

/// <summary>What the watchdog needs from the machine: a seam, so a test runs it on a fake process table, a fake starter and a fake clock.</summary>
internal interface IWatchdogHost
{
    /// <summary>The pid of the node answering on the socket; null when none does.</summary>
    Task<int?> AnsweringPidAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Waits on the process <paramref name="pid"/> itself (its exit handle, never a loop that polls) for at most <paramref name="max"/>.
    /// Null when it still ran after that; else its exit code (null inside the result: it ended and the code could not be read).
    /// </summary>
    Task<WatchdogExit?> WaitForExitAsync(int pid, TimeSpan max, CancellationToken cancellationToken);

    /// <summary>
    /// Looks at what runs below the node <paramref name="nodePid"/> and holds it, so that after the node's end <see cref="EndedWith"/> can say what
    /// ended with it (#2299). The watchdog calls it before each wait on the node, so a look is at most <see cref="NodeWatchdog.EntryCheck"/> old.
    /// Throws nothing.
    /// </summary>
    void LookBelow(int nodePid)
    {
    }

    /// <summary>
    /// The programs of the last look that ended with <paramref name="code"/>, as a reader knows them, direct children of the node first; none for
    /// 0 or an unknown code. Called once for each end of a node: it lets go of what the look held. Throws nothing.
    /// </summary>
    IReadOnlyList<string> EndedWith(int? code) => [];

    /// <summary>Starts the node outside the watchdog's own job and process group; its pid, or null when it did not start.</summary>
    int? StartNode(WatchdogStart how);

    /// <summary>Whether the logon entry is still there: <c>pilot-node autostart remove</c> ends the watchdog.</summary>
    bool StillWanted();

    /// <summary>Says a line: the node's start log.</summary>
    void Say(string line);
}

/// <summary>The end of a watched process.</summary>
internal sealed record WatchdogExit(int? Code);

/// <summary>A program below the node, held open from a look until the next one or the node's end.</summary>
internal interface IHeldProgram : IDisposable
{
    /// <summary>What it ended with; null while it runs or when that cannot be read.</summary>
    int? ExitCode { get; }
}

/// <summary>
/// <c>pilot-node watchdog -- &lt;node options&gt;</c> (#1377): what the Windows Run entry starts, so a node that dies outside an update or a restart
/// is back within a minute, as systemd's <c>Restart=always</c> does on Linux. It keeps no state of its own: it finds the node by what answers on
/// the socket, waits on that process's exit handle, and when it ends gives a successor (an update, a restart, <c>--after</c>) a bounded grace
/// to answer before it starts the node again. A start refused with <see cref="NodeExitCodes.AlreadyRunning"/> means another node holds the
/// socket: the watchdog follows that node once it answers, and while none does it tries a start again on a timer. Only
/// <see cref="NodeExitCodes.StoreTooNew"/> ends the watchdog (a retry would only be refused again); repeated fast deaths wait longer between
/// starts, and the started node raises a card.
/// Every wait is a handle or a timer on the <see cref="TimeProvider"/> with a deadline, and the loop ends with its token or its entry.
/// </summary>
internal sealed class NodeWatchdog(IWatchdogHost host, TimeProvider time)
{
    /// <summary>The environment variable a restarted node reads: <c>down=&lt;seconds&gt;;exit=&lt;code or ?&gt;;fast=&lt;n&gt;</c>.</summary>
    public const string Variable = "PILOT_WATCHDOG";

    /// <summary>How long a successor of a planned end has to answer on the socket before the node is started again.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(30);

    /// <summary>How often the grace asks the socket.</summary>
    public static readonly TimeSpan GraceStep = TimeSpan.FromSeconds(1);

    /// <summary>How long one wait on the node lasts before the entry is looked at again (a timer's wake, not a poll of the node).</summary>
    public static readonly TimeSpan EntryCheck = TimeSpan.FromMinutes(1);

    /// <summary>Deaths this close together are fast ones.</summary>
    public static readonly TimeSpan FastWindow = TimeSpan.FromMinutes(5);

    /// <summary>This many fast deaths put the watchdog on its back-off.</summary>
    public const int FastDeathLimit = 3;

    /// <summary>How long the back-off waits before it starts the node again.</summary>
    public static readonly TimeSpan Backoff = TimeSpan.FromMinutes(5);

    /// <summary>How long after a start that did not happen the next is tried.</summary>
    public static readonly TimeSpan RetryAfterFailedStart = TimeSpan.FromSeconds(30);

    /// <summary>128 + 15: what Git Bash's <c>kill</c> and <c>timeout</c> leave on every process of a tree they end (#2299).</summary>
    public const int EndedByGitBash = 143;

    /// <summary>The most programs one line names; the rest are a number.</summary>
    public const int NamedLimit = 8;

    /// <summary>What an exit code says about how a process ended; null for one that says nothing. The one place for it.</summary>
    public static string? SaidOfExit(int? code) =>
        code == EndedByGitBash ? "128 + 15: what Git Bash's kill and timeout leave on every process of a tree they end" : null;

    private readonly List<DateTimeOffset> _deaths = [];

    /// <summary>Runs until the token ends, the entry is gone, or the node says it must not be restarted; returns the watchdog's own exit code.</summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        int? current = null;
        DateTimeOffset? downSince = null;
        int? lastExit = null;
        // Whether the socket was asked with no wait since: then the start does not ask again (with no time passed, a second ask only repeats the first).
        var askedJustNow = true;
        try
        {
            current = await AskAsync(cancellationToken);
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!host.StillWanted())
                {
                    host.Say("watchdog: the logon entry is gone, so the watchdog ends");
                    return NodeExitCodes.Stopped;
                }
                if (current is null)
                {
                    if (await StartAsync(downSince, lastExit, askedJustNow, cancellationToken) is not { } started)
                    {
                        // A start that returns nothing waited first (the back-off or the retry delay), so the next one asks again.
                        askedJustNow = false;
                        continue;
                    }
                    current = started;
                    downSince = null;
                }
                var exit = await WaitAsync(current.Value, cancellationToken);
                if (exit is null)
                {
                    host.Say("watchdog: the logon entry is gone, so the watchdog ends");
                    return NodeExitCodes.Stopped;
                }
                var diedAt = time.GetUtcNow();
                lastExit = exit.Code;
                // Asked for every end, whatever its code: this also lets go of what the last look held.
                var endedWith = host.EndedWith(exit.Code);
                if (exit.Code is NodeExitCodes.StoreTooNew)
                {
                    host.Say($"watchdog: the node ended with exit code {exit.Code} (the store is a newer node's), which is not retried; the watchdog ends");
                    return exit.Code.Value;
                }
                if (exit.Code is NodeExitCodes.AlreadyRunning)
                {
                    // A refused start, not a death: a node held the socket up to now, so the gap counts from here and no earlier code is the
                    // last node's. Nothing is added to the fast deaths.
                    downSince = diedAt;
                    lastExit = null;
                    host.Say($"watchdog: another node holds the socket (pid {current} ended with exit code {exit.Code}); waiting up to {(int)Grace.TotalSeconds} s for it to answer");
                    if (await SuccessorAsync(diedAt, cancellationToken) is { } holder)
                    {
                        host.Say($"watchdog: a node answers as pid {holder}; following it");
                        current = holder;
                        downSince = null;
                        continue;
                    }
                    host.Say($"watchdog: no node answers; trying a start again in {(int)RetryAfterFailedStart.TotalSeconds} s");
                    await Task.Delay(RetryAfterFailedStart, time, cancellationToken);
                    current = null;
                    // Time has passed, so the start asks the socket first; the start itself then probes the lock.
                    askedJustNow = false;
                    continue;
                }
                var says = SaidOfExit(exit.Code) is { } meaning ? $" ({meaning}); {EndedWithSaid(endedWith)}" : "";
                host.Say($"watchdog: the node (pid {current}) ended with exit code {exit.Code?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}{says}; waiting up to {(int)Grace.TotalSeconds} s for a successor");
                if (await SuccessorAsync(diedAt, cancellationToken) is { } successor)
                {
                    host.Say($"watchdog: a node answers as pid {successor}; following it");
                    current = successor;
                    continue;
                }
                downSince = diedAt;
                _deaths.Add(diedAt);
                current = null;
                // The grace asked up to its deadline and nothing answered: the start goes on from that ask.
                askedJustNow = true;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The watchdog's owner ended (logoff, a stop): nothing more to watch.
        }
        return NodeExitCodes.Stopped;
    }

    // The node's exit, or null once the entry is gone; a timer wakes the wait every EntryCheck to look at the entry.
    private async Task<WatchdogExit?> WaitAsync(int pid, CancellationToken cancellationToken)
    {
        while (true)
        {
            host.LookBelow(pid);
            if (await host.WaitForExitAsync(pid, EntryCheck, cancellationToken) is { } exit)
            {
                return exit;
            }
            if (!host.StillWanted())
            {
                return null;
            }
        }
    }

    private static string EndedWithSaid(IReadOnlyList<string> names) =>
        names.Count == 0 ? "no program below it was seen to end with the same code"
        : $"ended with it: {string.Join(", ", names.Take(NamedLimit))}{(names.Count > NamedLimit ? $" and {names.Count - NamedLimit} more" : "")}";

    // A node answering on the socket within the grace; null when none did.
    private async Task<int?> SuccessorAsync(DateTimeOffset diedAt, CancellationToken cancellationToken)
    {
        var deadline = diedAt + Grace;
        while (true)
        {
            if (await AskAsync(cancellationToken) is { } pid)
            {
                return pid;
            }
            if (time.GetUtcNow() >= deadline)
            {
                return null;
            }
            await Task.Delay(GraceStep, time, cancellationToken);
        }
    }

    // Who answers on the socket. An ask cancelled by anything but the watchdog's own stop (a time limit of its own) is no answer, and ends nothing.
    private async Task<int?> AskAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await host.AnsweringPidAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    // Starts the node (after the back-off when it keeps dying); its pid, or null when it did not start and the next try is waited for.
    // askedJustNow: the caller asked the socket with no wait since and nothing answered, so only a wait here makes a new ask worth its cost.
    private async Task<int?> StartAsync(DateTimeOffset? downSince, int? lastExit, bool askedJustNow, CancellationToken cancellationToken)
    {
        _deaths.RemoveAll(d => time.GetUtcNow() - d > FastWindow);
        var waited = false;
        if (_deaths.Count >= FastDeathLimit)
        {
            host.Say($"watchdog: {_deaths.Count} nodes died within {(int)FastWindow.TotalMinutes} min; waiting {(int)Backoff.TotalMinutes} min before starting it again");
            await Task.Delay(Backoff, time, cancellationToken);
            waited = true;
            if (!host.StillWanted())
            {
                return null;
            }
        }
        // A node a person started during a wait (the back-off here, or the retry delay after a start that did not happen) answers by now:
        // follow it rather than start a second, which would only be refused with AlreadyRunning. Right after an ask, nothing has changed.
        if ((waited || !askedJustNow) && await AskAsync(cancellationToken) is { } already)
        {
            host.Say($"watchdog: a node answers as pid {already}; following it");
            return already;
        }
        var down = downSince is { } since ? (int)Math.Max(0, (time.GetUtcNow() - since).TotalSeconds) : 0;
        var pid = host.StartNode(new WatchdogStart(down, lastExit, _deaths.Count));
        if (pid is null)
        {
            host.Say($"watchdog: the node could not be started; trying again in {(int)RetryAfterFailedStart.TotalSeconds} s");
            _deaths.Add(time.GetUtcNow());
            await Task.Delay(RetryAfterFailedStart, time, cancellationToken);
            return null;
        }
        var previous = lastExit?.ToString(CultureInfo.InvariantCulture) ?? "unknown";
        if (SaidOfExit(lastExit) is { } meaning)
        {
            previous += $": {meaning}";
        }
        host.Say(downSince is null ? $"watchdog: started the node as pid {pid}" : $"watchdog: restarted the node as pid {pid} after {down} s down (previous exit code {previous})");
        return pid;
    }

    /// <summary>The value <see cref="Variable"/> carries for <paramref name="how"/>; null for a first start, which has nothing to say.</summary>
    public static string? Encode(WatchdogStart how) =>
        how.SecondsDown == 0 && how.PreviousExit is null && how.FastDeaths == 0
            ? null
            : $"down={how.SecondsDown.ToString(CultureInfo.InvariantCulture)};exit={how.PreviousExit?.ToString(CultureInfo.InvariantCulture) ?? "?"};fast={how.FastDeaths.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Reads a <see cref="Variable"/> value back; null when it is absent or not one.</summary>
    public static WatchdogStart? Decode(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        int? Field(string name)
        {
            foreach (var part in value.Split(';'))
            {
                if (part.StartsWith(name + "=", StringComparison.Ordinal) && int.TryParse(part[(name.Length + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                {
                    return n;
                }
            }
            return null;
        }
        return Field("down") is { } down ? new WatchdogStart(down, Field("exit"), Field("fast") ?? 0) : null;
    }

    /// <summary>The words the run record says a restarted node was started with: "restarted by the watchdog after N s".</summary>
    public static string? Said(WatchdogStart? how) => how is null ? null
        : $"restarted by the watchdog after {how.SecondsDown.ToString(CultureInfo.InvariantCulture)} s (the previous node's exit code: {how.PreviousExit?.ToString(CultureInfo.InvariantCulture) ?? "unknown"}, {how.FastDeaths.ToString(CultureInfo.InvariantCulture)} fast deaths in {(int)FastWindow.TotalMinutes} min)";
}

/// <summary>The command <c>pilot-node watchdog</c> runs: the real host under <see cref="NodeWatchdog"/>.</summary>
internal static class WatchdogCommand
{
    public static async Task<int> RunAsync(string nodePath, IReadOnlyList<string> nodeArgs, string socketPath, string dataFolder, CancellationToken cancellationToken)
    {
        // Where the Run value is the entry (Windows), its removal ends the watchdog; elsewhere nothing but the token does.
        var host = new RealWatchdogHost(nodePath, nodeArgs, socketPath, dataFolder, () => !OperatingSystem.IsWindows() || Autostart.Entry() is not null);
        if (OperatingSystem.IsWindows() && WatchdogCut.StartAgain(Environment.ProcessPath, Environment.GetCommandLineArgs(), StarterNumber.OwnParentPid(),
                (program, args) => BreakawayStart.TryStart(program, args, out var pid) ? pid : null) is { } again)
        {
            host.Say($"watchdog: pid {Environment.ProcessId} started itself again as pid {again} and ends, so that nothing above it can end the new one by its parent number");
            return 0;
        }
        // Where that was not possible, whatever started the watchdog keeps its number while it runs (#2299).
        StarterNumber.KeepOwnParent();
        host.Say($"watchdog: started as pid {Environment.ProcessId} for {nodePath} {string.Join(' ', nodeArgs)}");
        var exit = await new NodeWatchdog(host, TimeProvider.System).RunAsync(cancellationToken);
        host.Say($"watchdog: ended with exit code {exit}");
        return exit;
    }
}

/// <summary>
/// Cuts the watchdog loose from what started it (#2299). The logon entry runs it under <c>conhost</c>, whose own starter may have ended and
/// freed its number: a program under Git Bash's <c>timeout</c> that got the number would take <c>conhost</c>, the watchdog, the node and its
/// jobs with it, and holding the watchdog's parent does not reach that far up. So the watchdog starts itself once more and ends. The new one's
/// parent is then a process that has ended, whose number the new one holds (<see cref="BreakawayStart"/>), so no walk by parent number gets to it.
/// </summary>
internal static class WatchdogCut
{
    /// <summary>The environment variable that tells the new watchdog who started it, so that it does not start itself again.</summary>
    public const string Variable = "PILOT_WATCHDOG_CUT";

    /// <summary>
    /// Starts this watchdog again through <paramref name="start"/> and returns the new one's pid, for the caller to end. Null when the caller goes on
    /// as the watchdog: it is the one started so, or the start did not work. <paramref name="commandLine"/> is
    /// <see cref="Environment.GetCommandLineArgs"/>, whose first word is the program; the <c>dotnet</c> host keeps it, as it needs the dll.
    /// </summary>
    public static int? StartAgain(string? program, IReadOnlyList<string> commandLine, int? parentPid, Func<string, IReadOnlyList<string>, int?> start)
    {
        var from = Environment.GetEnvironmentVariable(Variable);
        // Neither the node nor anything it starts inherits it.
        Environment.SetEnvironmentVariable(Variable, null);
        // Only the parent's own number counts: one left over from anywhere else cuts again. With the parent's number unreadable the word is
        // believed, or each new watchdog would start the next and none would watch the node.
        if (program is null || (from is not null && (parentPid is not { } parent || from == parent.ToString(CultureInfo.InvariantCulture))))
        {
            return null;
        }
        Environment.SetEnvironmentVariable(Variable, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        try
        {
            var underDotnet = Path.GetFileNameWithoutExtension(program).Equals("dotnet", StringComparison.OrdinalIgnoreCase);
            return start(program, [.. commandLine.Skip(underDotnet ? 0 : 1)]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Variable, null);
        }
    }
}

/// <summary>The real machine under the watchdog: the socket for who answers, process handles to wait on, a breakaway start of the node.</summary>
internal class RealWatchdogHost(string nodePath, IReadOnlyList<string> nodeArgs, string socketPath, string dataFolder, Func<bool> entryPresent) : IWatchdogHost
{
    private readonly Dictionary<int, Process> _started = [];

    // The last look below the node: what it held, whose it was, and the walk that remembers a program whose parent has ended since.
    private readonly List<(IHeldProgram Program, string Name)> _below = [];
    private JobTree? _tree;
    private int _lookedAt;

    /// <summary>The OS's process table the look below the node reads; a test puts its own.</summary>
    public IProcessTable Processes { get; init; } = OsProcessTable.Instance;

    /// <summary>How long one ask of the socket may take: a node that accepts and never answers must not hold the watchdog.</summary>
    public TimeSpan AskBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The clock <see cref="AskBudget"/> runs on; a test moves its own.</summary>
    public TimeProvider Time { get; init; } = TimeProvider.System;

    public virtual async Task<int?> AnsweringPidAsync(CancellationToken cancellationToken)
    {
        using var budget = new CancellationTokenSource(AskBudget, Time);
        using var ask = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            return await AskNodeAsync(ask.Token);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>The ask itself, over the socket; a test answers it, or never does.</summary>
    protected virtual async Task<int?> AskNodeAsync(CancellationToken cancellationToken)
    {
        if (!await NodeSocket.IsListeningAsync(socketPath, cancellationToken))
        {
            return null;
        }
        using var client = new NodeClient(socketPath);
        return (await client.GetNodeAsync(cancellationToken)).ProcessId;
    }

    public async Task<WatchdogExit?> WaitForExitAsync(int pid, TimeSpan max, CancellationToken cancellationToken)
    {
        if (!_started.TryGetValue(pid, out var process))
        {
            try
            {
                process = Process.GetProcessById(pid);
                _started[pid] = process;
            }
            catch (ArgumentException)
            {
                return new WatchdogExit(null);
            }
        }
        // The watched node is waited for, never ended here: a deadline just means it still runs.
        if (!await ProcessContainment.WaitForExitAsync(process, max, TimeProvider.System, cancellationToken, killTree: false))
        {
            return null;
        }
        _started.Remove(pid);
        try
        {
            var code = process.ExitCode;
            process.Dispose();
            return new WatchdogExit(code);
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            process.Dispose();
            return new WatchdogExit(null);
        }
    }

    public void LookBelow(int nodePid)
    {
        try
        {
            // The node ended since the last wait: what ended with it is gone from the table by now, so the earlier look is the one to keep.
            if (_lookedAt == nodePid && _started.TryGetValue(nodePid, out var node) && node.HasExited)
            {
                return;
            }
            LetGo();
            if (_tree is null || _lookedAt != nodePid)
            {
                (_tree, _lookedAt) = (new JobTree(Processes), nodePid);
            }
            if (Processes.StartOf(nodePid) is not { } started)
            {
                return;
            }
            // The node in the place of a job's wrapper: the same walk, with its rule that a child cannot have started before its parent.
            var tree = _tree.Read("node", new JobProcess(nodePid, started)).Tree;
            var seenAt = Time.GetUtcNow();
            foreach (var program in tree.Where(p => p.Depth > 0).OrderBy(p => p.Depth))
            {
                var job = program.Depth == 1 ? DetachedShell.JobOfWrapperLine(Processes.LineOf(program.Pid)) : null;
                if (Hold(program.Pid, seenAt) is { } held)
                {
                    _below.Add((held, job is null ? $"{program.Name} (pid {program.Pid})" : $"job {job}"));
                }
            }
        }
        catch (Exception)
        {
            // Whatever a table or a handle refuses: this only words a log line, and must not end the watchdog.
            LetGo();
        }
    }

    public IReadOnlyList<string> EndedWith(int? code)
    {
        var names = new List<string>();
        try
        {
            if (code is { } ended and not 0)
            {
                names.AddRange(_below.Where(b => b.Program.ExitCode == ended).Select(b => b.Name));
            }
        }
        catch (Exception)
        {
            names.Clear();
        }
        LetGo();
        _tree = null;
        return names;
    }

    /// <summary>Holds the program <paramref name="pid"/> that a look saw at <paramref name="seenAt"/>; null when it is gone or cannot be opened.</summary>
    protected virtual IHeldProgram? Hold(int pid, DateTimeOffset seenAt)
    {
        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
            // GetProcessById opens nothing; reading SafeHandle opens the handle that keeps the exit code, and the pid, for this process.
            _ = process.SafeHandle;
            // One that started after the look is a stranger that got the pid.
            if (process.StartTime.ToUniversalTime() <= seenAt.UtcDateTime)
            {
                var held = new HeldProgram(process);
                process = null;
                return held;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
        }
        finally
        {
            process?.Dispose();
        }
        return null;
    }

    private void LetGo()
    {
        foreach (var (program, _) in _below)
        {
            program.Dispose();
        }
        _below.Clear();
    }

    private sealed class HeldProgram(Process process) : IHeldProgram
    {
        public int? ExitCode
        {
            get
            {
                try
                {
                    return process.HasExited ? process.ExitCode : null;
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                    return null;
                }
            }
        }

        public void Dispose() => process.Dispose();
    }

    public virtual int? StartNode(WatchdogStart how)
    {
        // The node reads how it was started from the environment it inherits; a first start carries none.
        Environment.SetEnvironmentVariable(NodeWatchdog.Variable, NodeWatchdog.Encode(how));
        try
        {
            if (OperatingSystem.IsWindows() && BreakawayStart.TryStart(nodePath, nodeArgs, out var pid))
            {
                return pid;
            }
            var start = new ProcessStartInfo(nodePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = PathFolder.Of(nodePath) };
            foreach (var arg in nodeArgs)
            {
                start.ArgumentList.Add(arg);
            }
            ProcessStarts.Observe("node", start);
            var process = Process.Start(start);
            StarterNumber.KeepIn(process);
            if (process is null)
            {
                return null;
            }
            _started[process.Id] = process;
            return process.Id;
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    public bool StillWanted() => entryPresent();

    public virtual void Say(string line) => NodeProgram.AppendStartLog(new NodeOptions(socketPath, dataFolder), line);
}

/// <summary>
/// Starts the node with <c>CREATE_BREAKAWAY_FROM_JOB</c> and its own process group, so a kill of the watchdog's job or tree does not take the node
/// with it (and the other way round). A job that does not allow breakaway refuses it, and <see cref="Win32ProcessStart.TryStart"/> then starts the node
/// in its own group without it; only when that fails too does the caller start the node plainly.
/// </summary>
internal static class BreakawayStart
{
    public static bool TryStart(string nodePath, IReadOnlyList<string> nodeArgs, out int pid)
    {
        pid = 0;
        var line = string.Join(' ', new[] { Autostart.Quote(nodePath) }.Concat(nodeArgs.Select(Autostart.Quote)));
        // No attribute list, so the plain STARTUPINFO's size and no EXTENDED_STARTUPINFO_PRESENT. The node inherits no handle.
        var startup = new Win32ProcessStart.StartupInfoEx { Startup = new Win32ProcessStart.StartupInfo { Size = (uint)Marshal.SizeOf<Win32ProcessStart.StartupInfo>() } };
        var flags = Win32ProcessStart.NewProcessGroup | Win32ProcessStart.NoWindow | Win32ProcessStart.UnicodeEnvironment;
        if (!Win32ProcessStart.TryStart(line, false, flags, Path.GetDirectoryName(nodePath) is { Length: > 0 } folder ? folder : null, ref startup, out var info, out _))
        {
            return false;
        }
        // While the child's handle is still held: it keeps this process's number taken while it runs (#2299).
        StarterNumber.KeepIn(info.Process);
        Win32ProcessStart.CloseHandle(info.Thread);
        Win32ProcessStart.CloseHandle(info.Process);
        pid = (int)info.ProcessId;
        return true;
    }
}
