using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A bash or sh line runs Git Bash on Windows, never System32's WSL launcher (pilot #697).</summary>
public sealed class GitBashTests
{
    private static readonly string Win = Path.Combine(Path.GetTempPath(), "fake-windows");
    private static readonly string Wsl = Path.Combine(Win, "System32", "bash.exe");
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "fake-git");
    private static readonly string GitBashExe = Path.Combine(Root, "bin", "bash.exe");

    private static Func<string, string?> Env(string? configured, params string[] path) => name => name switch
    {
        GitBash.PathVariable => configured,
        "PATH" => string.Join(Path.PathSeparator, path),
        "SystemRoot" => Win,
        _ => null,
    };

    [Fact]
    public void TheConfiguredPathWinsWhenItExists()
    {
        var fake = Path.Combine(Path.GetTempPath(), "elsewhere", "bash.exe");

        GitBash.Resolve(Env(fake, Path.Combine(Root, "cmd")), p => p == fake || p == GitBashExe).ShouldBe(fake);
    }

    [Fact]
    public void AConfiguredPathThatIsNotAFileIsIgnoredForTheGitOnPath()
    {
        GitBash.Resolve(Env(Path.Combine(Path.GetTempPath(), "gone", "bash.exe"), Path.Combine(Root, "cmd")), p => p == Path.Combine(Root, "cmd", "git.exe") || p == GitBashExe)
            .ShouldBe(GitBashExe);
    }

    [Theory]
    [InlineData("cmd")]
    [InlineData("bin")]
    [InlineData("mingw64/bin")]
    public void GitBashIsTheBinBashOfTheRootOfTheGitOnPath(string gitFolder)
    {
        var dir = Path.Combine(Root, Path.Combine(gitFolder.Split('/')));

        GitBash.Resolve(Env(null, Path.Combine(Win, "System32"), dir), p => p == Path.Combine(dir, "git.exe") || p == GitBashExe || p == Wsl)
            .ShouldBe(GitBashExe);
    }

    [Fact]
    public void NothingUnderTheWindowsFolderIsEverTaken()
    {
        // The WSL launcher exists and is configured, and a git sits beside it: still none.
        GitBash.Resolve(Env(Wsl, Path.Combine(Win, "System32")), p => p == Wsl || p == Path.Combine(Win, "System32", "git.exe")).ShouldBeNull();
    }

    [Fact]
    public void WithNeitherAConfiguredPathNorAGitThereIsNone() =>
        GitBash.Resolve(Env(null, Path.Combine(Win, "System32")), p => p == Wsl).ShouldBeNull();

    [Theory]
    [InlineData("bash -c 'echo hi'", true)]
    [InlineData("bash", true)]
    [InlineData("  bash -lc \"uname -s\"", true)]
    [InlineData("sh -c 'x'", true)]
    [InlineData("bash.exe -c 'x'", true)]
    [InlineData("SH.EXE -c x", true)]
    [InlineData("dotnet test", false)]
    [InlineData("bashful -c x", false)]
    [InlineData("echo bash -c x", false)]
    [InlineData("pwsh -c 'bash -c x'", false)]
    public void OnlyALineHeadedByBashOrShNeedsGitBash(string line, bool needs) => GitBash.NeedsGitBash(line).ShouldBe(needs);

    private static readonly string Ps1 = Path.Combine(Path.GetTempPath(), "fake-jobs", "j1.ps1");

    [Fact]
    public void TheScriptLineRunsGitBashOnTheShFileAndHoldsNoneOfTheBashText()
    {
        var windows = ShellScript.Windows("bash -c 'echo hi'", Ps1, GitBashExe);

        windows.Line.ShouldContain($"& '{GitBashExe}' '{Path.ChangeExtension(Ps1, ".sh")}'");
        windows.Line.ShouldNotContain("echo hi");
        windows.ShText.ShouldBe("bash -c 'echo hi'\n");
        windows.Shell.ShouldBe($"git-bash {GitBashExe}");
        ShellScript.Body(windows.Line).ShouldContain("\nif ($?) { exit 0 }");
    }

    [Fact]
    public void TheShHoldsTheLineByteForByteQuotingAndAllCrlfAsLfWithNoBom()
    {
        var quoting = "bash -c 'echo it'\\''s' && echo '\"'\"'x'\"'\"''";
        var long_ = "bash -c '" + new string('x', 9000) + "'";
        var dir = Path.Combine(Path.GetTempPath(), "gb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var ps1 = Path.Combine(dir, "j.ps1");
            ShellScript.WriteSh(ps1, ShellScript.Windows(quoting, ps1, GitBashExe).ShText).ShouldBe(Path.Combine(dir, "j.sh"));
            File.ReadAllText(Path.Combine(dir, "j.sh")).ShouldBe(quoting + "\n");
            ShellScript.WriteSh(ps1, ShellScript.Windows(long_, ps1, GitBashExe).ShText);
            File.ReadAllText(Path.Combine(dir, "j.sh")).ShouldBe(long_ + "\n");
            ShellScript.WriteSh(ps1, ShellScript.Windows("bash -c 'a\r\nb'\r\n", ps1, GitBashExe).ShText);
            var bytes = File.ReadAllBytes(Path.Combine(dir, "j.sh"));
            bytes.Take(3).ShouldNotBe([(byte)0xEF, (byte)0xBB, (byte)0xBF]);
            System.Text.Encoding.UTF8.GetString(bytes).ShouldBe("bash -c 'a\nb'\n");
            ShellScript.Windows(long_, ps1, GitBashExe).Line.Length.ShouldBeLessThan(500);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TheScriptPutsTheResolvedBashsOwnFolderFirstOnPath()
    {
        var usrBin = @"C:\Program Files\Git\usr\bin\bash.exe";

        var line = ShellScript.Windows("sh -c 'uname -s'", Ps1, usrBin).Line;

        line.ShouldStartWith(@"$env:PATH = 'C:\Program Files\Git\usr\bin' + [System.IO.Path]::PathSeparator + $env:PATH");
        line.ShouldContain($"& '{usrBin}'");
    }

    [Fact]
    public void APwshLineWritesNoShFile()
    {
        var windows = ShellScript.Windows("dotnet test", Ps1, null);

        (windows.Line, windows.ShText, windows.Shell).ShouldBe(("dotnet test", null, "pwsh"));
        ShellScript.WriteSh(Ps1, windows.ShText).ShouldBeNull();
    }

    [Fact]
    public void TheShFilesAreDeletedWithTheirPs1()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var ps1 = Path.Combine(dir, "j.ps1");
            string[] files = [ps1, Path.Combine(dir, "j.run.ps1"), Path.Combine(dir, "j.cond.ps1"), Path.Combine(dir, "j.sh"), Path.Combine(dir, "j.cond.sh")];
            foreach (var file in files)
            {
                File.WriteAllText(file, "x");
            }

            DetachedShell.DeleteScripts(ps1);

            files.Where(File.Exists).ShouldBeEmpty();
            DetachedShell.WindowsWrapper(ps1, files[1], "e", condition: files[2]).ShouldContain($"'{files[3]}', '{files[2]}', '{files[4]}'");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ALineThatNeedsGitBashWhereThereIsNoneFailsWithWhy()
    {
        var ex = Should.Throw<InvalidOperationException>(() => ShellScript.Windows("bash -c 'echo hi'", Ps1, null));

        ex.Message.ShouldBe(GitBash.NotFound);
        ShellScript.Windows("dotnet test", Ps1, null).Line.ShouldBe("dotnet test");
    }

    [Fact]
    public void WithNoGitBashARunOfABashLineIsRefusedSayingSoAndToCallDotnetDirectly()
    {
        var refusal = GitBash.Refusal("bash -c 'dotnet test'", null, windows: true).ShouldNotBeNull();

        refusal.ShouldContain("no Git Bash was found");
        refusal.ShouldContain("CLAUDE_CODE_GIT_BASH_PATH unset and no git on PATH");
        refusal.ShouldContain("call dotnet directly");
        GitBash.Refusal("bash -c 'dotnet test'", GitBashExe, windows: true).ShouldBeNull();
        GitBash.Refusal("dotnet test", null, windows: true).ShouldBeNull();
        GitBash.Refusal("bash -c 'x'", null, windows: false).ShouldBeNull();
    }

    [Fact]
    public void TheScriptsOfACheckAndOfAJobBothRunTheResolvedGitBash()
    {
        if (!OperatingSystem.IsWindows() || GitBash.Resolve() is not { } gitBash)
        {
            return;
        }
        var dir = Path.Combine(Path.GetTempPath(), "gb-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            string checkSh;
            using (var check = ShellScript.For("bash -c 'echo hi'", dir))
            {
                checkSh = Path.ChangeExtension(check.Script.ShouldNotBeNull(), ".sh");
                File.ReadAllText(check.Script).ShouldContain($"& '{gitBash}' '{checkSh}'");
                File.ReadAllText(checkSh).ShouldBe("bash -c 'echo hi'\n");
            }
            File.Exists(checkSh).ShouldBeFalse();
            var log = Path.Combine(dir, "j.log");
            var job = DetachedShell.For("j1", "bash -c 'echo hi'", dir, log, log + ".exit");
            var jobSh = Path.ChangeExtension(job.Script.ShouldNotBeNull(), ".sh");
            File.ReadAllText(job.Script).ShouldContain($"& '{gitBash}' '{jobSh}'");
            File.ReadAllText(jobSh).ShouldBe("bash -c 'echo hi'\n");
            job.Dispose();
            File.Exists(jobSh).ShouldBeFalse();
            gitBash.ShouldNotContain("System32", Case.Insensitive);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

/// <summary>A bash line as a real job on Windows: Git Bash ran it, not WSL.</summary>
[Collection(JobsCollection.Name)]
public sealed class GitBashJobTests : JobTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABashJobRunsInGitBashNotInWsl()
    {
        if (!OperatingSystem.IsWindows() || GitBash.Resolve() is null)
        {
            return;
        }
        var made = Run("bash -c 'uname -s'");

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        (job.State, job.ExitCode).ShouldBe((Pilot.Contracts.JobState.Succeeded, 0), log);
        (log.Contains("MINGW", StringComparison.Ordinal) || log.Contains("MSYS", StringComparison.Ordinal)).ShouldBeTrue(log);
        log.ShouldNotContain("Linux");
    }

    private static bool CannotRunBash => OperatingSystem.IsWindows() && GitBash.Resolve() is null;

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABashLineOver8186CharactersUsingEscapedQuotesRunsWholeWithItsExitCode()
    {
        if (CannotRunBash)
        {
            return;
        }
        var body = new System.Text.StringBuilder("bash -c '");
        for (var i = 0; i < 400; i++)
        {
            body.Append($"echo line{i} \"it'\\''s\" padding padding padding; ");
        }
        body.Append("echo \"it'\\''s\"; echo last-line-ran; exit 7'");
        var line = body.ToString();
        line.Length.ShouldBeGreaterThan(8186);

        var made = Run(line);

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        log.ShouldContain("it's");
        log.ShouldContain("last-line-ran");
        (job.State, job.ExitCode).ShouldBe((Pilot.Contracts.JobState.Failed, 7), log);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMultiWordBashJobKeepsAnApostrophe()
    {
        if (CannotRunBash)
        {
            return;
        }
        var made = _jobs.Run(new Pilot.Contracts.CommandRequest
        {
            Verb = Pilot.Contracts.Verbs.Run, Target = "session/a1b2c3d4", Who = "se1-tia1-parser",
            Args = [_root, "0", "bash", "-c", "echo \"it's\""],
        });

        made.Ok.ShouldBeTrue(made.Error);
        var job = await Ended(made.Made.ShouldNotBeNull());
        var log = ReadLog(job.LogPath);
        (job.State, job.ExitCode).ShouldBe((Pilot.Contracts.JobState.Succeeded, 0), log);
        log.ShouldContain("it's");
    }
}
