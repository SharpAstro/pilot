using System.Diagnostics;
using System.Globalization;
using System.Text;
using Node.Lib.Processes;

namespace Pilot.Node.Flights;

/// <summary>
/// Starts the child process of a maintenance step (PIL1102): at the job priority, held by Node.Lib's <see cref="ContainedProcess"/> (it dies with the node), and ends its whole
/// tree when the token is cancelled (work arrived), so a step never outlives the idle time it ran in.
/// </summary>
public static class MaintenanceProcess
{
    /// <summary>What a run of a child came to: its exit code and what it wrote.</summary>
    public sealed record Outcome(int ExitCode, string Output, string Error);

    /// <summary>The seam type steps use to start a child: program, arguments, working folder, token.</summary>
    public delegate Task<Outcome> Runner(string file, IReadOnlyList<string> args, string folder, CancellationToken cancellationToken);

    /// <summary>A <see cref="Runner"/> that starts every child at <paramref name="priority"/> through <see cref="RunAsync"/>.</summary>
    public static Runner At(JobPriority priority, Func<string, IReadOnlyList<string>, string?, JobPriority, CancellationToken, Task<Outcome>>? start = null) =>
        (file, args, folder, token) => (start ?? RunAsync)(file, args, folder, priority, token);

    /// <summary>Runs <paramref name="file"/> with <paramref name="args"/> in <paramref name="workingFolder"/>; throws <see cref="OperationCanceledException"/> once its tree has ended on cancel.</summary>
    public static async Task<Outcome> RunAsync(string file, IReadOnlyList<string> args, string? workingFolder, JobPriority priority, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (workingFolder is not null)
        {
            start.WorkingDirectory = workingFolder;
        }
        // BelowNormal is ContainedProcess's Background (nice and ionice on Linux, taskpolicy on macOS). Background would raise an Idle child, so
        // on Linux and macOS the hand-built nice wrapper stays for Idle only; on Windows Idle is a job priority limit (LimitToIdle) below.
        if (!OperatingSystem.IsWindows() && priority == JobPriority.Idle && priority.Nice() is { } nice && JobPriorities.NicePath() is { } nicePath)
        {
            start.FileName = nicePath;
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add(nice.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add(file);
        }
        else
        {
            start.FileName = file;
        }
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        using var contained = ContainedProcess.Start(start, ProcessContainment.LimitsFor(priority));
        var process = contained.Process;
        if (priority == JobPriority.Idle)
        {
            ProcessContainment.LimitToIdle(process);
        }
        contained.StandardInput?.Dispose();
        var output = new PipeCapture(contained.StandardOutput!);
        var error = new PipeCapture(contained.StandardError!);
        return await CollectAsync(
            // Not process.WaitForExitAsync: on Windows it races ContainedProcess's own exit watchers for the Exited event and could miss the exit for good (#1511).
            token => ProcessContainment.WaitForExitAsync(process, token),
            () => process.ExitCode,
            output,
            error,
            () =>
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Already gone.
                }
            },
            contained.Dispose,
            TimeProvider.System,
            cancellationToken);
    }

    /// <summary>How long the output and error reads may outlive the child's exit. A grandchild that kept a pipe end open (a detached helper git left running) would otherwise hold the read forever (#1511).</summary>
    public static readonly TimeSpan ReadGrace = TimeSpan.FromSeconds(5);

    /// <summary>The note put in Error when a read was cut at <see cref="ReadGrace"/>.</summary>
    public const string HeldOpenNote = "the output was still held open after the process exited; what was read so far is kept";

    /// <summary>A reader of one pipe that keeps what it has read, so a read cut at the grace still returns its text.</summary>
    public interface IOutputCapture
    {
        /// <summary>Completes once the pipe ended (or failed because it was closed).</summary>
        Task Done { get; }

        /// <summary>What has been read so far.</summary>
        string Text { get; }
    }

    /// <summary>An <see cref="IOutputCapture"/> over a stream, reading in chunks into a buffer.</summary>
    public sealed class PipeCapture : IOutputCapture
    {
        private readonly StringBuilder _text = new();

        public PipeCapture(Stream stream)
        {
            Done = Task.Run(async () =>
            {
                var reader = new StreamReader(stream, Encoding.UTF8);
                var buffer = new char[4096];
                try
                {
                    int read;
                    while ((read = await reader.ReadAsync(buffer.AsMemory(), CancellationToken.None)) > 0)
                    {
                        lock (_text)
                        {
                            _text.Append(buffer, 0, read);
                        }
                    }
                }
                catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException or OperationCanceledException)
                {
                    // The pipe was closed under the read (the contained process was disposed): the text so far stands.
                }
            });
        }

        public Task Done { get; }

        public string Text
        {
            get
            {
                lock (_text)
                {
                    return _text.ToString();
                }
            }
        }
    }

    /// <summary>
    /// Waits for the exit, then for both reads for at most <see cref="ReadGrace"/> from the exit (timed by <paramref name="time"/>); a read still open then is cut by <paramref name="release"/>
    /// and noted in Error. On cancel it ends the tree through <paramref name="kill"/>, waits for the exit for the same grace and rethrows.
    /// </summary>
    public static async Task<Outcome> CollectAsync(
        Func<CancellationToken, Task> waitForExit,
        Func<int> exitCode,
        IOutputCapture output,
        IOutputCapture error,
        Action kill,
        Action release,
        TimeProvider time,
        CancellationToken cancellationToken)
    {
        try
        {
            await waitForExit(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            kill();
            try
            {
                await waitForExit(CancellationToken.None).WaitAsync(ReadGrace, time);
            }
            catch (TimeoutException)
            {
                // The tree would not end in time: the owner's dispose closes it.
            }
            release();
            throw;
        }
        // Read the exit code now, while the process is still held: release disposes it, and Process.ExitCode throws on a disposed process.
        var code = exitCode();
        var cut = false;
        try
        {
            await Task.WhenAll(output.Done, error.Done).WaitAsync(ReadGrace, time);
        }
        catch (TimeoutException)
        {
            cut = true;
            release();
        }
        var errorText = error.Text;
        if (cut)
        {
            errorText = errorText.Length == 0 || errorText.EndsWith('\n') ? errorText + HeldOpenNote : errorText + Environment.NewLine + HeldOpenNote;
        }
        return new Outcome(code, output.Text, errorText);
    }
}
