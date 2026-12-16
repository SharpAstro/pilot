using Shouldly;
using System.Diagnostics;

namespace Pilot.Node.Tests;

/// <summary>The one real-git runner for a test's setup helpers. A failure says why: command, folder, exit code (an NTSTATUS in hex), stdout and stderr (#1431).</summary>
internal static class HelperGit
{
    /// <summary>Runs git in <paramref name="cwd"/> through <see cref="TestEnvironment.Start"/> and returns trimmed stdout, or throws with <see cref="Describe"/>.</summary>
    internal static string Run(string cwd, string[] args, IReadOnlyDictionary<string, string>? env = null, string? kind = null)
    {
        var (code, output, error) = Execute(cwd, args, env, kind);
        if (code == 0)
        {
            return output.Trim();
        }

        var message = Describe(args, cwd, code, output, error);
        if (IsSubcommand(args, "commit"))
        {
            // A commit that found nothing staged prints only on stdout; show what git saw.
            try
            {
                var (_, status, statusError) = Execute(cwd, ["status", "--short"], env, kind);
                message = WithStatus(message, status, statusError);
            }
            catch (Exception e)
            {
                message += $"{Environment.NewLine}git status --short failed: {e.Message}";
            }
        }

        throw new InvalidOperationException(message);
    }

    /// <summary>The failure message: pure, so it is testable without a process.</summary>
    internal static string Describe(IEnumerable<string> args, string folder, int exitCode, string stdout, string stderr)
    {
        var code = exitCode < 0 ? $"{exitCode} (0x{unchecked((uint)exitCode):X8})" : exitCode.ToString();
        return $"git {string.Join(' ', args)} in '{folder}' exited {code}{Environment.NewLine}"
            + $"stderr: {stderr.Trim()}{Environment.NewLine}stdout: {stdout.Trim()}";
    }

    /// <summary>The failure message with what <c>git status --short</c> showed appended: pure, so it is testable without a process.</summary>
    internal static string WithStatus(string message, string status, string statusError) =>
        $"{message}{Environment.NewLine}git status --short:{Environment.NewLine}{status.Trim()}{statusError.Trim()}";

    /// <summary>True when <paramref name="subcommand"/> is git's subcommand: the first argument that is not an option, skipping the value of each <c>-c</c> and <c>-C</c>.</summary>
    internal static bool IsSubcommand(IEnumerable<string> args, string subcommand)
    {
        var skipNext = false;
        foreach (var arg in args)
        {
            if (skipNext)
            {
                skipNext = false;
            }
            else if (arg is "-c" or "-C")
            {
                skipNext = true;
            }
            else if (!arg.StartsWith('-'))
            {
                return arg == subcommand;
            }
        }

        return false;
    }

    /// <summary>Runs git without throwing on a non-zero exit and returns the exit code, stdout and stderr; <paramref name="input"/> is written to stdin when given.</summary>
    internal static (int Code, string Output, string Error) Execute(string cwd, string[] args, IReadOnlyDictionary<string, string>? env = null, string? kind = null, string? input = null)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null, CreateNoWindow = true, UseShellExecute = false };
        if (env is not null)
        {
            foreach (var (key, value) in env)
            {
                start.Environment[key] = value;
            }
        }

        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var process = TestEnvironment.Start(start, kind).ShouldNotBeNull();
        // Both pipes drain concurrently, so a full stderr cannot block stdout.
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        if (input is not null)
        {
            process.StandardInput.Write(input);
            process.StandardInput.Close();
        }

        // Bounded: the exit and both reads are awaited on tasks with one deadline, so a pipe held by a stray grandchild fails this
        // one test instead of hanging the whole host (#1511).
        var exited = Flights.ProcessContainment.WaitForExitAsync(process, WaitBudget, TimeProvider.System, CancellationToken.None);
        var all = Task.WhenAll(exited, output, error);
        // The exit wait's answer counts (PIL1516:R1.1): false means it gave up and ended the tree, which is a timeout here too.
        if (!all.Wait(WaitBudget) || !exited.Result)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone: nothing to kill.
            }

            throw new TimeoutException($"git {string.Join(' ', args)} in '{cwd}' did not finish within {WaitBudget.TotalSeconds:0} s (exit and output reads); its process tree was killed.");
        }

        return (process.ExitCode, output.Result, error.Result);
    }

    /// <summary>The deadline for one git run's exit and output reads: well above a slow Windows git run (100 to 400 ms typical), under WaitBudgetTests' 30 s ceiling.</summary>
    internal static readonly TimeSpan WaitBudget = TimeSpan.FromSeconds(20);
}
