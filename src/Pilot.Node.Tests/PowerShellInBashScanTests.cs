using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PowerShell in a script bash or sh runs (#2074): no process and no model.</summary>
public sealed class PowerShellInBashScanTests
{
    private const string Git = @"git-bash C:\Program Files\Git\bin\bash.exe";

    private static PowerShellInBashFinding One(string script, string shell = Git) => PowerShellInBashScan.Scan(script, shell).ShouldHaveSingleItem();

    [Theory]
    [InlineData("bash -c 'dotnet build' | Tee-Object log.txt", "Tee-Object is a PowerShell cmdlet; use tee")]
    [InlineData("bash -c 'make; Write-Host done'", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("make | Tee-Object log", "Tee-Object is a PowerShell cmdlet; use tee")]
    [InlineData("make; Write-Output done", "Write-Output is a PowerShell cmdlet; use echo")]
    [InlineData("make && Remove-Item -Recurse x", "Remove-Item is a PowerShell cmdlet; use rm")]
    [InlineData("make || Copy-Item a b", "Copy-Item is a PowerShell cmdlet; use cp")]
    [InlineData("(Move-Item a b)", "Move-Item is a PowerShell cmdlet; use mv")]
    [InlineData("x=$(Get-Content f)", "Get-Content is a PowerShell cmdlet; use cat")]
    [InlineData("echo \"$(Get-ChildItem)\"", "Get-ChildItem is a PowerShell cmdlet; use ls")]
    [InlineData("x=`Set-Location y`", "Set-Location is a PowerShell cmdlet; use cd")]
    [InlineData("diff <(Sort-Object a) b", "Sort-Object is a PowerShell cmdlet; use sort")]
    [InlineData("if true; then Select-String x f; fi", "Select-String is a PowerShell cmdlet; use grep")]
    [InlineData("for f in a; do New-Item $f; done", "New-Item is a PowerShell cmdlet; use mkdir -p or touch")]
    [InlineData("if false; then :; else Test-Path x; fi", "Test-Path is a PowerShell cmdlet; use [ -e ... ]")]
    [InlineData("{ Start-Sleep 1; }", "Start-Sleep is a PowerShell cmdlet; use sleep")]
    [InlineData("FOO=1 timeout 60 Invoke-WebRequest u", "Invoke-WebRequest is a PowerShell cmdlet; use curl")]
    [InlineData("write-host hi", "write-host is a PowerShell cmdlet; use echo")]
    [InlineData("ls | tee-object x", "tee-object is a PowerShell cmdlet; use tee")]
    [InlineData("ls | where-object x", "where-object is a PowerShell cmdlet")]
    [InlineData("ls | ForEach-Object x", "ForEach-Object is a PowerShell cmdlet")]
    [InlineData("Import-Module x", "Import-Module is a PowerShell cmdlet")]
    [InlineData("case $x in a) Write-Host y ;; esac", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("eval 'Write-Host x'", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("sh -euc 'zsh -c \"Write-Host x\"'", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("2>/dev/null Get-Content f", "Get-Content is a PowerShell cmdlet; use cat")]
    [InlineData(">log Write-Host x", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("make | Out-Null", "Out-Null is a PowerShell cmdlet; use > /dev/null (in place of the pipe)")]
    [InlineData("make | out-file log", "out-file is a PowerShell cmdlet; use > file (in place of the pipe)")]
    [InlineData("case $x in Debug-Win) Write-Host y ;; esac", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("case $x in @(Get-Item|b)) echo ;& *) Write-Host y ;; esac", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("case $x in a) : ;; esac; Write-Host y", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("case $x in a) : ;; b) : ; esac\t&& Write-Host y", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("[[ $x == a ]] && Write-Host y", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("for ((;;)); do Write-Host y; done", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("echo case x in; Write-Host y", "Write-Host is a PowerShell cmdlet; use echo")]
    [InlineData("echo [[; Write-Host y", "Write-Host is a PowerShell cmdlet; use echo")]
    public void ACmdletAsACommandIsFound(string script, string what)
    {
        var found = One(script);

        found.Line.ShouldBe(1);
        found.Text.ShouldBe(script);
        found.Reason.ShouldBe($"this line runs in bash (the line's head is bash, so all of it is bash text): {what}");
    }

    [Theory]
    [InlineData("echo $env:PATH", "$env:PATH is a PowerShell variable; use $PATH")]
    [InlineData("echo \"$env:PATH\"", "$env:PATH is a PowerShell variable; use $PATH")]
    [InlineData("echo $ENV:Home", "$ENV:Home is a PowerShell variable; use $Home")]
    [InlineData("exit $LASTEXITCODE", "$LASTEXITCODE is a PowerShell variable; use $?")]
    [InlineData("make 2> $null", "$null is a PowerShell variable; use /dev/null (for a redirection)")]
    [InlineData("x=$True", "$True is a PowerShell variable; use true")]
    [InlineData("[ $x = $false ]", "$false is a PowerShell variable; use false")]
    [InlineData("echo ${x:-$env:PATH}", "$env:PATH is a PowerShell variable; use $PATH")]
    [InlineData("bash -c 'echo $env:PATH'", "$env:PATH is a PowerShell variable; use $PATH")]
    [InlineData("pwsh -c \"echo $env:PATH\"", "$env:PATH is a PowerShell variable, and bash expands it before pwsh sees it; put the pwsh text in single quotes")]
    public void APwshOnlyVariableBashWouldExpandIsFound(string script, string what) =>
        One(script).Reason.ShouldEndWith(": " + what);

    [Theory]
    [InlineData("docker-compose up")]
    [InlineData("git-lfs pull")]
    [InlineData("update-alternatives --list java")]
    [InlineData("update-grub; add-shell /bin/x; install-info a; select-editor")]
    [InlineData("echo Tee-Object")]
    [InlineData("echo \"a; Write-Host b\" 'c | Tee-Object'")]
    [InlineData("\"Write-Host\" x")]
    [InlineData("ls # Write-Host $env:PATH")]
    [InlineData("cat <<EOF\nGet-ChildItem\n$env:PATH\nEOF")]
    [InlineData("./Get-Item; /usr/bin/Get-Item; Get-Item.sh")]
    [InlineData("command -v Get-Item")]
    [InlineData("Build-All() { make; }\nBuild-All")]
    [InlineData("function Build-All { make; }\nBuild-All")]
    [InlineData("Build-All () {\n make\n}\nBuild-All")]
    [InlineData("files=(Get-Item Set-Item)")]
    [InlineData("files=(\n  Get-Item\n)")]
    [InlineData("echo '$env:PATH'")]
    [InlineData("echo \\$env:PATH \"\\$null\"")]
    [InlineData("echo $env $environment $nullable $trueish $$true")]
    [InlineData("env=prod; docker pull img/$env:latest")]
    [InlineData("export env=prod; echo $env:latest")]
    [InlineData("local env; declare -r null; readonly true; echo $env:x $null $true")]
    [InlineData("for env in a b; do echo $env:x; done")]
    [InlineData("while read -r env; do echo $env:x; done")]
    [InlineData("pwsh -c 'Get-ChildItem | Tee-Object x'")]
    [InlineData("pwsh -NoProfile -Command 'exit $LASTEXITCODE'")]
    [InlineData("case \"$1\" in\n  Debug-Win) make debug ;;\nesac")]
    [InlineData("case $x in a) echo 1 ;; Test-Unit) echo 2 ;; esac")]
    [InlineData("case $x in\n  Debug-x64|Debug-arm64) echo 1 ;;\n  Build-A | Build-B)\n    echo 2\n    ;;\nesac")]
    [InlineData("case $x in (Debug-Win) echo 1 ;; (Test-Unit|Test-Ui) echo 2 ;; esac")]
    [InlineData("bash -c 'case $x in Debug-x64|Debug-arm64) echo 1 ;; esac'")]
    [InlineData("case $x in @(Get-Item|Set-Item)) echo ;;& Test-Unit) ;; esac")]
    [InlineData("y=$(case $x in a) echo 1 ;; Test-Unit) echo 2 ;; esac)")]
    [InlineData("y=$(case $x in\n Debug-Win|Test-Unit) echo 1 ;; esac)")]
    [InlineData("[[ $n =~ ^(Get-Item|Set-Item)$ ]] && echo y")]
    [InlineData("if [[ $n == @(Get-Item|Set-Item) ]]; then echo y; fi")]
    [InlineData("[[ -n $a ||\n   Get-Item == $b ]]")]
    [InlineData(": \"${env:=prod}\"; docker push r/img-$env:latest")]
    [InlineData("printf -v env prod; echo $env:latest")]
    [InlineData("while getopts e: env; do echo $env:x; done")]
    [InlineData("format-json a.json; copy-file a b; build-html")]
    [InlineData("make > Get-Item")]
    public void WhatBashRunsAsItIsWrittenIsNotFound(string script) => PowerShellInBashScan.Scan(script, Git).ShouldBeEmpty();

    [Theory]
    [InlineData("pwsh")]
    [InlineData("PWSH")]
    public void APwshScriptIsNotRead(string shell) => PowerShellInBashScan.Scan("make | Tee-Object log; $env:PATH", shell).ShouldBeEmpty();

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ALineOfAMultiLineBashCTextIsNamed(string ending)
    {
        var found = One(string.Join(ending, "bash -c '", "make", "Write-Host done", "'"));

        (found.Line, found.Text).ShouldBe((3, "Write-Host done"));
    }

    [Fact]
    public void EachLineIsNamedOnceInOrder() =>
        PowerShellInBashScan.Scan("echo hi\nWrite-Host $env:A; Write-Host b\nx=$(\n  Get-Item y\n)", Git).Select(f => f.Line).ShouldBe([2, 4]);

    [Fact]
    public void ALinuxNodeSaysEveryLineRunsInSh() =>
        One("Write-Host x", ShellScript.UnixShell).Reason.ShouldBe("this line runs in /bin/sh (this node runs every job line in /bin/sh): Write-Host is a PowerShell cmdlet; use echo");
}
