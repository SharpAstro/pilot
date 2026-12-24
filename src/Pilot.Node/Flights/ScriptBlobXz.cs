using System.ComponentModel;
using System.Diagnostics;

namespace Pilot.Node.Flights;

/// <summary>What came out of an xz: the tar inside it, or why it was not read.</summary>
public sealed record XzOutput(byte[]? Data, string? Problem);

/// <summary>.NET has no xz reader, so one stands behind this: the real one asks a system tool, tests give a fake and start no process.</summary>
public interface IXzReader
{
    /// <summary>Decompresses <paramref name="xz"/>, giving up past <paramref name="limit"/> bytes or <paramref name="max"/> of time. Never throws but for the caller's cancel.</summary>
    Task<XzOutput> ReadAsync(byte[] xz, int limit, TimeSpan max, CancellationToken cancellationToken);
}

/// <summary>
/// The real xz reader: the bytes go to the tool's stdin and a tar comes back on its stdout, so no file is made and no text of the script is on a
/// command line. Windows uses System32's tar by its full path (the tar on PATH under Git Bash is GNU tar), elsewhere <c>xz -dc</c>.
/// </summary>
public sealed class ProcessXzReader(TimeProvider time) : IXzReader
{
    public async Task<XzOutput> ReadAsync(byte[] xz, int limit, TimeSpan max, CancellationToken cancellationToken)
    {
        var start = StartOf(OperatingSystem.IsWindows(), Environment.SystemDirectory);
        var tool = Path.GetFileName(start.FileName);
        try
        {
            ProcessStarts.Observe("tar", start);
            using var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} did not start");
            var output = CappedAsync(process, limit, cancellationToken);
            var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
            var fed = FeedAsync(process, xz, cancellationToken);
            // The shared bounded wait kills the tree when the time is up.
            var exited = await ProcessContainment.WaitForExitAsync(process, max, time, cancellationToken);
            var data = await output;
            await errors;
            await fed;
            return data is null ? new XzOutput(null, $"the xz holds more than {limit} bytes, so it was not read")
                : !exited ? new XzOutput(null, $"{tool} took too long on the xz, so it was not read")
                : process.ExitCode != 0 ? new XzOutput(null, $"{tool} could not read the xz (exit {process.ExitCode}): it is damaged or holds no tar")
                : new XzOutput(data, null);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return new XzOutput(null, $"{tool} could not be run for the xz: {ex.Message}");
        }
    }

    internal static ProcessStartInfo StartOf(bool windows, string system)
    {
        var start = new ProcessStartInfo(windows ? Path.Combine(system, "tar.exe") : "xz")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        // -P keeps the names as the archive has them (a leading '/' or drive letter is otherwise dropped), so the reader sees one that leaves the folder.
        foreach (var argument in windows ? new[] { "-cPf", "-", "--format=pax", "@-" } : ["-dc"])
        {
            start.ArgumentList.Add(argument);
        }
        return start;
    }

    // Null once stdout passes the limit, and the tool is ended there.
    private static async Task<byte[]?> CappedAsync(Process process, int limit, CancellationToken cancellationToken)
    {
        using var all = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int n;
        while ((n = await process.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (all.Length + n > limit)
            {
                ProcessContainment.KillTree(process);
                return null;
            }
            all.Write(buffer, 0, n);
        }
        return all.ToArray();
    }

    private static async Task FeedAsync(Process process, byte[] bytes, CancellationToken cancellationToken)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(bytes, cancellationToken);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The tool ended before it read everything; its exit code says what happened.
        }
    }
}
