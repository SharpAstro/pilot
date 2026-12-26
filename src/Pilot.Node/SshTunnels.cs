using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node;

/// <summary>One running forward: ends when ssh exits, says ssh's last stderr line, and can be ended.</summary>
public interface ITunnelHandle
{
    /// <summary>Completes when the forward's ssh has exited, by itself or because it was ended.</summary>
    Task Exited { get; }

    /// <summary>ssh's last line on stderr; null when it said none.</summary>
    string? LastError { get; }

    int Pid { get; }

    DateTimeOffset StartedAt { get; }

    /// <summary>Ends ssh; safe to call more than once and after it exited.</summary>
    void End();
}

/// <summary>Registered by a test node that is not given a launcher: <see cref="SshTunnels"/> stays idle and starts no ssh.</summary>
public sealed record NoSshTunnels;

/// <summary>Starts the forward of one <see cref="SshNode"/>.</summary>
public interface ITunnelLauncher
{
    ITunnelHandle Start(SshNode node);
}

/// <summary>
/// Asks the node behind a forward whether it answers; null when it does, else why not. Never throws for a node that is silent. One that this machine is paired with proves its key too, and
/// <see cref="SealedRefusedException"/> says that something else answered in its place.
/// </summary>
public delegate Task<string?> TunnelProbe(SshNode node, CancellationToken cancellationToken);

/// <summary>The real launcher: <c>ssh -N -L</c> from PATH, with an argument list and never a shell string. Keys, ports and host aliases are the person's own ssh config's.</summary>
public sealed class SshLauncher : ITunnelLauncher
{
    /// <summary>The ssh arguments of a forward; the target follows <c>--</c> so it can never be read as an option.</summary>
    public static IReadOnlyList<string> Arguments(SshNode node) =>
    [
        "-N", "-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15", "-o", "ServerAliveCountMax=3",
        "-L", $"127.0.0.1:{node.LocalPort}:127.0.0.1:{node.RemotePort}", "--", node.Target,
    ];

    public ITunnelHandle Start(SshNode node)
    {
        if (SshNodeFile.RefusalOf(node.Target) is { } refusal)
        {
            throw new ArgumentException(refusal);
        }
        var start = new ProcessStartInfo("ssh") { RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in Arguments(node))
        {
            start.ArgumentList.Add(argument);
        }
        ProcessStarts.Observe("ssh", start);
        return new Handle(Process.Start(start) ?? throw new InvalidOperationException("ssh did not start"));
    }

    private sealed class Handle : ITunnelHandle
    {
        private readonly Process _process;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile string? _last;

        public Handle(Process process)
        {
            _process = process;
            Pid = process.Id;
            StartedAt = process.StartTime.ToUniversalTime();
            process.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    // The other machine's sshd has a say in some of it, and it is shown in lists and at terminals.
                    _last = PlainText.Line(e.Data);
                }
            };
            process.BeginErrorReadLine();
            process.BeginOutputReadLine();
            _ = Watch();
        }

        private async Task Watch()
        {
            try
            {
                // The shared exit wait (never Process.WaitForExitAsync directly); it ends with the process, and End kills it.
                await ProcessContainment.WaitForExitAsync(_process, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process is gone either way.
            }
            _process.Dispose();
            _exited.TrySetResult();
        }

        public Task Exited => _exited.Task;

        public string? LastError => _last;

        public int Pid { get; }

        public DateTimeOffset StartedAt { get; }

        public void End()
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        }
    }
}

/// <summary>
/// Keeps an SSH port forward open to each node of <c>ssh-nodes.json</c> (PIL672): starts one per entry, brings it back after the back-off when it exits,
/// ends and restarts every one when the network wakes (after sleep the old connection is dead even when ssh has not noticed), probes each running one
/// every <see cref="ProbeEvery"/> and restarts one whose node failed two probes in a row, ends the tunnel of an entry that left the file, and ends all
/// of them at stop. One at whose end something else answers than the node this machine is paired with is left as it is: the two may be paired anew through it. No tunnel outlives the node: each ssh's pid and start time is recorded, and a leftover is ended at start only when its start time matches.
/// Every wait is on a channel of signals or a timer on the node's clock, with the stopping token: nothing polls.
/// </summary>
public sealed class SshTunnels(SshNodeFile file, ITunnelLauncher launcher, TunnelProbe probe, TimeProvider time, string pidFile, IWakeSignal? wake = null, Action<string>? log = null) : BackgroundService
{
    /// <summary>The waits after an exit, growing; the last repeats.</summary>
    public static readonly IReadOnlyList<TimeSpan> BackOff = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60)];

    /// <summary>How long a tunnel has to stay up for the back-off to start over.</summary>
    public static readonly TimeSpan Stable = TimeSpan.FromMinutes(1);

    /// <summary>How often a running tunnel's node is asked.</summary>
    public static readonly TimeSpan ProbeEvery = TimeSpan.FromSeconds(30);

    /// <summary>How soon after it starts a tunnel is first asked, so a row says up within seconds.</summary>
    public static readonly TimeSpan FirstProbe = TimeSpan.FromSeconds(3);

    /// <summary>How many probes in a row a running tunnel's node may fail before it is restarted.</summary>
    public const int FailuresAllowed = 2;

    /// <summary>The start time of a process, or null when none runs under that pid; a test gives its own.</summary>
    public Func<int, DateTimeOffset?> StartOf { get; init; } = DefaultStartOf;

    /// <summary>Ends the process of a pid; a test gives its own.</summary>
    public Action<int> Kill { get; init; } = DefaultKill;

    /// <summary>False keeps the service idle: it starts nothing and watches nothing.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Told when a tunnel goes up or down (the row changed): the node publishes its row.</summary>
    public Action? Changed { get; init; }

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<bool> _signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private bool _leftoversEnded;
    private volatile bool _wakePending;

    private sealed class Entry(SshNode node)
    {
        public SshNode Node { get; set; } = node;

        public ITunnelHandle? Handle { get; set; }

        public string State { get; set; } = TunnelStates.Connecting;

        public DateTimeOffset Since { get; set; }

        public string? Error { get; set; }

        public DateTimeOffset NextStart { get; set; }

        public DateTimeOffset? NextProbe { get; set; }

        public int Failures { get; set; }

        public int BackOffStep { get; set; }

        public bool Reported { get; set; }
    }

    /// <summary>The rows of the tunnels as they are now; null with none.</summary>
    public TunnelRow[]? Rows()
    {
        lock (_gate)
        {
            return _entries.Count == 0 ? null : [.. _entries.Values.OrderBy(e => e.Node.Name, StringComparer.OrdinalIgnoreCase).Select(e => new TunnelRow(e.Node.Name, e.Node.Target, e.Node.Local, e.State, e.Since, e.Error))];
        }
    }

    /// <summary>The network may be back: every tunnel ends and starts again at once, whatever its back-off.</summary>
    public void Wake()
    {
        _wakePending = true;
        _signals.Writer.TryWrite(true);
    }

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        if (!Enabled)
        {
            return;
        }
        IDisposable? subscription = null;
        try
        {
            subscription = wake?.Subscribe(Wake);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            log?.Invoke($"SshTunnels cannot watch the network, restarting on exits only: {ex.Message}");
        }
        using var watching = subscription;
        using var watcher = WatchFile();
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var next = await StepAsync(stopping).ConfigureAwait(false);
                await WaitAsync(next, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        EndAll();
    }

    /// <summary>Ends every tunnel; the rows stay as they were.</summary>
    public void EndAll()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                EndHandle(entry);
            }
            _entries.Clear();
            WritePids();
        }
    }

    /// <summary>
    /// Does everything due now: ends the leftovers of an earlier node once, follows the file, restarts after a wake, starts what is due, notices exits, probes
    /// what is due. Returns the time of the next thing due, null when nothing is. The loop calls it after each signal; a test calls it after moving its clock.
    /// </summary>
    public async Task<DateTimeOffset?> StepAsync(CancellationToken cancellationToken)
    {
        var before = Rows();
        EndLeftovers();
        Reconcile();
        if (_wakePending)
        {
            _wakePending = false;
            lock (_gate)
            {
                foreach (var entry in _entries.Values)
                {
                    Restart(entry, "the network changed");
                }
            }
        }
        var now = time.GetUtcNow();
        List<Entry> due;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.Handle is { Exited.IsCompleted: true } gone)
                {
                    Exited(entry, gone, now);
                }
                if (entry.Handle is null && entry.NextStart <= now)
                {
                    Begin(entry, now);
                }
            }
            due = [.. _entries.Values.Where(e => e.Handle is not null && e.NextProbe is { } at && at <= now)];
        }
        foreach (var entry in due)
        {
            await ProbeAsync(entry, cancellationToken).ConfigureAwait(false);
        }
        DateTimeOffset? next = null;
        lock (_gate)
        {
            foreach (var entry in _entries.Values)
            {
                var at = entry.Handle is null ? entry.NextStart : entry.NextProbe;
                if (at is { } moment && (next is null || moment < next))
                {
                    next = moment;
                }
            }
        }
        if (!TunnelRow.Same(before, Rows()))
        {
            Changed?.Invoke();
        }
        return next;
    }

    private void Reconcile()
    {
        var wanted = file.Read();
        lock (_gate)
        {
            foreach (var gone in _entries.Keys.Where(k => !wanted.Any(w => string.Equals(w.Name, k, StringComparison.OrdinalIgnoreCase))).ToList())
            {
                EndHandle(_entries[gone]);
                _entries.Remove(gone);
                log?.Invoke($"ssh tunnel to {gone} ended: it is no longer in ssh-nodes.json");
            }
            foreach (var node in wanted)
            {
                if (!_entries.TryGetValue(node.Name, out var entry))
                {
                    _entries[node.Name] = new Entry(node) { Since = time.GetUtcNow(), NextStart = time.GetUtcNow() };
                }
                else if (entry.Node != node)
                {
                    // Another target or port: the old forward is not the one asked for.
                    entry.Node = node;
                    Restart(entry, "its entry changed");
                }
            }
            WritePids();
        }
    }

    // Under the gate.
    private void Begin(Entry entry, DateTimeOffset now)
    {
        try
        {
            entry.Handle = launcher.Start(entry.Node);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            entry.Handle = null;
            SetState(entry, TunnelStates.Down, Explain(ex.Message, entry.Node), now);
            entry.NextStart = now + NextBackOff(entry);
            return;
        }
        entry.Failures = 0;
        entry.NextProbe = now + FirstProbe;
        SetState(entry, TunnelStates.Connecting, null, now);
        WritePids();
        var handle = entry.Handle;
        // An exit wakes the loop; the continuation only writes a signal.
        _ = handle.Exited.ContinueWith(_ => _signals.Writer.TryWrite(true), TaskScheduler.Default);
    }

    // Under the gate.
    private void Exited(Entry entry, ITunnelHandle handle, DateTimeOffset now)
    {
        var error = Explain(handle.LastError ?? "ssh exited", entry.Node);
        if (now - handle.StartedAt >= Stable)
        {
            entry.BackOffStep = 0;
        }
        entry.Handle = null;
        entry.NextProbe = null;
        entry.NextStart = now + NextBackOff(entry);
        SetState(entry, TunnelStates.Down, error, now);
        WritePids();
    }

    private static TimeSpan NextBackOff(Entry entry) => BackOff[Math.Min(entry.BackOffStep++, BackOff.Count - 1)];

    // Under the gate: ends the running ssh and starts again at once, with no back-off.
    private void Restart(Entry entry, string why)
    {
        if (entry.Handle is null)
        {
            // Waiting out a back-off: the wake or the changed entry starts it now.
            entry.NextStart = time.GetUtcNow();
            return;
        }
        EndHandle(entry);
        var now = time.GetUtcNow();
        entry.NextStart = now;
        SetState(entry, TunnelStates.Connecting, null, now);
        log?.Invoke($"ssh tunnel to {entry.Node.Name} restarts: {why}");
    }

    private void EndHandle(Entry entry)
    {
        if (entry.Handle is { } handle)
        {
            entry.Handle = null;
            entry.NextProbe = null;
            try
            {
                handle.End();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                log?.Invoke($"ssh tunnel to {entry.Node.Name}: ending ssh failed: {ex.Message}");
            }
        }
    }

    private async Task ProbeAsync(Entry entry, CancellationToken cancellationToken)
    {
        SshNode node;
        ITunnelHandle? handle;
        lock (_gate)
        {
            node = entry.Node;
            handle = entry.Handle;
        }
        if (handle is null)
        {
            return;
        }
        string? failure;
        var another = false;
        try
        {
            failure = await probe(node, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException && !cancellationToken.IsCancellationRequested)
        {
            another = SealedRefusedException.In(ex) is not null;
            failure = SealedRefusedException.In(ex)?.Message ?? FleetAdmission.FirstLine(ex.Message);
        }
        lock (_gate)
        {
            // Ended or replaced while it was asked: the answer is of another tunnel.
            if (!ReferenceEquals(entry.Handle, handle))
            {
                return;
            }
            var now = time.GetUtcNow();
            entry.NextProbe = now + ProbeEvery;
            if (failure is null)
            {
                entry.Failures = 0;
                if (entry.State != TunnelStates.Up)
                {
                    SetState(entry, TunnelStates.Up, null, now);
                }
                return;
            }
            // The forward works when something answers, and another ssh would lead to the same.
            entry.Failures = another ? 0 : entry.Failures + 1;
            // A node that fails is shown at once; an ssh that said something on stderr is the better reason.
            SetState(entry, TunnelStates.NoNode, another ? failure : Explain(handle.LastError ?? failure, node), now);
            if (entry.Failures >= FailuresAllowed)
            {
                Restart(entry, $"its node failed {entry.Failures} probes in a row");
            }
        }
    }

    // Under the gate: sets the state and logs once per change between up and not up, never per probe.
    private void SetState(Entry entry, string state, string? error, DateTimeOffset now)
    {
        if (entry.State != state)
        {
            entry.Since = now;
        }
        entry.State = state;
        entry.Error = error;
        var up = state == TunnelStates.Up;
        if (up != entry.Reported)
        {
            entry.Reported = up;
            log?.Invoke(up ? $"ssh tunnel to {entry.Node.Name} up at {entry.Node.Local}" : $"ssh tunnel to {entry.Node.Name} {state}{(error is null ? "" : ": " + error)}");
        }
    }

    /// <summary>What ssh said, with what to do for the cases a person can fix.</summary>
    public static string Explain(string line, SshNode node)
    {
        if (line.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
        {
            return $"{line}. Run ssh {node.Target} once by hand to accept its host key";
        }
        if (line.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return $"{line}. BatchMode asks no password: use a key or an agent";
        }
        if (line.Contains("Address already in use", StringComparison.OrdinalIgnoreCase))
        {
            return $"{line}. Another program holds local port {node.LocalPort}: remove the node and add it again";
        }
        return line;
    }

    private async Task WaitAsync(DateTimeOffset? next, CancellationToken stopping)
    {
        using var either = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var signal = _signals.Reader.WaitToReadAsync(either.Token).AsTask();
        // With nothing due the wait is the signal alone (a file change, an exit, a wake); the stop ends it.
        var timer = next is { } at ? Task.Delay(Max(at - time.GetUtcNow(), TimeSpan.Zero), time, either.Token) : Task.Delay(Timeout.InfiniteTimeSpan, either.Token);
        await Task.WhenAny(timer, signal).ConfigureAwait(false);
        await either.CancelAsync().ConfigureAwait(false);
        stopping.ThrowIfCancellationRequested();
        while (_signals.Reader.TryRead(out _))
        {
        }
        // Observe the cancelled halves so neither is left faulted.
        await Task.WhenAll(timer, signal).ContinueWith(_ => { }, TaskScheduler.Default).ConfigureAwait(false);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private FileSystemWatcher? WatchFile()
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(file.Path));
            if (folder is null || !Directory.Exists(folder))
            {
                return null;
            }
            var watcher = new FileSystemWatcher(folder, Path.GetFileName(file.Path)) { NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime, EnableRaisingEvents = true };
            void Signal(object? sender, FileSystemEventArgs e) => _signals.Writer.TryWrite(true);
            watcher.Changed += Signal;
            watcher.Created += Signal;
            watcher.Deleted += Signal;
            watcher.Renamed += (s, e) => Signal(s, e);
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            log?.Invoke($"SshTunnels cannot watch {file.Path}, so a change shows at the next exit or wake: {ex.Message}");
            return null;
        }
    }

    // ---- the pid record: no tunnel outlives the node ----

    private sealed record Recorded(string Name, int Pid, DateTimeOffset StartedAt);

    private void WritePids()
    {
        try
        {
            var rows = _entries.Values.Where(e => e.Handle is not null).Select(e => new Recorded(e.Node.Name, e.Handle?.Pid ?? 0, e.Handle?.StartedAt ?? default)).ToList();
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartArray();
                foreach (var row in rows)
                {
                    writer.WriteStartObject();
                    writer.WriteString("name", row.Name);
                    writer.WriteNumber("pid", row.Pid);
                    writer.WriteString("startedAt", row.StartedAt);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            if (Path.GetDirectoryName(Path.GetFullPath(pidFile)) is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
            }
            var temp = pidFile + "." + Environment.ProcessId + ".tmp";
            File.WriteAllBytes(temp, stream.ToArray());
            AtomicFile.Replace(temp, pidFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"ssh tunnels: the pid record {pidFile} could not be written: {ex.Message}");
        }
    }

    /// <summary>
    /// Ends an ssh a node before this one recorded and left running, once, at the first step: only when the process under its pid started when the record says
    /// (the proof that it is that process), never any other.
    /// </summary>
    private void EndLeftovers()
    {
        if (_leftoversEnded)
        {
            return;
        }
        _leftoversEnded = true;
        try
        {
            if (!File.Exists(pidFile))
            {
                return;
            }
            using var doc = JsonDocument.Parse(File.ReadAllBytes(pidFile));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var id)
                    || !item.TryGetProperty("startedAt", out var started) || !started.TryGetDateTimeOffset(out var recorded))
                {
                    continue;
                }
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (StartOf(id) is { } actual && (actual - recorded).Duration() < TimeSpan.FromSeconds(2))
                {
                    Kill(id);
                    log?.Invoke($"ssh tunnel to {name}: ended the ssh (pid {id}) a node before this one left running");
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"ssh tunnels: the pid record could not be read: {ex.Message}");
        }
    }

    private static DateTimeOffset? DefaultStartOf(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static void DefaultKill(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Gone already.
        }
    }

    /// <summary>
    /// The real probe: <c>GET /api/v1/node</c> through the forward, within 5 s. When the node is held in <paramref name="held"/>, it is asked over an encrypted connection as ever: whatever has its port over there
    /// meanwhile is not taken for it.
    /// </summary>
    public static async Task<string?> AskNodeAsync(SshNode node, HeldGrantFile held, CancellationToken cancellationToken)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        using var client = held.Connect(node.Local, held.Read().FirstOrDefault(e => string.Equals(e.Name, node.Name, StringComparison.OrdinalIgnoreCase))?.Token, node.Name);
        try
        {
            await client.GetNodeAsync(budget.Token).ConfigureAwait(false);
            return null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"{node.Name} did not answer through {node.Local} within 5 s";
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException && SealedRefusedException.In(ex) is null)
        {
            return $"{node.Name} did not answer through {node.Local}: {FleetAdmission.FirstLine(ex.Message)}";
        }
    }
}
