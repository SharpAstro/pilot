using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A leg's check runs as written: quotes, pipes and all.</summary>
[Trait("Category", "Slow")]
public sealed class CheckRunnerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The limit on one real shell check here, in milliseconds: a check that never ends fails its own test instead of hanging the host until the blame timeout
    /// takes the whole shard (#1511: AFailingCommandFails and AProgramsExitCodeIsTheChecks hung windows-latest so, on main too).
    /// </summary>
    private const int TestTimeout = 60_000;

    [Theory]
    [InlineData("Catastrophic failure: Test process did not respond within 60 seconds\nNo test matches the given testcase filter `X`", true)]
    [InlineData("The test host did not connect within the launch timeout\nNo test matches the given testcase filter `X`", true)]
    [InlineData("No test matches the given testcase filter `FullyQualifiedName~Nope`", false)]
    [InlineData("Passed! - Failed: 0, Passed: 3\nNo test matches the given testcase filter `X`", false)]
    [InlineData("Failed! - Failed: 1, Passed: 2\nTest process did not respond within 60 seconds", false)]
    public void ATailWithALaunchTimeoutLineIsATestHostThatNeverLaunched(string tail, bool expected) =>
        new CheckRun(1, tail).TestHostNeverLaunched.ShouldBe(expected);

    [Fact]
    public void APassingRunIsNeverATestHostThatNeverLaunched() =>
        new CheckRun(0, "Test process did not respond within 60 seconds").TestHostNeverLaunched.ShouldBeFalse();

    /// <summary>
    /// A quoted | is an argument, not a pipe: a test filter such as <c>--filter "A|B"</c> went to cmd with its quotes
    /// escaped the .NET way (\"), which cmd does not read, so it piped on it and every such check failed (2026-10-24).
    /// The node runs no cmd now; the line is written into a pwsh script as it is.
    /// </summary>
    [Fact(Timeout = TestTimeout)]
    public async Task AQuotedPipeIsPassedNotPiped()
    {
        var run = await new ShellCheckRunner().RunAsync(OperatingSystem.IsWindows() ? "echo \"A|B\"" : "echo 'A|B'", Path.GetTempPath(), TestContext.Current.CancellationToken);

        run.Passed.ShouldBeTrue(run.Tail);
        run.Tail.ShouldContain("A|B");
    }

    /// <summary>The same commands through the node's job path (<see cref="JobCheckRunner"/>): quoting, exit codes and the last command deciding hold.</summary>
    [Theory]
    [InlineData("echo \"A|B\"", "echo 'A|B'", 0)]
    [InlineData("exit 3", "exit 3", 3)]
    [InlineData("git --no-such-option", "git --no-such-option", 129)]
    [InlineData("git --no-such-option; git --version", "git --no-such-option; git --version", 0)]
    public async Task TheJobPathRunsTheSameCommandsAsTheShellPath(string windows, string other, int exit)
    {
        var root = Path.Combine(Path.GetTempPath(), "p2c-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var jobs = new JobRunner(state, new NodeOptions(Path.Combine(root, "n.sock"), Path.Combine(root, "data")), TimeProvider.System);
        await jobs.StartAsync(Ct);
        await jobs.Recovered.WaitAsync(TimeSpan.FromSeconds(120), Ct); // budget: a saturated machine starts git, pwsh and the launch late; only a failing test waits it out (#743)
        try
        {
            var run = await new JobCheckRunner(jobs).RunAsync(OperatingSystem.IsWindows() ? windows : other, root, Ct, "TIA1", "parser");

            run.ExitCode.ShouldBe(exit, run.Tail);
            if (exit == 0 && windows.Contains("A|B"))
            {
                run.Tail.ShouldContain("A|B");
            }
        }
        finally
        {
            await jobs.StopAsync(CancellationToken.None);
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact(Timeout = TestTimeout)]
    public async Task AFailingCommandFails()
    {
        var run = await new ShellCheckRunner().RunAsync("exit 3", Path.GetTempPath(), TestContext.Current.CancellationToken);

        run.Passed.ShouldBeFalse();
        run.ExitCode.ShouldBe(3);
    }

    /// <summary>A program's own exit code is the check's, not pwsh's 0 or 1 for a script that ends without exit.</summary>
    [Fact(Timeout = TestTimeout)]
    [Trait("Category", "Slow")]
    public async Task AProgramsExitCodeIsTheChecks()
    {
        var run = await new ShellCheckRunner().RunAsync("git --no-such-option", Path.GetTempPath(), TestContext.Current.CancellationToken);

        run.Passed.ShouldBeFalse();
        run.ExitCode.ShouldBe(129);
    }

    /// <summary>A line that fails before one that passes is a pass, as a shell's last command decides.</summary>
    [Fact(Timeout = TestTimeout)]
    public async Task TheLastCommandDecides()
    {
        var run = await new ShellCheckRunner().RunAsync("git --no-such-option; git --version", Path.GetTempPath(), TestContext.Current.CancellationToken);

        run.Passed.ShouldBeTrue(run.Tail);
    }

    /// <summary>
    /// A check whose shell exits while a process it started still holds its output ends within <see cref="ShellCheckRunner.ReadGrace"/> of the exit with what
    /// was read, instead of waiting for that process (#1511). Linux and macOS: the grace is the only thing that frees the read (sleep 30 against the 25 s bound), so the
    /// held-open note must be in the tail. Windows: Node.Lib's ending read stream usually frees it first, so this proves the bound there.
    /// </summary>
    [Fact(Timeout = TestTimeout)]
    public async Task ACheckWhoseChildHoldsItsOutputEndsWithinTheReadGrace()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"check-held-{Guid.NewGuid():N}.pid");
        var command = OperatingSystem.IsWindows()
            ? $"$p = Start-Process pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep 30' -PassThru -NoNewWindow; Set-Content -Path '{marker}' -Value $p.Id; 'held'"
            : $"sleep 30 & echo $! > '{marker}'; echo held";
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var run = await new ShellCheckRunner().RunAsync(command, Path.GetTempPath(), TestContext.Current.CancellationToken);
            watch.Stop();

            run.Passed.ShouldBeTrue(run.Tail);
            run.Tail.ShouldContain("held");
            watch.Elapsed.ShouldBeLessThan(ShellCheckRunner.ReadGrace + TimeSpan.FromSeconds(15));
            if (!OperatingSystem.IsWindows())
            {
                run.Tail.ShouldEndWith(ShellCheckRunner.HeldOpenNote);
            }
        }
        finally
        {
            await EndByPidFileAsync(marker);
        }
    }

    // Ends the sleeping child by the pid it wrote, so nothing is left running, then deletes the marker.
    private static async Task EndByPidFileAsync(string marker)
    {
        try
        {
            if (File.Exists(marker) && int.TryParse((await ReadSharedAsync(marker, CancellationToken.None)).Trim(), out var pid))
            {
                using var process = System.Diagnostics.Process.GetProcessById(pid);
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
        await DeleteQuietlyAsync(marker);
    }

    /// <summary>
    /// A check given up from outside ends with everything it started: only the time budget's kill took the tree before,
    /// so a cancelled check's Pilot.Node.Tests.exe went on running and held the plane's DLLs (PIL446, PIL474, 2026-10-31).
    /// </summary>
    [Fact(Timeout = 60_000)]
    public async Task ACancelledCheckEndsTheProcessesItStarted()
    {
        var marker = Path.Combine(Path.GetTempPath(), $"check-child-{Guid.NewGuid():N}.pid");
        // Written under another name and renamed into place, so the marker exists only once it is whole and closed: polled
        // while Set-Content still held it, the read and then the cleanup's delete failed on the lock (#532's CI, 2026-10-31).
        // The rename is not the end of it: Defender or the indexer scanning the new file, or Move-Item's own handle, can hold the
        // marker for a moment after it exists, so it is read with sharing allowed and an IOException retried for a few seconds,
        // and the cleanup's delete retries the same way (#807, merge-queue run 42228164252).
        var command = OperatingSystem.IsWindows()
            ? $"$p = Start-Process pwsh -ArgumentList '-NoProfile','-Command','Start-Sleep 120' -PassThru -NoNewWindow; Set-Content -Path '{marker}.tmp' -Value $p.Id; Move-Item '{marker}.tmp' '{marker}'; Start-Sleep 120"
            : $"sleep 120 & echo $! > '{marker}.tmp' && mv '{marker}.tmp' '{marker}'; wait";
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var run = new ShellCheckRunner().RunAsync(command, Path.GetTempPath(), cancel.Token);
        try
        {
            while (!File.Exists(marker))
            {
                run.IsCompleted.ShouldBeFalse();
                await Task.Delay(100, Ct);
            }
            var child = int.Parse((await ReadSharedAsync(marker, Ct)).Trim());

            await cancel.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(run);

            using var gone = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (Alive(child))
            {
                await Task.Delay(100, gone.Token);
            }
        }
        finally
        {
            // Best effort: a failed cleanup must not hide how the test itself ended. A lock still held is retried briefly first.
            foreach (var file in new[] { marker, marker + ".tmp" })
            {
                await DeleteQuietlyAsync(file);
            }
        }
    }

    /// <summary>How long a file another process may still hold is waited out, and how often it is tried again.</summary>
    private static readonly TimeSpan HeldFileDeadline = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan HeldFileRetry = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Reads <paramref name="path"/> while another process may still hold it (Defender or the indexer scanning a file that was
    /// just created, a Move-Item handle not yet closed): opened with sharing allowed, and an <see cref="IOException"/> retried every
    /// <see cref="HeldFileRetry"/> until <see cref="HeldFileDeadline"/>, then rethrown.
    /// </summary>
    private static async Task<string> ReadSharedAsync(string path, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + HeldFileDeadline;
        while (true)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return await reader.ReadToEndAsync(cancellationToken);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(HeldFileRetry, cancellationToken);
            }
        }
    }

    /// <summary>Deletes <paramref name="path"/>, retrying an <see cref="IOException"/> until <see cref="HeldFileDeadline"/>; a lock still held then is let go.</summary>
    private static async Task DeleteQuietlyAsync(string path)
    {
        var deadline = DateTime.UtcNow + HeldFileDeadline;
        while (true)
        {
            try
            {
                File.Delete(path);
                return;
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(HeldFileRetry);
            }
            catch (IOException)
            {
                return;
            }
        }
    }

    private static bool Alive(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>The script a Windows check runs from is gone once it has run.</summary>
    [Fact]
    public void TheScriptIsDeletedWithTheRun()
    {
        string? script;
        using (var shell = ShellScript.For("echo hi", Path.GetTempPath()))
        {
            script = shell.Script;
            if (OperatingSystem.IsWindows())
            {
                File.ReadAllText(script!).ShouldStartWith("echo hi\n");
                shell.Start.FileName.ShouldBe("pwsh");
            }
            else
            {
                script.ShouldBeNull();
                shell.Start.FileName.ShouldBe("/bin/sh");
            }
        }
        if (script is not null)
        {
            File.Exists(script).ShouldBeFalse();
        }
    }

    [Theory]
    [InlineData("dotnet test --filter A|B", 22)]
    [InlineData("dotnet build | tee log", 13)]
    [InlineData("dotnet test --filter 'A|B'", null)]
    [InlineData("dotnet test --filter \"A|B\"", null)]
    [InlineData("dotnet build || exit 1", null)]
    [InlineData("dotnet test", null)]
    public void ABarePipeIsFound(string check, int? at) => ShellScript.BarePipe(check).ShouldBe(at);

    [Fact]
    public void AJobOrCheckRunsWithNoBuildServerLeftBehindToHoldItsOutput()
    {
        // MSBuild's reused worker nodes outlived a job's dotnet test, kept its pipe open, and held the node's one job slot.
        using var shell = ShellScript.For("dotnet test", Path.GetTempPath());
        shell.Start.Environment["MSBUILDDISABLENODEREUSE"].ShouldBe("1");
        shell.Start.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"].ShouldBe("0");
        shell.Start.Environment["UseSharedCompilation"].ShouldBe("false");
        // And the one shared build environment's processor count (BuildEnvironmentTests holds the rest of it).
        shell.Start.Environment["DOTNET_PROCESSOR_COUNT"].ShouldBe(BuildEnvironment.MaxNodes.ToString());
    }

    [Theory]
    // TIA1827's check, double-quoted around a $LASTEXITCODE the script's own pwsh expanded to nothing.
    [InlineData("pwsh -NoProfile -Command \"dotnet build; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }\"", "dotnet build; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }")]
    [InlineData("pwsh -Command 'python -I x.py --name ''a'''", "python -I x.py --name 'a'")]
    [InlineData("powershell.exe -NoProfile -c \"echo \"\"hi\"\"\"", "echo \"hi\"")]
    [InlineData("dotnet test --filter 'A|B'", "dotnet test --filter 'A|B'")]
    [InlineData("pwsh -NoProfile -File check.ps1", "pwsh -NoProfile -File check.ps1")]
    // Anything after the quoted body, or a second command: not one wrapper, so left as written.
    [InlineData("pwsh -Command \"dotnet build\" && echo \"done\"", "pwsh -Command \"dotnet build\" && echo \"done\"")]
    [InlineData("pwsh -c \"dotnet build\"; pwsh -c \"dotnet test\"", "pwsh -c \"dotnet build\"; pwsh -c \"dotnet test\"")]
    // A switch with a bare-word value before the command.
    [InlineData("pwsh -ExecutionPolicy Bypass -Command \"dotnet build; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }\"", "dotnet build; if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }")]
    // A double-quoted body is read as the outer pwsh reads it: a backtick makes the next character literal, so an escaped
    // dollar (a working check) stays a dollar, and `n and the like are their control characters.
    [InlineData("pwsh -NoProfile -c \"git --version; exit `$LASTEXITCODE\"", "git --version; exit $LASTEXITCODE")]
    [InlineData("pwsh -c \"echo a``b\"", "echo a`b")]
    [InlineData("pwsh -c \"echo `\"a`\" \"\"b\"\"\"", "echo \"a\" \"b\"")]
    [InlineData("pwsh -c \"echo a`nb`tc\"", "echo a\nb\tc")]
    public void APwshCommandWrappedAroundTheCheckIsUnwrapped(string check, string runs) => ShellScript.Unwrap(check).ShouldBe(runs);

    /// <summary>
    /// A check that escaped its dollar correctly (<c>`$LASTEXITCODE</c>) runs as the outer pwsh would have run it: the
    /// unwrapped line passes with the exit code of its last program, here 0.
    /// </summary>
    [Fact(Timeout = TestTimeout)]
    public async Task AnEscapedDollarInAWrappedCheckStillPasses()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Unwrap only rewrites on Windows, where the node runs pwsh.");

        var run = await new ShellCheckRunner().RunAsync("pwsh -NoProfile -c \"git --version; exit `$LASTEXITCODE\"", Path.GetTempPath(), TestContext.Current.CancellationToken);

        run.Passed.ShouldBeTrue(run.Tail);
        run.ExitCode.ShouldBe(0);
    }

    [Theory]
    [InlineData("pwsh -NoProfile -Command \"dotnet test\"", "pwsh")]
    [InlineData("bash -c 'make test'", "bash")]
    [InlineData("cmd /c dotnet test", "cmd")]
    [InlineData("sh -c \"x\"", "sh")]
    [InlineData("pwsh -ExecutionPolicy Bypass -Command \"dotnet test\"", "pwsh")]
    [InlineData("pwsh -NoProfile -File check.ps1", null)]
    [InlineData("dotnet test --configuration Release", null)]
    [InlineData("bash ./check.sh", null)]
    public void AShellWrappedAroundTheCheckIsFound(string check, string? shell) => ShellScript.WrappingShell(check).ShouldBe(shell);
}
