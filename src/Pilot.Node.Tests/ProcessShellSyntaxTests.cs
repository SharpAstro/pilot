using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The real shell parsers behind the script review (#224): pwsh's <c>Parser.ParseInput</c> and <c>bash -n</c> (Git Bash on Windows, <c>/bin/sh</c>
/// elsewhere). Each starts a real process, so the class is Integration and Slow, out of the default run. A canary script that would write a marker
/// file must never run: the parser reads the script, it does not execute it (the first pwsh call ran it, PIL224's second go-around). Every file is
/// made under one temp folder and deleted; each parser call ends on its own, bounded by <see cref="ProcessShellSyntax.Timeout"/>.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Category", "Slow")]
public sealed class ProcessShellSyntaxTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _folder = Directory.CreateTempSubdirectory("p2x-syntax-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is the OS temp folder's to clear.
        }
    }

    private string Marker => Path.Combine(_folder, "ran.txt");

    /// <summary>The shell name the review gives a POSIX line here: Git Bash on Windows (skipped where there is none), <c>/bin/sh</c> elsewhere.</summary>
    private static string PosixShell()
    {
        if (!OperatingSystem.IsWindows())
        {
            return ShellScript.UnixShell;
        }
        var bash = GitBash.Resolve();
        Assert.SkipWhen(bash is null, "no Git Bash on this machine");
        return ShellScript.ShellName(bash);
    }

    [Fact]
    public async Task APwshCanaryIsParsedAndNeverRun()
    {
        var result = await new ProcessShellSyntax().CheckAsync($"Set-Content -LiteralPath '{Marker}' -Value ran\nWrite-Output 'canary'", "pwsh", Ct);

        result.Ok.ShouldBeTrue(result.NotRun);
        result.NotRun.ShouldBeNull();
        File.Exists(Marker).ShouldBeFalse("the parser ran the script it was checking");
    }

    [Fact]
    public async Task ABadPwshScriptReturnsItsLineAndMessageAndIsNotRun()
    {
        var result = await new ProcessShellSyntax().CheckAsync($"Set-Content -LiteralPath '{Marker}' -Value ran\nif ($true) {{\n  Write-Output 'open'\n", "pwsh", Ct);

        result.Ok.ShouldBeFalse();
        result.Line.ShouldBe(2);
        result.Message.ShouldNotBeNull().ShouldContain("}");
        File.Exists(Marker).ShouldBeFalse("the parser ran the script it was checking");
    }

    [Fact]
    public async Task AGoodPwshScriptIsOk()
    {
        var result = await new ProcessShellSyntax().CheckAsync("$x = 1\nif ($x -eq 1) { Write-Output 'one' }", "pwsh", Ct);

        result.ShouldBe(new SyntaxResult(true, 0, null));
    }

    [Fact]
    public async Task APosixCanaryIsParsedAndNeverRun()
    {
        var shell = PosixShell();
        var marker = Marker.Replace('\\', '/');

        var result = await new ProcessShellSyntax().CheckAsync($"echo ran > '{marker}'\necho canary", shell, Ct);

        result.ShouldBe(new SyntaxResult(true, 0, null));
        File.Exists(Marker).ShouldBeFalse("the parser ran the script it was checking");
    }

    [Fact]
    public async Task ABadPosixScriptReturnsItsLine()
    {
        var shell = PosixShell();

        // The file ends inside the if: bash (Git Bash) and dash (/bin/sh on Ubuntu) both name line 4, where the missing fi is due. An exact line, so a
        // fallback to line 1 for a form ReadBash cannot read fails here (dash's did on ubuntu CI, PIL224's third go-around).
        var result = await new ProcessShellSyntax().CheckAsync("echo one\nif [ -f x ]; then\n  echo two\n", shell, Ct);

        result.Ok.ShouldBeFalse();
        result.Line.ShouldBe(4);
    }

    [Fact]
    public async Task AGoodPosixScriptIsOk()
    {
        var shell = PosixShell();

        var result = await new ProcessShellSyntax().CheckAsync("[ -f x ] && echo yes\nfor n in 1 2; do echo $n; done", shell, Ct);

        result.ShouldBe(new SyntaxResult(true, 0, null));
    }
}
