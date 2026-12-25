using System.Security.Cryptography;
using System.Text;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Which lines run one script file, and what the review is given for them (#2128). Temp files and fakes: no process.</summary>
public sealed class ScriptFileTests : IDisposable
{
    private const string Pwsh = "pwsh";
    private const string Sh = "/bin/sh";
    private const string GitBashShell = @"git-bash C:\Program Files\Git\bin\bash.exe";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2file-" + Guid.NewGuid().ToString("N")[..8]);

    public ScriptFileTests() => Directory.CreateDirectory(_root);

    public void Dispose() => TestDirs.DeleteTree(_root);

    private string Put(string name, string text) => Put(name, Encoding.UTF8.GetBytes(text));

    private string Put(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _root);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData("pwsh -File x.ps1", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("pwsh -NoProfile -NonInteractive -ExecutionPolicy Bypass -File x.ps1 -n 3", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("pwsh x.ps1 a b", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("pwsh.exe -nop x.ps1", Sh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("/usr/bin/pwsh -File x.ps1", Sh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("bash x.sh one two", GitBashShell, ScriptRunner.Bash, "x.sh")]
    [InlineData("bash -x -e x.sh\n", GitBashShell, ScriptRunner.Bash, "x.sh")]
    [InlineData("bash -euo pipefail x.sh", Sh, ScriptRunner.Bash, "x.sh")]
    [InlineData("sh ./x.sh 2>&1", Sh, ScriptRunner.Sh, "./x.sh")]
    [InlineData("bash x.sh > out.log", Sh, ScriptRunner.Bash, "x.sh")]
    [InlineData("python x.py", Pwsh, ScriptRunner.Python, "x.py")]
    [InlineData("python3 -u -W error -X utf8 x.py --n 1", Sh, ScriptRunner.Python, "x.py")]
    [InlineData("py -3.13 -Wignore x.py", Pwsh, ScriptRunner.Python, "x.py")]
    [InlineData(@".\x.ps1 -n 1", Pwsh, ScriptRunner.Bare, @".\x.ps1")]
    [InlineData("./x.ps1", Pwsh, ScriptRunner.Bare, "./x.ps1")]
    [InlineData(@"C:\work\jobs\tmp\time.ps1", Pwsh, ScriptRunner.Bare, @"C:\work\jobs\tmp\time.ps1")]
    [InlineData(@"& 'C:\a b\x.ps1' -n 1", Pwsh, ScriptRunner.Bare, @"C:\a b\x.ps1")]
    [InlineData("./tool.py", Pwsh, ScriptRunner.Bare, "./tool.py")]
    [InlineData("./x.sh a", Sh, ScriptRunner.Bare, "./x.sh")]
    [InlineData("bash \"my scripts/x.sh\"", Sh, ScriptRunner.Bash, "my scripts/x.sh")]
    [InlineData("pwsh -w hidden -File x.ps1", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("pwsh -of Text -File x.ps1", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("pwsh -o Text -if Text -wo sub -v 7 x.ps1", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    [InlineData("pwsh --NoProfile x.ps1 -enc abc", Pwsh, ScriptRunner.Pwsh, "x.ps1")]
    public void AScriptFileLineIsRecognised(string line, string shell, ScriptRunner runner, string file)
    {
        var found = ScriptFile.Recognise(line, shell).ShouldNotBeNull();

        found.Runner.ShouldBe(runner);
        found.File.Text.ShouldBe(file);
        found.Command.ShouldBe(line.Trim());
    }

    [Theory]
    [InlineData("pwsh -File x.ps1; echo done", Pwsh)]
    [InlineData("pwsh -File x.ps1 && echo done", Pwsh)]
    [InlineData("bash x.sh || true", Sh)]
    [InlineData("bash x.sh | tee out.log", Sh)]
    [InlineData("bash x.sh &", Sh)]
    [InlineData("bash x.sh\necho done", Sh)]
    [InlineData("bash x.sh $(date)", Sh)]
    [InlineData("bash x.sh <<EOF\nrm -rf x\nEOF", Sh)]
    [InlineData("(bash x.sh)", Sh)]
    [InlineData("bash -c 'echo hi'", Sh)]
    [InlineData("bash -s", Sh)]
    [InlineData("pwsh -c ./x.ps1", Sh)]
    [InlineData("pwsh -Command ./x.ps1", Sh)]
    [InlineData("pwsh -EncodedCommand ZQBjAGgAbwA=", Sh)]
    [InlineData("pwsh -e ZQBjAGgAbwA=", Sh)]
    [InlineData("python -c 'print(1)'", Sh)]
    [InlineData("python -m pytest x.py", Sh)]
    [InlineData("python -", Sh)]
    [InlineData("python --version", Sh)]
    [InlineData(@".\build.cmd", Pwsh)]
    [InlineData(@"C:\tools\run.bat", Pwsh)]
    [InlineData("npm.ps1 install", Pwsh)]
    [InlineData("x.ps1", Pwsh)]
    [InlineData("dotnet test x.ps1", Pwsh)]
    [InlineData("\"./x.ps1\"", Pwsh)]
    [InlineData(". ./x.ps1", Pwsh)]
    [InlineData("git status", Pwsh)]
    [InlineData("pwsh -NoProfile -ExecutionPolicy Bypass -EncodedCommand ZQBjAGgAbwA=", Pwsh)]
    [InlineData("pwsh -ep Bypass -enc ZQBjAGgAbwA=", Sh)]
    [InlineData("pwsh -ep Bypass -CommandWithArgs 'Write-Output hi'", Pwsh)]
    [InlineData("pwsh -w hidden -c ./x.ps1", Pwsh)]
    [InlineData("python tool.pyz", Sh)]
    [InlineData("python tool.zip", Sh)]
    [InlineData("python tool.pyc", Sh)]
    public void AnyOtherLineStaysAsItIs(string line, string shell) => ScriptFile.Recognise(line, shell).ShouldBeNull();

    [Fact]
    public void ARelativeAndAQuotedPathAreReadFromTheJobsFolderAndTheTextAndShaAreTheFilesOwn()
    {
        var path = Put(Path.Combine("my jobs", "time.ps1"), "Write-Output 'hi'\n");

        var read = ScriptFile.Of("pwsh -File \"my jobs/time.ps1\" -n 3", Pwsh, _root, OperatingSystem.IsWindows()).ShouldNotBeNull();

        read.Refused.ShouldBeNull();
        read.Text.ShouldBe("Write-Output 'hi'\n");
        read.Shell.ShouldBe("pwsh");
        var file = read.File.ShouldNotBeNull();
        file.Path.ShouldBe(path);
        file.Command.ShouldBe("pwsh -File \"my jobs/time.ps1\" -n 3");
        file.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    }

    [Fact]
    public void GitBashsDrivePathIsReadAsTheWindowsOne()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }
        var path = Put("x.sh", "echo hi\n");
        var drive = "/" + char.ToLowerInvariant(path[0]) + path[2..].Replace('\\', '/');

        var read = ScriptFile.Of($"bash {drive}", GitBashShell, _root, windows: true).ShouldNotBeNull();

        read.Refused.ShouldBeNull();
        read.File.ShouldNotBeNull().Path.ShouldBe(path);
        read.Shell.ShouldBe(GitBashShell);
    }

    [Theory]
    [InlineData("pwsh -File x.txt", Sh, "pwsh")]
    [InlineData("python x.txt", Pwsh, "python")]
    [InlineData("bash x.txt", Sh, "bash")]
    [InlineData("sh x.txt", Sh, Sh)]
    [InlineData("bash x.txt", GitBashShell, GitBashShell)]
    public void TheProgramSaysTheLanguage(string line, string shell, string language)
    {
        Put("x.txt", "echo hi\n");

        ScriptFile.Of(line, shell, _root, windows: false).ShouldNotBeNull().Shell.ShouldBe(language);
    }

    [Theory]
    [InlineData("#!/usr/bin/env bash\nls\n", "x.sh", "bash")]
    [InlineData("#!/bin/sh\nls\n", "x.sh", Sh)]
    [InlineData("#!/usr/bin/env python3\nprint(1)\n", "x.sh", "python")]
    [InlineData("#!/usr/bin/env pwsh\nls\n", "x.sh", "pwsh")]
    [InlineData("ls\n", "x.sh", Sh)]
    [InlineData("print(1)\n", "x.py", "python")]
    [InlineData("ls\n", "x.ps1", "pwsh")]
    public void OffWindowsABarePathTakesItsLanguageFromItsShebangElseItsExtension(string text, string name, string language)
    {
        Put(name, text);

        ScriptFile.Of($"./{name}", Sh, _root, windows: false).ShouldNotBeNull().Shell.ShouldBe(language);
    }

    [Theory]
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i' })]
    [InlineData(new byte[] { 0xFF, 0xFE, (byte)'h', 0, (byte)'i', 0 })]
    [InlineData(new byte[] { 0xFE, 0xFF, 0, (byte)'h', 0, (byte)'i' })]
    public void AByteOrderMarkSaysTheEncoding(byte[] bytes)
    {
        Put("x.ps1", bytes);

        ScriptFile.Of("pwsh x.ps1", Sh, _root, windows: false).ShouldNotBeNull().Text.ShouldBe("hi");
    }

    [Theory]
    [InlineData("pwsh -File gone.ps1", Pwsh, "is not there, so there is nothing to review")]
    [InlineData("pwsh -File long.ps1", Pwsh, "is longer than the 150,000 characters a review reads")]
    [InlineData("bash nul.sh", Sh, "holds a NUL or is not valid text")]
    [InlineData("bash latin.sh", Sh, "holds a NUL or is not valid text")]
    [InlineData("python coded.py", Sh, "declares the coding raw_unicode_escape")]
    [InlineData("pwsh -File $env:TEMP/x.ps1", Pwsh, "is named by a variable: give its full path")]
    [InlineData("bash \"$dir/x.sh\"", Sh, "is named by a variable: give its full path")]
    [InlineData("bash ~bob/x.sh", Sh, "is named by a ~user: give its full path")]
    [InlineData("bash *.sh", Sh, "is named by a pattern: give its full path")]
    [InlineData("bash $(pwd)/x.sh", Sh, "is named by a substitution: give its full path")]
    [InlineData("bash /tmp/x.sh", GitBashShell, "is named by a folder of Git Bash's own: give its full path")]
    [InlineData("pwsh -wd sub -File x.ps1", Pwsh, "changes the working folder")]
    [InlineData("./x.sh", Pwsh, "would open in a window of its own. Put bash before it")]
    [InlineData("./x.py", Pwsh, "would open in a window of its own. Put python before it")]
    public async Task AFileThatCannotBeShownIsRefusedAtOnceWithNoReviewCallAndNoCard(string line, string shell, string words)
    {
        Put("long.ps1", new string('a', ScriptBlobDecoder.MaxTextCharacters + 1));
        Put("nul.sh", "echo a\0b\n");
        Put("latin.sh", new byte[] { (byte)'#', 0xE9, (byte)'\n' });
        Put("coded.py", "# -*- coding: raw_unicode_escape -*-\nprint(1)\n");
        Put("x.sh", "ls\n");

        var read = ScriptFile.Of(line, shell, _root, windows: shell != Sh).ShouldNotBeNull();

        var said = read.Refused.ShouldNotBeNull();
        said.ShouldStartWith(ScriptGate.RefusedWords);
        said.ShouldContain(words);
        said.ShouldContain("inline");
        read.File.ShouldBeNull();

        // Through the gate on this machine nothing is asked and nothing rings. Off Windows the gate reads the Windows rows' lines another way.
        if (shell == Sh || OperatingSystem.IsWindows())
        {
            var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
            var reviewer = new FakeScriptReviewer();
            var outcome = await new ScriptGate(state, reviewer).ForJobAsync(line, _root, "helper", "a1b2", Ct);
            outcome.Stopped.ShouldNotBeNull().ShouldContain(words);
            reviewer.Calls.ShouldBeEmpty();
            state.Cards().ShouldBeEmpty();
        }
    }

    [Theory]
    [InlineData("pwsh -File bench.ps1 -Workers 4")]
    [InlineData("pwsh -File bench.ps1 -WorkDir out")]
    [InlineData("pwsh bench.ps1 -n 3 -wd")]
    [InlineData("pwsh -File bench.ps1 /workspace/out")]
    [InlineData("pwsh -File bench.ps1 -WorkingDirectory sub")]
    public void TheScriptsOwnArgumentsDoNotMoveTheFolder(string line)
    {
        Put("bench.ps1", "exit 0\n");

        var read = ScriptFile.Of(line, Pwsh, _root, windows: true).ShouldNotBeNull();

        read.Refused.ShouldBeNull();
        read.Text.ShouldBe("exit 0\n");
    }

    [Theory]
    [InlineData("pwsh /NoProfile /File x.ps1", true, "x.ps1")]
    [InlineData("pwsh /NoProfile x.ps1", false, "/NoProfile")]
    public void ASlashStartsASwitchOnWindowsOnly(string line, bool windows, string file) =>
        ScriptFile.Recognise(line, Pwsh, windows).ShouldNotBeNull().File.Text.ShouldBe(file);

    [Theory]
    [InlineData("pwsh -wd sub -File x.ps1")]
    [InlineData("pwsh -WorkingDirectory sub x.ps1")]
    [InlineData("pwsh -wo sub -File x.ps1")]
    public void APwshSwitchThatMovesTheFolderRefusesARelativeFile(string line) =>
        ScriptFile.Of(line, Pwsh, _root, windows: true).ShouldNotBeNull().Refused.ShouldNotBeNull().ShouldContain("changes the working folder");

    [Theory]
    [InlineData(@"& 'C:\Program Files\Git\bin\bash.exe' x.sh", @"git-bash C:\Program Files\Git\bin\bash.exe")]
    [InlineData(@"& 'D:\msys\usr\bin\sh.exe' x.sh", @"git-bash D:\msys\usr\bin\sh.exe")]
    [InlineData("& bash x.sh", @"git-bash E:\Git\bin\bash.exe")]
    [InlineData("& sh x.sh", @"git-bash E:\Git\bin\bash.exe")]
    public void APwshLineThatNamesBashIsSyntaxCheckedByGitBash(string line, string handed)
    {
        Put("x.sh", "echo hi\n");

        ScriptFile.Of(line, Pwsh, _root, windows: true, () => @"E:\Git\bin\bash.exe").ShouldNotBeNull().Shell.ShouldBe(handed);
    }

    [Fact]
    public void WithNoGitBashSuchALineIsReviewedAsItStands()
    {
        Put("x.sh", "echo hi\n");

        ScriptFile.Of("& bash x.sh", Pwsh, _root, windows: true, () => null).ShouldBeNull();
    }

    [Fact]
    public void AHomeInSingleQuotesIsTheFolderOfThatName()
    {
        var path = Put(Path.Combine("$HOME", "x.sh"), "echo here\n");

        var read = ScriptFile.Of("bash '$HOME/x.sh'", Sh, _root, windows: false).ShouldNotBeNull();

        read.Refused.ShouldBeNull();
        read.File.ShouldNotBeNull().Path.ShouldBe(path);
    }

    [Fact]
    public void AFolderPythonRunsIsReviewedAsTheLine()
    {
        Put(Path.Combine("app", "__main__.py"), "print(1)\n");

        ScriptFile.Of("python app", Sh, _root, windows: false).ShouldBeNull();
    }

    [Fact]
    public async Task AMissingFileIsAnsweredAtOnceForAJobAndForACheckWithNoReviewCallAndNoCard()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var reviewer = new FakeScriptReviewer();
        var gate = new ScriptGate(state, reviewer);

        var job = await gate.ForJobAsync("pwsh -File gone.ps1", _root, "helper", "a1b2", Ct);
        var check = await gate.RefusalForCheckAsync("pwsh -File gone.ps1", _root, "PIL1", "leg", Ct);

        job.Runs.ShouldBeFalse();
        job.Stopped.ShouldNotBeNull().ShouldContain("is not there");
        var run = check.ShouldNotBeNull();
        run.ExitCode.ShouldBe(ScriptGate.NotRunExit);
        run.Tail.ShouldBe(job.Stopped);
        run.Review.ShouldBeNull();
        reviewer.Calls.ShouldBeEmpty();
        state.Cards().ShouldBeEmpty();
    }
}
