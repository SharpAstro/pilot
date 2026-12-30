using Pilot.Contracts;
using Shouldly;
using System.Runtime.CompilerServices;

namespace Pilot.Node.Tests;

internal static class TestEnvironment
{
    /// <summary>
    /// The tests' CLI is a human's unless a test says otherwise: whoever runs them (a Claude session's tool has CLAUDECODE in its
    /// environment, which would make every <c>pilot</c> the tests run an assistant's, its your-only commands waiting on a card).
    /// </summary>
    [ModuleInitializer]
    internal static void ClearClaudeCode() => Environment.SetEnvironmentVariable("CLAUDECODE", null);

    /// <summary>No test reads the machine's own claude.ai login: <see cref="Pilot.Node.Sessions.ClaudeCli.StartInfo"/> reads it only when the key is set.</summary>
    [ModuleInitializer]
    internal static void ClearApiKey() => Environment.SetEnvironmentVariable(Pilot.Node.Sessions.ClaudeLogin.ApiKeyVariable, null);

    /// <summary>
    /// No test asks the node that runs on this machine: a command to another node asks this machine's own who is speaking (<c>pilot --node ...</c>), and without <c>--node-socket</c> that would be the developer's.
    /// </summary>
    [ModuleInitializer]
    internal static void KeepOffThisMachinesNode() => Environment.SetEnvironmentVariable(NodeSocket.EnvironmentVariable, Path.Combine(Path.GetTempPath(), "pilot-tests-no-node.sock"));

    /// <summary>
    /// The tests' stores write without waiting for the disk (<see cref="FileJournal.DiskFlush"/>): a stalled runner disk took 16.8 s of
    /// FileJournalTests' compaction test, which runs in about 1 s (pilot #1566). No test cuts the power, the one case the wait is for.
    /// </summary>
    [ModuleInitializer]
    internal static void NoDiskFlush() => FileJournal.DiskFlush = false;

    // The tests that start real processes (#933, leg 1: report only): each start's test and kind, written at the run's end.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<string, int>> _starts = new();

    /// <summary>
    /// Records which test starts which kind of real process (git, gh, claude, a job's shell, a check), through the node's one hook
    /// (<see cref="ProcessStarts"/>). A unit test runs in memory against fakes; the report lists the ones that do not, for #933 to move
    /// onto fakes or into an integration category. Written at the end of the run (<see cref="ProcessStartReport"/>), next to the tests.
    /// </summary>
    [ModuleInitializer]
    internal static void WatchProcessStarts()
    {
        var mode = ProcessStartGuard.ModeFor(Environment.GetEnvironmentVariable("PILOT_TEST_PROCESS_GUARD"));
        ProcessStarts.Observer = (kind, start) =>
        {
            // A test that only wants to see what would be started (CatchingStarts) is handed it here and the throw ends the start, in
            // either mode: no process exists, so it is neither counted nor reported.
            if (_catching.Value is { } caught)
            {
                caught(start);
                throw new ProcessStartCaughtException();
            }
            // Counted for the stall readings first: a start holds its thread until the process exists, and on Windows the runtime lets
            // one start run at a time (#794), so a burst of them can leave the pool no thread to run a probe on (#801).
            ProcessStall.NoteStart();
            // The node's own request handlers run on threads that carry no test (Kestrel starts them without the test's context), so a
            // start there is the test that started the node (CarryOwner, from NodeHarness), or else the test whose folder it runs in: see OwnFolder.
            var current = CurrentTest() ?? _carried.Value ?? OwnerOf(start.WorkingDirectory);
            var test = current?.Name;
            // Written first, so the report names the start even when the guard throws (a node path that catches the throw would
            // otherwise hide it). A start a guard test provokes on purpose (ProvokingAStart) is checked but not written.
            if (!_provoking.Value && ProcessStartGuard.Verdict(kind, ProcessStartGuard.Command(start), test, current?.Traits) is not null)
            {
                // A start with no test is named by its command and working folder, so its source (a fixture, a background loop) can be traced.
                // The Pilot frames of the stack follow it (the test's own frames are absent where the work runs on the node's threads).
                _starts.GetOrAdd(test ?? $"(no test: a fixture or a background loop) {ProcessStartGuard.Command(start)} in {start.WorkingDirectory} via {Where()}", _ => new()).AddOrUpdate(kind, 1, (_, n) => n + 1);
            }
            ProcessStartGuard.Check(kind, ProcessStartGuard.Command(start), test, current?.Traits, mode);
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => WriteProcessStartReport();
    }

    private static readonly AsyncLocal<Action<System.Diagnostics.ProcessStartInfo>?> _catching = new();

    /// <summary>
    /// While the returned scope is open on this flow, each start the node's code is about to make is given to <paramref name="caught"/> and
    /// then ended by a <see cref="ProcessStartCaughtException"/>, so a test reads how the node starts a program with no process started.
    /// </summary>
    internal static IDisposable CatchingStarts(Action<System.Diagnostics.ProcessStartInfo> caught)
    {
        _catching.Value = caught;
        return new CatchScope();
    }

    private sealed class CatchScope : IDisposable
    {
        public void Dispose() => _catching.Value = null;
    }

    private static readonly AsyncLocal<bool> _provoking = new();

    /// <summary>
    /// For the guard's own tests: while the returned scope is open on this flow, a start the observer refuses still throws but is not
    /// written to the report, since the test provokes it on purpose and expects the throw (a report line would fail CI's process-start step).
    /// </summary>
    internal static IDisposable ProvokingAStart()
    {
        _provoking.Value = true;
        return new ProvokeScope();
    }

    private sealed class ProvokeScope : IDisposable
    {
        public void Dispose() => _provoking.Value = false;
    }

    /// <summary>
    /// How a test's own helper starts a process (its <c>Git(...)</c> that seeds a repo, a probe): through the same hook as the node's starts, so the report
    /// counts it too. Its kind is the program with <c> (test helper)</c> after it, to tell it from a start the node under test made.
    /// </summary>
    internal static System.Diagnostics.Process? Start(System.Diagnostics.ProcessStartInfo start, string? kindSuffix = null)
    {
        ProcessStarts.Observe($"{Path.GetFileNameWithoutExtension(start.FileName)} ({kindSuffix ?? "test helper"})", start);
        return System.Diagnostics.Process.Start(start);
    }

    /// <summary>A test a start is counted against: its display name and its traits (the method's and its class's).</summary>
    internal sealed record Owner(string Name, IReadOnlyDictionary<string, IReadOnlyCollection<string>> Traits);

    /// <summary>The test running on this flow, or null outside one (a fixture, or a thread that carries no test).</summary>
    internal static Owner? CurrentTest() => Xunit.TestContext.Current.Test is { } running ? new Owner(running.TestDisplayName, running.Traits) : null;

    private static readonly AsyncLocal<Owner?> _carried = new();

    /// <summary>
    /// Names <paramref name="owner"/> as the test of every start made from here on in this flow, where no test is running: what a test node's
    /// request middleware does (NodeHarness), since Kestrel runs a request on a thread that carries no test, though the test that started the
    /// node made it. A running test still names itself first.
    /// </summary>
    internal static void CarryOwner(Owner owner) => _carried.Value = owner;

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Owner> _folders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Names the current test as the owner of <paramref name="folder"/> (a node's folder, a seeded repo's root): a git the node runs there on
    /// a request handler's thread, which carries no test, is then the test's start. Call it from the test's own thread (its constructor,
    /// <c>InitializeAsync</c> or body); with no test running it records nothing.
    /// </summary>
    internal static void OwnFolder(string folder)
    {
        if (Xunit.TestContext.Current.Test is { } test)
        {
            _folders[Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder))] = new Owner(test.TestDisplayName, test.Traits);
        }
    }

    private static Owner? OwnerOf(string? workingDirectory)
    {
        for (var at = string.IsNullOrEmpty(workingDirectory) ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(workingDirectory)); at is not null; at = Path.GetDirectoryName(at))
        {
            if (_folders.TryGetValue(at, out var owner))
            {
                return owner;
            }
        }
        return null;
    }

    private static string Where() => string.Join(" < ", new System.Diagnostics.StackTrace(1, false).GetFrames()
        .Select(f => f.GetMethod()).Where(m => m?.DeclaringType?.FullName?.StartsWith("Pilot.", StringComparison.Ordinal) == true)
        .Select(m => $"{m.ShouldNotBeNull().DeclaringType.ShouldNotBeNull().Name}.{m.Name}").Take(8));

    /// <summary>The report: one line per test that started a process, with how many of each kind; empty when none did.</summary>
    internal static string ProcessStartReport() =>
        string.Join('\n', _starts.OrderByDescending(t => t.Value.Values.Sum()).Select(t => $"{t.Value.Values.Sum(),5}  {t.Key}  ({string.Join(", ", t.Value.OrderBy(k => k.Key).Select(k => $"{k.Key} {k.Value}"))})"));

    /// <summary>
    /// Writes the report next to the test assembly (or to PILOT_TEST_PROCESS_REPORT), once the run ends. A run in which nothing started a process
    /// writes none, and removes the one an earlier run left: a file there means this run started processes (CI says "No test started a real process" without it).
    /// </summary>
    internal static void WriteProcessStartReport()
    {
        var path = Environment.GetEnvironmentVariable("PILOT_TEST_PROCESS_REPORT") is { Length: > 0 } given ? given : Path.Combine(AppContext.BaseDirectory, "process-starts.txt");
        try
        {
            if (_starts.IsEmpty)
            {
                File.Delete(path);
                return;
            }
            File.WriteAllText(path, $"{_starts.Count} tests started real processes (#933)\n" + ProcessStartReport() + "\n");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// No test's session start waits on the memory of the machine it runs on (#934's gate read it, so 13 start tests failed on a machine
    /// with under 1.5 GB free, and passed on one with more). A gate built with no free memory of its own reads none, as on a machine
    /// where it cannot be read; the tests of the memory wait give theirs the free memory they mean.
    /// </summary>
    [ModuleInitializer]
    internal static void KeepStartsOffMachineMemory() => Pilot.Node.Flights.AdmissionGate.MachineFreeMemory = () => null;

    /// <summary>
    /// No test's git may reach GitHub or prompt for credentials (#462: a checkout whose origin was the real GitHub URL, with no
    /// per-test redirect, made every plane's <c>git fetch origin</c> go to the network for minutes on a developer machine while CI
    /// passed). Every git the tests start gets a redirect of https://github.com/ to a local path that does not exist, so it fails
    /// at once. It is the shortest insteadOf prefix, and git takes the longest match, so a test's own per-repo insteadOf (to a
    /// local bare copy) still wins, and a localhost server (LfsTests) is untouched.
    /// </summary>
    [ModuleInitializer]
    internal static void KeepGitOffline()
    {
        Environment.SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0");
        Environment.SetEnvironmentVariable("GCM_INTERACTIVE", "never");

        var count = int.TryParse(Environment.GetEnvironmentVariable("GIT_CONFIG_COUNT"), out var n) && n >= 0 ? n : 0;
        var nowhere = Path.Combine(Path.GetTempPath(), "pilot-tests-no-github-offline").Replace('\\', '/');
        // Git's automatic maintenance is off for every git the tests start (#1063). A test repo's commit can start 'git maintenance run
        // --auto' (or gc --auto), which detaches and keeps writing .git/objects/maintenance.lock after the command returns, so a test's
        // Dispose walking .git raced it (FileNotFoundException on maintenance.lock, run 43659977318). Pairs are appended, never overwritten.
        (string Key, string Value)[] pairs =
        [
            ($"url.{nowhere}/.insteadOf", "https://github.com/"),
            ("gc.auto", "0"),
            ("maintenance.auto", "false"),
            ("gc.autoDetach", "false"),
        ];
        foreach (var (key, value) in pairs)
        {
            Environment.SetEnvironmentVariable($"GIT_CONFIG_KEY_{count}", key);
            Environment.SetEnvironmentVariable($"GIT_CONFIG_VALUE_{count}", value);
            count++;
        }
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", count.ToString());
    }
}

/// <summary>A start ended before it was made, for a test that reads it (<see cref="TestEnvironment.CatchingStarts"/>).</summary>
internal sealed class ProcessStartCaughtException : Exception;
