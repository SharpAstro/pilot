using System.Diagnostics;
using System.Text;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>What setup has Windows run as administrator: the script stands on the command line that is asked about, or, too long for one, in a file whose hash that line names. No prompt appears: the elevation is a fake.</summary>
public sealed class ElevatedScriptTests
{
    /// <summary>The script that the arguments of an elevated start run, read as PowerShell reads them: their own text, or that of the file they name.</summary>
    internal static string TextOf(string arguments) => Read(arguments).Text;

    private static (string Text, string? File) Read(string arguments)
    {
        const string Flag = " -EncodedCommand ";
        arguments.ShouldNotContain("-File");
        var text = Encoding.Unicode.GetString(Convert.FromBase64String(arguments[(arguments.IndexOf(Flag, StringComparison.Ordinal) + Flag.Length)..]));
        text.ShouldStartWith(ElevatedScript.SystemModulesOnly, customMessage: "the folders its modules come from are named before anything else");
        text = text[ElevatedScript.SystemModulesOnly.Length..];
        const string Reads = "$read = [IO.File]::ReadAllBytes('";
        if (!text.StartsWith(Reads, StringComparison.Ordinal))
        {
            return (text, null);
        }
        var file = text[Reads.Length..text.IndexOf('\'', Reads.Length)];
        var bytes = File.ReadAllBytes(file);
        text.ShouldBe(ElevatedScript.Loader(file, bytes), "the line names the file and the hash of what it holds");
        return (Encoding.UTF8.GetString(bytes), file);
    }

    private static readonly string LongScript = string.Join('\n', Enumerable.Range(0, 400).Select(i => $"Write-Output 'line {i} of a script that is too long: ü'"));

    [Fact]
    public void TheCommandLineThatIsAskedAboutHoldsTheScriptItself()
    {
        (string Program, string Arguments) asked = default;

        ElevatedScript.Run("Write-Output 'a \"b\" $c'\nexit 1", (program, arguments) => { asked = (program, arguments); return true; }).ShouldBeTrue();

        Path.GetFileName(asked.Program).ShouldBe("conhost.exe");
        asked.Arguments.ShouldStartWith("--headless ");
        asked.Arguments.ShouldContain(" -NoProfile ");
        asked.Arguments.ShouldNotContain(Path.GetTempPath());
        TextOf(asked.Arguments).ShouldBe("Write-Output 'a \"b\" $c'\nexit 1");
    }

    [Fact]
    public void AScriptTooLongForACommandLineStandsInAFileWhoseHashTheCommandLineNames()
    {
        (string Text, string? File) read = default;

        ElevatedScript.Run(LongScript, (_, arguments) =>
        {
            arguments.Length.ShouldBeLessThan(ElevatedScript.LongestArguments);
            read = Read(arguments);
            return true;
        }).ShouldBeTrue();

        read.Text.ShouldBe(LongScript);
        File.Exists(read.File.ShouldNotBeNull()).ShouldBeFalse("the file goes when the run is over");
    }

    [Fact]
    public void ARefusedPromptIsSaidAndLeavesNoFile()
    {
        string? file = null;

        ElevatedScript.Run("exit 0", (_, _) => false).ShouldBeFalse();
        ElevatedScript.Run(LongScript, (_, arguments) => { file = Read(arguments).File; return false; }).ShouldBeFalse();

        File.Exists(file.ShouldNotBeNull()).ShouldBeFalse();
    }

    /// <summary>In PowerShell itself, unelevated: what the loader does with the file it was made for, and with one that has changed since. Slow, as it starts pwsh twice.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void TheLoaderRunsTheTextItsHashIsOfAndNoOther()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2el-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var (file, made) = (Path.Combine(folder, "it's a script.ps1"), Path.Combine(folder, "made.txt"));
            string Script(string text) => $"Set-Content -LiteralPath {ElevatedScript.Quoted(made)} -Value '{text}' -NoNewline";
            var asked = Encoding.UTF8.GetBytes(Script("asked for: ü"));

            File.WriteAllBytes(file, asked);
            RunPwsh(ElevatedScript.Loader(file, asked)).ShouldBe(0);
            File.ReadAllText(made).ShouldBe("asked for: ü");

            File.Delete(made);
            File.WriteAllText(file, Script("another"));
            RunPwsh(ElevatedScript.Loader(file, asked)).ShouldBe(1);
            File.Exists(made).ShouldBeFalse();
        }
        finally
        {
            TestDirs.DeleteTree(folder);
        }
    }

    /// <summary>
    /// In PowerShell itself, unelevated: the commands of the scripts come from the folders that only an administrator writes to, where the person's own folder has modules of the same commands. Nothing is asked of Defender. Slow, as it starts pwsh twice.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void TheCommandsOfAnElevatedScriptComeFromNoFolderOfThePersons()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && File.Exists(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules\Defender\Defender.psd1")), "Defender's module is a part of Windows");
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2el-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            foreach (var (module, command) in new[] { ("Defender", "Add-MpPreference"), ("Another", "Add-MpPreference"), ("Items", "New-Item") })
            {
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(folder, "modules", module)).FullName, $"{module}.psm1"), $"function {command} {{ }}\nExport-ModuleMember -Function {command}");
            }
            var made = Path.Combine(folder, "made.txt");
            // The person's folder first, as PowerShell has it from its start. What is found is written by [IO.File], so by no command.
            string From(string load) => $"$env:PSModulePath = {ElevatedScript.Quoted(Path.Combine(folder, "modules"))} + ';' + $env:PSModulePath\n{load}$from = foreach ($c in 'Add-MpPreference', 'New-Item') {{ (Get-Command $c).Module.Path }}\n[IO.File]::WriteAllLines({ElevatedScript.Quoted(made)}, [string[]]$from)";
            var persons = Path.Combine(folder, "modules");

            RunPwsh(From("")).ShouldBe(0);
            File.ReadAllLines(made).ShouldAllBe(path => path.StartsWith(persons, StringComparison.OrdinalIgnoreCase));

            RunPwsh(From(ElevatedScript.SystemModulesOnly + DefenderExclusions.LoadDefender)).ShouldBe(0);
            var from = File.ReadAllLines(made);
            from.Length.ShouldBe(2);
            from[0].ShouldBe(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules\Defender\Defender.psd1"), StringCompareShould.IgnoreCase);
            from[1].ShouldNotContain(folder, Case.Insensitive);
        }
        finally
        {
            TestDirs.DeleteTree(folder);
        }
    }

    private static int RunPwsh(string script)
    {
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
        {
            start.ArgumentList.Add(arg);
        }
        using var process = Process.Start(start).ShouldNotBeNull();
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        process.WaitForExit(TimeSpan.FromMinutes(1)).ShouldBeTrue();
        return process.ExitCode;
    }

    /// <summary>PowerShell reads the typographic single quotes as it reads the straight one, so each is doubled.</summary>
    [Theory]
    [InlineData(@"C:\src", @"'C:\src'")]
    [InlineData(@"C:\it's here", @"'C:\it''s here'")]
    [InlineData(@"C:\it’s ‘here‘", @"'C:\it’’s ‘‘here‘‘'")]
    [InlineData("$(whoami) `n \"x\"", "'$(whoami) `n \"x\"'")]
    public void ATextIsQuotedSoThatPowerShellTakesItAsItStands(string text, string quoted) => ElevatedScript.Quoted(text).ShouldBe(quoted);

    [Fact]
    public void AProgramsPathIsNoCodeInTheRulesScript() =>
        FirewallLeftovers.Script([@"C:\a\$(x)\it’s.exe"]).ShouldBe(@"netsh advfirewall firewall delete rule name=all dir=in program='C:\a\$(x)\it’’s.exe' | Out-Null");
}
