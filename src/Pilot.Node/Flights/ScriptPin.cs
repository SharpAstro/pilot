using System.Security.Cryptography;
using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A job runs exactly the text that was reviewed (#2128). The review keeps each script file's path and SHA-256 (<see cref="ScriptReviewRow.Files"/>);
/// right before the line runs, every time it runs, the job's own script checks them and a changed file does not run. The file is not copied: a script
/// finds its neighbours by <c>$PSScriptRoot</c>, <c>$0</c> or <c>__file__</c>. On Windows the file is opened so that nothing can write it until the
/// script ends; Linux and macOS have no such lock, so a moment is left between the check and the shell's read.
/// </summary>
public static class ScriptPin
{
    /// <summary>The exit code of a job or check that ran nothing because a reviewed file is not the text the review read.</summary>
    public const int ChangedExitCode = 86;

    private const string Prefix = "pilot: ";

    private const string Ending = "so nothing ran. Run it again to have it reviewed as it is now.";

    private static string ChangedLine(string path) => $"{Prefix}{path} is not the text the script review read, {Ending}";

    private static string UnopenedLine(string path, string why) => $"{Prefix}{path} could not be opened ({why}), {Ending}";

    /// <summary>The files of <paramref name="files"/> that can be checked.</summary>
    private static IEnumerable<(string Path, string Sha256)> Checked(IReadOnlyList<ScriptReviewFile>? files)
    {
        foreach (var file in files ?? [])
        {
            if (file is { Path: { Length: > 0 } path, Sha256: { Length: > 0 } sha })
            {
                yield return (path, sha);
            }
        }
    }

    /// <summary>Whether two reviews read the same files with the same text: a job queued for one does not stand for the other.</summary>
    internal static bool Same(ScriptReviewRow? one, ScriptReviewRow? other) => Checked(one?.Files).ToHashSet().SetEquals(Checked(other?.Files));

    /// <summary>The pwsh statements that check <paramref name="files"/> and hold them open; empty for none. <paramref name="quote"/> is the script's own.</summary>
    internal static string Pwsh(IReadOnlyList<ScriptReviewFile>? files, Func<string, string> quote)
    {
        var lines = new StringBuilder();
        var n = 0;
        foreach (var (path, sha) in Checked(files))
        {
            var held = $"$pilotPin{n++}";
            // The handle stays open for as long as this pwsh runs, so nothing writes the file between the check and the shell's read of it.
            lines.Append(
                $"try {{ {held} = [System.IO.File]::Open({quote(path)}, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::Read) }}\n" +
                $"catch {{ Write-Output ({quote($"{Prefix}{path} could not be opened (")} + $_.Exception.GetBaseException().Message + {quote($"), {Ending}")}); exit {ChangedExitCode} }}\n" +
                $"if ([System.Convert]::ToHexString([System.Security.Cryptography.SHA256]::Create().ComputeHash({held})) -ne {quote(sha)}) " +
                $"{{ Write-Output {quote(ChangedLine(path))}; exit {ChangedExitCode} }}\n");
        }
        return lines.ToString();
    }

    /// <summary>The sh statements that check <paramref name="files"/>, to stand in the subshell the line runs in; empty for none.</summary>
    internal static string Sh(IReadOnlyList<ScriptReviewFile>? files, Func<string, string> quote)
    {
        var lines = new StringBuilder();
        foreach (var (path, sha) in Checked(files))
        {
            var name = quote(path);
            lines.Append(
                $"[ -f {name} ] && [ -r {name} ] || {{ printf '%s\\n' {quote(UnopenedLine(path, "it is not there or cannot be read"))}; exit {ChangedExitCode}; }}\n" +
                $"if command -v sha256sum >/dev/null 2>&1; then pilot_hash=$(sha256sum < {name}); else pilot_hash=$(shasum -a 256 < {name}); fi\n" +
                $"case $pilot_hash in {sha.ToLowerInvariant()}\\ *) ;; *) printf '%s\\n' {quote(ChangedLine(path))}; exit {ChangedExitCode};; esac\n");
        }
        return lines.ToString();
    }

    /// <summary>Whether <paramref name="files"/> holds a file that is checked, so the script has a check in it.</summary>
    internal static bool Any(IReadOnlyList<ScriptReviewFile>? files) => Checked(files).Any();

    /// <summary>
    /// The same check in this process, for a line run with no job: <c>Refused</c> is the line to say when a file is not as reviewed. The streams in
    /// <c>Held</c> keep the files from being written (Windows) until it is disposed; off Windows they are closed at once, as no lock is taken there.
    /// </summary>
    internal static (IDisposable Held, string? Refused) Open(IReadOnlyList<ScriptReviewFile>? files)
    {
        var held = new Streams();
        foreach (var (path, sha) in Checked(files))
        {
            try
            {
                var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                held.Add(stream);
                if (!string.Equals(Convert.ToHexString(SHA256.HashData(stream)), sha, StringComparison.OrdinalIgnoreCase))
                {
                    return (held, ChangedLine(path));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return (held, UnopenedLine(path, ex.Message));
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            held.Dispose();
        }
        return (held, null);
    }

    /// <summary>The line a job that ran nothing wrote, among its <paramref name="last"/> lines, for its row's error; null for any other end.</summary>
    internal static string? LineIn(int exitCode, ScriptReviewRow? review, string[]? last) =>
        exitCode == ChangedExitCode && Any(review?.Files)
            ? last?.LastOrDefault(l => l.StartsWith(Prefix, StringComparison.Ordinal) && l.TrimEnd().EndsWith(Ending, StringComparison.Ordinal))?.TrimEnd()
            : null;

    private sealed class Streams : IDisposable
    {
        private readonly List<FileStream> _streams = [];

        public void Add(FileStream stream) => _streams.Add(stream);

        public void Dispose()
        {
            foreach (var stream in _streams)
            {
                stream.Dispose();
            }
            _streams.Clear();
        }
    }
}
