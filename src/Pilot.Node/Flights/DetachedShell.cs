using System.Diagnostics;
using System.Text;
using Node.Lib.Processes;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A job's command line run so that it outlives the node. The start, the priority held on the whole tree and the group a
/// restarted node ends it by are all Node.Lib's <see cref="DetachedProcess"/> (SharpAstro/.github#19): on Windows a suspended child in a
/// named job object with the class limit set, outside the node's job object and with no window; on Linux <c>setsid</c> under <c>nice</c>
/// (and <c>ionice</c> for Idle), in a systemd user scope named for the group whenever one works. The output goes straight to the
/// log file and the wrapper writes the line's exit code to <c>exitPath</c> when it ends, so a node that was not there when the
/// job began can still read how it ended. The line itself is run as <see cref="ShellScript"/> runs it.
/// Node.Lib's <c>ContainedProcess</c> is the held-down counterpart, for children that must not outlive the node.
/// </summary>
public sealed class DetachedShell : IDisposable
{
    private readonly string[] _files;
    private readonly Func<nint, DetachedProcess> _start;
    private DetachedProcess? _started;

    private DetachedShell(string[] files, string shell, Func<nint, DetachedProcess> start)
    {
        _files = files;
        Shell = shell;
        _start = start;
    }

    /// <summary>
    /// What really runs the line, as the job's row (<see cref="Pilot.Contracts.JobRow.Shell"/>) and the first line of its log say:
    /// <c>pwsh</c>, <c>git-bash &lt;path&gt;</c> on Windows, the shell the wrapper runs under on Linux (<c>/bin/bash</c>, else <c>/bin/sh</c>).
    /// </summary>
    public string Shell { get; }

    /// <summary>The process whose number the job keeps taken (Windows, #2299), as a handle the caller holds: 0 is this process. A test names a stand-in.</summary>
    internal nint Starter { get; set; }

    /// <summary>The script files a Windows job runs from (the .ps1 first, then any .sh a bash line is written to): deleted on <see cref="Dispose"/>, and by the wrapper when it ends.</summary>
    public IReadOnlyList<string> Scripts => _files;

    /// <summary>The line's own script, which the row keeps (<see cref="Pilot.Contracts.JobRow.ScriptPath"/>) so a later node can delete it with its wrapper; null on Linux.</summary>
    public string? Script => _files.FirstOrDefault();

    /// <summary>What Node.Lib said it held for the start (<see cref="DetachedProcess.Report"/>); null before <see cref="Start"/> has run.</summary>
    public DetachedReport? Report => _started?.Report;

    /// <summary>
    /// The job's shell. The line is <see cref="ShellScript.Unwrap"/>ped, as a check's is: a job written as
    /// <c>pwsh -Command "...; exit $LASTEXITCODE"</c> is otherwise read twice, and the outer pwsh expands the inner's
    /// <c>$LASTEXITCODE</c> to nothing, so the job ends 0 whatever the line did (TIA1827, 2026-10-25).
    /// </summary>
    public static DetachedShell For(string jobId, string command, string cwd, string logPath, string exitPath, JobPriority priority = JobPriority.BelowNormal, IReadOnlyDictionary<string, string>? extra = null, string? notice = null, KeptLoop? loop = null, IReadOnlyList<ScriptReviewFile>? reviewed = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return new DetachedShell([], UnixShell(), _ => StartUnix(jobId, command, cwd, logPath, exitPath, priority, extra, notice, loop, reviewed));
        }
        var inner = Path.ChangeExtension(logPath, ".ps1");
        var outer = WrapperOf(inner);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        var windows = ShellScript.Windows(command, inner);
        var (line, shell) = (windows.Line, windows.Shell);
        // The shell is the first line of the log, written by the script before the line's own output.
        // A notice (the job's one line to its reader, see PlaneOutput.NoBuildNotice) follows it.
        var noticeLine = notice is null ? "" : $"Write-Output {Quote(notice)}\n";
        // The script files the review read are checked, and held, right before the line (#2128).
        var pins = ScriptPin.Pwsh(reviewed, Quote);
        File.WriteAllText(inner, Utf8Output + "\n" + $"Write-Output {Quote(ShellScript.LogHeader(shell))}\n" + noticeLine + pins + ShellScript.Body(line), utf8);
        var files = new List<string> { inner, outer };
        if (ShellScript.WriteSh(inner, windows.ShText) is { } sh)
        {
            files.Add(sh);
        }
        string? condition = null;
        if (loop is not null)
        {
            // The condition is a script of its own, built as the line's is: a bash or sh head is a .sh run by Git Bash, never WSL.
            condition = ConditionOf(inner);
            var cond = ShellScript.Windows(loop.Condition, condition);
            File.WriteAllText(condition, Utf8Output + "\n" + pins + ShellScript.Body(cond.Line), utf8);
            files.Add(condition);
            if (ShellScript.WriteSh(condition, cond.ShText) is { } condSh)
            {
                files.Add(condSh);
            }
        }
        File.WriteAllText(outer, WindowsWrapper(inner, outer, exitPath, extra, loop, condition, ScriptPin.Any(reviewed)), utf8);
        return new DetachedShell([.. files], shell, starter => StartWindows(outer, cwd, jobId, logPath, priority, starter));
    }

    /// <summary>The wrapper script beside a job's own <paramref name="script"/>.</summary>
    private static string WrapperOf(string script) => Path.ChangeExtension(script, WrapperSuffix);

    private const string WrapperSuffix = ".run.ps1";

    /// <summary>The id of the job whose wrapper <paramref name="commandLine"/> runs (it names <c>&lt;job id&gt;.run.ps1</c>); null for any other line.</summary>
    internal static string? JobOfWrapperLine(string? commandLine)
    {
        if (commandLine?.IndexOf(WrapperSuffix, StringComparison.OrdinalIgnoreCase) is not (> 0 and var end))
        {
            return null;
        }
        var start = commandLine.AsSpan(0, end).LastIndexOfAny("\\/\"' ") + 1;
        return start < end ? commandLine[start..end] : null;
    }

    /// <summary>The script of a kept job's restart condition, beside the job's own <paramref name="script"/>.</summary>
    private static string ConditionOf(string script) => Path.ChangeExtension(script, ".cond.ps1");

    /// <summary>Deletes a job's script and its wrapper, once the job has ended; a path of null, or files already gone, is nothing.</summary>
    public static void DeleteScripts(string? script)
    {
        if (script is not null)
        {
            var condition = ConditionOf(script);
            Delete([script, WrapperOf(script), condition, ShellScript.ShOf(script), ShellScript.ShOf(condition)]);
        }
    }

    /// <summary>
    /// Starts the job; the process is the shell's, left running if the node ends. This object holds the <see cref="DetachedProcess"/>
    /// and never disposes it: its Dispose disposes the <see cref="Process"/> returned here, which the caller still follows (on Linux
    /// holding it reaps the wrapper), and nothing else of it needs releasing.
    /// </summary>
    public Process Start()
    {
        _started = _start(Starter);
        return _started.Process ?? throw new InvalidOperationException("the job's process could not be opened");
    }

    /// <summary>
    /// The outer script: the line's own script is run by a pwsh of its own (an <c>exit</c> in it ends that pwsh, not this
    /// one), then its exit code is written, to a temporary name and moved, so a reader never sees half a number.
    /// </summary>
    internal static string WindowsWrapper(string inner, string outer, string exitPath, IReadOnlyDictionary<string, string>? extra = null, KeptLoop? loop = null, string? condition = null, bool pinned = false)
    {
        var run = $"& pwsh -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {Quote(inner)}\n" +
            "$code = if ($null -ne $LASTEXITCODE) { $LASTEXITCODE } else { 1 }\n";
        // The .sh files of a bash or sh headed line and condition sit beside their .ps1; Remove-Item -Force is quiet about one that is not there.
        var names = new List<string> { inner, outer, ShellScript.ShOf(inner) };
        if (condition is not null)
        {
            names.Add(condition);
            names.Add(ShellScript.ShOf(condition));
        }
        var cleanup = string.Join(", ", names.Select(Quote));
        var tail =
            $"[System.IO.File]::WriteAllText({Quote(exitPath + ".tmp")}, \"$code\")\n" +
            $"Move-Item -LiteralPath {Quote(exitPath + ".tmp")} -Destination {Quote(exitPath)} -Force\n" +
            $"Remove-Item -LiteralPath {cleanup} -Force -ErrorAction SilentlyContinue\n" +
            "exit $code\n";
        string body;
        if (loop is null || condition is null)
        {
            body = run + tail;
        }
        else
        {
            // The loop stays in this one wrapper, the group's direct child for the whole job. The exit file is written once, after the last run,
            // so the node never reads a run's code as the job's end while the wrapper still restarts it.
            var stopFile = loop.StopFile is null ? "" : $" -or (Test-Path -LiteralPath {Quote(loop.StopFile)})";
            var asked = $"((Test-Path -LiteralPath {Quote(loop.Marker)}){stopFile})";
            var pause = Math.Max(0, (long)loop.Pause.TotalMilliseconds);
            body =
                "$restarts = 0\n" +
                "while ($true) {\n" +
                Indent(run) +
                $"    if {asked} {{ break }}\n" +
                $"    if ($restarts -ge {loop.Max}) {{ break }}\n" +
                $"    & pwsh -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File {Quote(condition)}\n" +
                // A condition that found a reviewed file changed ran nothing: the job ends with that code, not the line's.
                (pinned ? $"    if ($LASTEXITCODE -eq {ScriptPin.ChangedExitCode}) {{ $code = $LASTEXITCODE }}\n" : "") +
                "    if ($LASTEXITCODE -ne 0) { break }\n" +
                "    $restarts++\n" +
                $"    Write-Output \"pilot: kept job restart $restarts of {loop.Max} after exit $code\"\n" +
                $"    Start-Sleep -Milliseconds {pause}\n" +
                $"    if {asked} {{ break }}\n" +
                "}\n" +
                tail;
        }
        return $"{Utf8Output}\n{EnvironmentLines(extra)}{body}";
    }

    private static string Indent(string lines) => string.Concat(lines.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => "    " + l + "\n"));

    /// <summary>
    /// The first line of both scripts: their output is UTF-8, which the log is read as. Without it, on a machine whose console
    /// code page is not UTF-8, a job's non-ASCII output (pwsh's, or a native child's on the inherited console) reached the log
    /// in the OEM code page and read as U+FFFD (windows-latest on #357).
    /// </summary>
    private const string Utf8Output = "try { [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false) } catch { }";

    /// <summary>The build environment (<see cref="BuildEnvironment"/>) as the wrapper sets it, one <c>$env:</c> line each.</summary>
    private static string EnvironmentLines(IReadOnlyDictionary<string, string>? extra) =>
        string.Concat(BuildEnvironment.Variables.Concat(extra ?? new Dictionary<string, string>()).Select(v => $"$env:{v.Key} = {Quote(v.Value)}{Environment.NewLine}"));

    // pwsh ends a single-quoted string at a curly quote too, so each of those is doubled like the plain one.
    private static string Quote(string text) => "'" + string.Concat(text.Select(c => ShellLine.SingleQuote(c) ? $"{c}{c}" : $"{c}")) + "'";

    private static string ShQuote(string text) => "'" + text.Replace("'", @"'\''", StringComparison.Ordinal) + "'";

    /// <summary>The options a job is started with: its priority, the group a restarted node ends it by, and the log as its output.</summary>
    internal static DetachedOptions OptionsOf(string jobId, string logPath, JobPriority priority) => new()
    {
        Priority = priority.Detached(),
        GroupName = JobName(jobId, logPath),
        OutputPath = logPath,
    };

    private static DetachedProcess StartUnix(string jobId, string command, string cwd, string logPath, string exitPath, JobPriority priority, IReadOnlyDictionary<string, string>? extra, string? notice, KeptLoop? loop, IReadOnlyList<ScriptReviewFile>? reviewed)
    {
        // The log exists when Start returns; Node.Lib's shell opens (truncates) it a moment later.
        File.WriteAllBytes(logPath, []);
        var start = UnixStart(command, cwd, logPath, exitPath, extra, notice, loop, reviewed);
        ProcessStarts.Observe("job", start);
        return DetachedProcess.Start(start.FileName, [.. start.ArgumentList], cwd, EnvironmentOf(extra), OptionsOf(jobId, logPath, priority));
    }

    private static string? BashPath() => new[] { "/bin/bash", "/usr/bin/bash" }.FirstOrDefault(File.Exists);

    /// <summary>The shell a Linux job's line runs under: the wrapper's, bash where it exists, else <c>/bin/sh</c>.</summary>
    internal static string UnixShell() => BashPath() ?? "/bin/sh";

    /// <summary>
    /// What a Linux job runs: the shell with the wrapper, in the build environment. Node.Lib puts <c>setsid</c>, the scope and
    /// <c>nice</c> in front of it, and its output prelude closes the descriptors and opens the log, so the wrapper does neither.
    /// </summary>
    internal static ProcessStartInfo UnixStart(string command, string cwd, string logPath, string exitPath, IReadOnlyDictionary<string, string>? extra = null, string? notice = null, KeptLoop? loop = null, IReadOnlyList<ScriptReviewFile>? reviewed = null)
    {
        // The shell is the first line of the log: written before the line's own output.
        var noticeLine = notice is null ? "" : $"printf '%s\\n' {ShQuote(notice)}\n";
        // The reviewed files are checked in the subshell the line, and the condition, each runs in (#2128).
        var pins = ScriptPin.Sh(reviewed, ShQuote);
        var exit = $"echo \"$code\" > {ShQuote(exitPath + ".tmp")} && mv -f {ShQuote(exitPath + ".tmp")} {ShQuote(exitPath)}\nexit $code\n";
        string wrapper;
        if (loop is null)
        {
            wrapper = $"( printf '%s\\n' {ShQuote(ShellScript.LogHeader(UnixShell()))}\n{noticeLine}{pins}{command}\n) </dev/null\ncode=$?\n" + exit;
        }
        else
        {
            // One sh for the whole job: the loop never leaves the group's direct child. The exit file is written once, after the last run.
            var stopFile = loop.StopFile is null ? "" : $" || [ -e {ShQuote(loop.StopFile)} ]";
            var asked = $"[ -e {ShQuote(loop.Marker)} ]{stopFile}";
            var seconds = loop.Pause.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);
            wrapper =
                $"restarts=0\nwhile :; do\n( printf '%s\\n' {ShQuote(ShellScript.LogHeader(UnixShell()))}\n{noticeLine}{pins}{command}\n) </dev/null\ncode=$?\n" +
                $"if {asked}; then break; fi\n" +
                $"if [ \"$restarts\" -ge {loop.Max} ]; then break; fi\n" +
                (pins.Length == 0
                    ? $"( {loop.Condition}\n) </dev/null || break\n"
                    : $"( {pins}{loop.Condition}\n) </dev/null || {{ [ $? -ne {ScriptPin.ChangedExitCode} ] || code={ScriptPin.ChangedExitCode}; break; }}\n") +
                "restarts=$((restarts+1))\n" +
                $"printf '%s\\n' \"pilot: kept job restart $restarts of {loop.Max} after exit $code\"\n" +
                $"sleep {seconds}\n" +
                $"if {asked}; then break; fi\n" +
                "done\n" + exit;
        }
        var start = new ProcessStartInfo(UnixShell());
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add(wrapper);
        start.WorkingDirectory = cwd;
        start.UseShellExecute = false;
        BuildEnvironment.Apply(start);
        foreach (var (name, value) in extra ?? new Dictionary<string, string>())
        {
            start.Environment[name] = value;
        }
        return start;
    }

    /// <summary>The build environment plus the job's own variables, as the changes Node.Lib applies to its own environment.</summary>
    private static Dictionary<string, string?> EnvironmentOf(IReadOnlyDictionary<string, string>? extra)
    {
        var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in BuildEnvironment.Variables)
        {
            environment[name] = value;
        }
        foreach (var (name, value) in extra ?? new Dictionary<string, string>())
        {
            environment[name] = value;
        }
        return environment;
    }

    /// <summary>The group's name: the job's id and a hash of its log path, so two nodes on one machine that both have a <c>j1</c> never share one.</summary>
    internal static string JobName(string jobId, string logPath) =>
        $"pilot-job-{jobId}-{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(logPath)))[..12]}";

    /// <summary>
    /// Ends every process of a job's group (<c>pilot-job-&lt;id&gt;-&lt;hash of the log path&gt;</c>), found by name so a restarted node
    /// reaches a job it did not start; walking parent pids misses a descendant whose parent already exited. Windows: the named job
    /// object; Linux: the systemd scope when there is one, and no process group. False when there is no such group.
    /// </summary>
    internal static bool TerminateJob(string jobId, string logPath, int? pid = null) => DetachedProcess.TryEndGroup(JobName(jobId, logPath), pid);

    /// <summary>A job's group by the name <see cref="TerminateJob"/> ends it by: its members and the CPU time it has used.</summary>
    internal static DetachedGroupMembers ReadGroup(string jobId, string logPath, int? pid = null) => DetachedProcess.ReadGroup(JobName(jobId, logPath), pid);

    private static DetachedProcess StartWindows(string outer, string cwd, string jobId, string logPath, JobPriority priority, nint starter)
    {
        string[] args = ["-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", outer];
        var observed = new ProcessStartInfo("pwsh") { WorkingDirectory = cwd };
        foreach (var arg in args)
        {
            observed.ArgumentList.Add(arg);
        }
        ProcessStarts.Observe("job", observed);
        // The log exists when Start returns, as on Linux: when Node.Lib cannot open it the job still starts and the row has a file to read, instead of the start failing on a missing one.
        File.WriteAllBytes(logPath, []);
        // The wrapper sets the build environment itself, so the change set is empty.
        var started = DetachedProcess.Start("pwsh", args, cwd, new Dictionary<string, string?>(), OptionsOf(jobId, logPath, priority));
        // The wrapper keeps the starter's number taken while it runs (#2299).
        StarterNumber.KeepIn(started.Process, starter);
        // A job no restarted node could end by name never runs: the group is what ends its tree. A priority or breakaway
        // that did not hold does not fail the start.
        var group = started.Report.Of(DetachedHold.Group);
        if (group is not { Status: LimitStatus.Applied })
        {
            var why = group?.ToString() ?? "group: not reported";
            try
            {
                started.Process?.Kill(entireProcessTree: true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Gone already.
            }
            started.Dispose();
            throw new InvalidOperationException(why);
        }
        return started;
    }

    public void Dispose() => Delete(_files);

    private static void Delete(IEnumerable<string> files)
    {
        foreach (var file in files)
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file left behind: the job's folder is the node's, and a later run of the id writes it anew.
            }
        }
    }
}
