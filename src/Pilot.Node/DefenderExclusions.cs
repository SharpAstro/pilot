using System.Text;
using System.Text.Json;

namespace Pilot.Node;

/// <summary>
/// What Windows Defender's exclusions for a build machine are, and the pure parts of reading and setting them: the state
/// as one pwsh call reports it (<see cref="Parse"/>), the folders and processes still missing from it
/// (<see cref="MissingPaths"/>, <see cref="MissingProcesses"/>) and the elevated script that adds them (<see cref="Script"/>).
/// <see cref="NodeSetup"/> runs the calls; nothing here touches the machine, so a test feeds it text.
/// </summary>
public static partial class DefenderExclusions
{
    /// <summary>
    /// The processes <c>--processes</c> excludes: the node itself, what a build and its tests start, and git with the helpers a
    /// fetch, push and LFS transfer start (every leg, check and test runs dozens of git commands).
    /// </summary>
    public static readonly string[] Processes = ["pilot-node.exe", "dotnet.exe", "MSBuild.exe", "VBCSCompiler.exe", "testhost.exe",
        "git.exe", "git-lfs.exe", "git-remote-https.exe"];

    /// <summary>
    /// <see cref="Processes"/> and the test runners built under <paramref name="roots"/>: every <c>*Tests*.exe</c> in a <c>bin</c>
    /// folder (xunit.v3 test projects are their own executables, as <c>Pilot.Node.Tests.exe</c>), by name, each once.
    /// A folder that cannot be read is passed over.
    /// </summary>
    public static List<string> WantedProcesses(IEnumerable<string> roots)
    {
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System };
        var names = new List<string>(Processes);
        foreach (var root in roots.Where(Directory.Exists))
        {
            var runners = new System.IO.Enumeration.FileSystemEnumerable<string>(root,
                (ref entry) => Path.GetRelativePath(root, entry.ToFullPath()), walk)
            {
                ShouldIncludePredicate = (ref entry) => !entry.IsDirectory && IsRunnerName(entry.FileName),
                ShouldRecursePredicate = (ref entry) => !Pruned.Contains(entry.FileName.ToString(), StringComparer.OrdinalIgnoreCase),
            };
            foreach (var relative in runners)
            {
                var name = Path.GetFileName(relative);
                // The bin test is on the path below the root, so a root that itself sits under a bin folder does not let obj files in.
                if (relative.Split(Path.DirectorySeparatorChar)[..^1].Contains("bin", StringComparer.OrdinalIgnoreCase)
                    && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
        }
        return names;
    }

    /// <summary>Folders the walk does not enter: no runner that counts is in them, and they are the biggest.</summary>
    private static readonly string[] Pruned = ["obj", "node_modules", ".git"];

    /// <summary>
    /// A runner's file name as it may go into the elevated script: conservative characters only (the script's quoting would not
    /// hold for every legal NTFS name, as the typographic quotes PowerShell reads as single quotes), ending <c>.exe</c>, with
    /// <c>Tests</c> capitalised as the project naming has it, so <c>Contests.exe</c> and <c>Attests.exe</c> are not runners.
    /// </summary>
    public static bool IsRunnerName(ReadOnlySpan<char> name) => RunnerName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex(@"^(?=[A-Za-z0-9._-]+\.(?i:exe)$).*Tests.*\.(?i:exe)$")]
    private static partial System.Text.RegularExpressions.Regex RunnerName();

    /// <summary>What Get-MpPreference gives a process that is not elevated, in place of the list: Defender hides its exclusions from it.</summary>
    private const string Hidden = "N/A";

    /// <summary>
    /// Defender as one pwsh call reports it. <paramref name="Active"/>: it is the antivirus in force (running normally with real-time
    /// protection on, not passive beside another one). <paramref name="Readable"/>: the exclusions could be read, which Defender
    /// allows an elevated process only. <paramref name="DevDrives"/>: the drive letters among those asked about that are Dev Drives,
    /// which Defender's performance mode already treats.
    /// </summary>
    public sealed record State(bool Active, bool Readable, IReadOnlyList<string> Paths, IReadOnlyList<string> Processes, IReadOnlyList<string> DevDrives);

    /// <summary>
    /// The pwsh script that reports <see cref="State"/> as one JSON line, for the drive letters <paramref name="drives"/> to be asked
    /// about. A cmdlet that fails (no Defender, or another antivirus) leaves its fields empty, which reads as not active.
    /// </summary>
    public static string Query(IEnumerable<char> drives)
    {
        var letters = string.Join(',', drives.Select(d => $"'{char.ToUpperInvariant(d)}'"));
        return string.Join('\n',
            "$ErrorActionPreference = 'SilentlyContinue'",
            "$p = Get-MpPreference",
            "$s = Get-MpComputerStatus",
            $"$dev = @(@({letters}) | Where-Object {{ $q = (fsutil devdrv query \"$($_):\") -join ' '; $q -match 'developer volume' -and $q -notmatch 'not a developer' }})",
            "[pscustomobject]@{ Paths = @($p.ExclusionPath); Processes = @($p.ExclusionProcess); Mode = [string]$s.AMRunningMode; Realtime = [bool]$s.RealTimeProtectionEnabled; DevDrives = $dev } | ConvertTo-Json -Compress");
    }

    /// <summary>The state in <see cref="Query"/>'s output, or null when it is not that JSON.</summary>
    public static State? Parse(string output)
    {
        try
        {
            var start = output.IndexOf('{');
            var end = output.LastIndexOf('}');
            if (start < 0 || end < start)
            {
                return null;
            }
            using var json = JsonDocument.Parse(output[start..(end + 1)]);
            var root = json.RootElement;
            var paths = Strings(root, "Paths");
            var processes = Strings(root, "Processes");
            var mode = root.TryGetProperty("Mode", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : "";
            var realtime = root.TryGetProperty("Realtime", out var r) && r.ValueKind == JsonValueKind.True;
            return new State(
                Active: string.Equals(mode, "Normal", StringComparison.OrdinalIgnoreCase) && realtime,
                Readable: !paths.Concat(processes).Any(p => p.StartsWith(Hidden, StringComparison.OrdinalIgnoreCase)),
                Paths: paths,
                Processes: processes,
                DevDrives: Strings(root, "DevDrives"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A property that is one string, an array of them, or null (ConvertTo-Json writes a one-item array either way, but be kind).</summary>
    private static List<string> Strings(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return [];
        }
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() is { } single ? [single] : [],
            JsonValueKind.Array => [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()).OfType<string>()],
            _ => [],
        };
    }

    /// <summary>A Windows path as it is compared: one separator, none at the end, case dropped.</summary>
    public static string Normalise(string path) => path.Replace('/', '\\').TrimEnd('\\').ToUpperInvariant();

    /// <summary>The drive letter of a Windows path, or null for one without a drive.</summary>
    public static char? Drive(string path) => path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]) ? char.ToUpperInvariant(path[0]) : null;

    private static bool Under(string path, string folder) =>
        path == folder || path.StartsWith(folder + "\\", StringComparison.Ordinal);

    /// <summary>
    /// The folders of <paramref name="wanted"/> that <paramref name="state"/> still has to exclude: those on a Dev Drive left out, those
    /// at or under a folder already excluded left out, and those under another wanted folder left out (it covers them), each once.
    /// </summary>
    public static List<string> MissingPaths(IEnumerable<string> wanted, State state)
    {
        var excluded = state.Paths.Select(Normalise).ToList();
        var distinct = wanted.GroupBy(Normalise).Select(g => g.First()).ToList();
        return [.. distinct.Where(w =>
        {
            var n = Normalise(w);
            return !(Drive(w) is { } d && state.DevDrives.Contains(d.ToString(), StringComparer.OrdinalIgnoreCase))
                && !excluded.Any(e => Under(n, e))
                && !distinct.Any(o => !ReferenceEquals(o, w) && Normalise(o) != n && Under(n, Normalise(o)));
        })];
    }

    /// <summary>The wanted folders that sit on a Dev Drive, which the check leaves to Defender's performance mode and says so.</summary>
    public static List<string> OnDevDrive(IEnumerable<string> wanted, State state) =>
        [.. wanted.Where(w => Drive(w) is { } d && state.DevDrives.Contains(d.ToString(), StringComparer.OrdinalIgnoreCase))];

    /// <summary>The processes of <paramref name="wanted"/> not excluded yet, by name without regard to case.</summary>
    public static List<string> MissingProcesses(IEnumerable<string> wanted, State state) =>
        [.. wanted.Where(w => !state.Processes.Contains(w, StringComparer.OrdinalIgnoreCase))];

    /// <summary>The file in the node's data folder that holds <see cref="Record"/>, as the last elevated fix wrote it.</summary>
    public const string RecordFile = "defender-exclusions.json";

    /// <summary>
    /// What Defender's exclusions were when the elevated fix last ran, <paramref name="At"/> that time. Only an elevated process
    /// can read them, so the node, which is not, takes this as what is excluded.
    /// </summary>
    public sealed record Record(DateTimeOffset At, IReadOnlyList<string> Paths, IReadOnlyList<string> Processes);

    /// <summary>The record in <see cref="RecordFile"/>'s text, or null when it is not that JSON.</summary>
    public static Record? ParseRecord(string text)
    {
        try
        {
            using var json = JsonDocument.Parse(text.TrimStart('﻿'));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("At", out var at) || at.ValueKind != JsonValueKind.String || !at.TryGetDateTimeOffset(out var when))
            {
                return null;
            }
            return new Record(when, Strings(root, "Paths"), Strings(root, "Processes"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="live"/>, which Defender hid the exclusions from, with <paramref name="record"/>'s in their place, so it reads
    /// as what the last fix left. <paramref name="live"/> as it is when it was not hidden or there is no record.
    /// </summary>
    public static State WithRecord(State live, Record? record) =>
        live.Readable || record is null ? live : live with { Readable = true, Paths = record.Paths, Processes = record.Processes };

    /// <summary>
    /// Loads Defender's commands from the system's folder. Left to find them itself, pwsh 7 takes a module that is not marked for it through Windows PowerShell, and loads what it wrote for that from the temporary folder of the person.
    /// </summary>
    internal const string LoadDefender =
        "Import-Module -SkipEditionCheck -ErrorAction Stop -Name ([IO.Path]::Combine([Environment]::GetFolderPath('System'), 'WindowsPowerShell', 'v1.0', 'Modules', 'Defender', 'Defender.psd1'))\n";

    /// <summary>
    /// The elevated script: <see cref="LoadDefender"/>, then one <c>Add-MpPreference</c> line for each folder and each process, each as a string that
    /// pwsh takes literally (<see cref="ElevatedScript.Quoted"/>). Adding one that is there changes nothing. With
    /// <paramref name="recordPath"/> it ends by writing Get-MpPreference's exclusions there as JSON (<see cref="Record"/>), when it
    /// can read them, for the node, which cannot. Empty when there is nothing to add or write.
    /// </summary>
    public static string Script(IEnumerable<string> paths, IEnumerable<string> processes, string? recordPath = null)
    {
        var script = new StringBuilder();
        foreach (var path in paths)
        {
            script.Append("Add-MpPreference -ExclusionPath ").Append(Quote(path)).Append('\n');
        }
        foreach (var process in processes)
        {
            script.Append("Add-MpPreference -ExclusionProcess ").Append(Quote(process)).Append('\n');
        }
        if (recordPath is not null)
        {
            script.Append("$now = Get-MpPreference\n");
            script.Append("$seen = @($now.ExclusionPath) + @($now.ExclusionProcess)\n");
            script.Append("if ($now -and -not ($seen -match '^N/A')) { [pscustomobject]@{ At = (Get-Date).ToString('o'); Paths = @($now.ExclusionPath); Processes = @($now.ExclusionProcess) } | ConvertTo-Json -Compress | Set-Content -LiteralPath ")
                .Append(Quote(recordPath)).Append(" -Encoding utf8 }\n");
        }
        return script.Length == 0 ? "" : LoadDefender + script.ToString().TrimEnd('\n');
    }

    private static string Quote(string value) => ElevatedScript.Quoted(value);

    /// <summary>The dotnet root (the folder that holds <c>sdk</c>) from <c>dotnet --list-sdks</c>: <c>10.0.100 [C:\Program Files\dotnet\sdk]</c>; null when it lists none.</summary>
    public static string? SdkRoot(string listSdks)
    {
        foreach (var line in listSdks.Replace("\r", "").Split('\n'))
        {
            var open = line.IndexOf('[');
            var close = line.LastIndexOf(']');
            if (open >= 0 && close > open)
            {
                var sdk = line[(open + 1)..close].Trim().Replace('/', '\\').TrimEnd('\\');
                var cut = sdk.LastIndexOf('\\');
                if (cut > 0)
                {
                    return sdk[..cut];
                }
            }
        }
        return null;
    }
}
