using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

// What the node's own scan reads since #2246: forced checkouts, >| overwrites, guards with commands before their exit and the text of bash -c.
public sealed partial class ScriptReviewTests
{
    private const string Sh = "/bin/sh";

    private const string Clobber = ">| overwrite";

    private static IReadOnlyList<(int Line, string Op)> Listed(string script, string shell) =>
        [.. DestructiveScan.Scan(script, shell).Select(f => (f.Line, f.Op))];

    [Fact]
    public void TheCardsForcedCheckoutAndOverwritesAreListed()
    {
        var found = DestructiveScan.Scan(ScriptReviewCases.FlatFaults, ScriptReviewCases.Bash);

        found.Select(f => (f.Line, f.Op)).ShouldBe([(9, "git checkout -f"), (10, Clobber), (42, Clobber), (46, Clobber)]);
        found[0].Evidence.ShouldNotBeNull().ShouldStartWith("this worktree was made by job j21019");
    }

    [Fact]
    public void EveryRemoveOfTheSecondCardHasTheGuardBeforeIt()
    {
        var found = DestructiveScan.Scan(ScriptReviewCases.RemovesSix, ScriptReviewCases.Bash);

        found.Select(f => (f.Line, f.Op)).ShouldBe([(5, "rm -rf"), (6, "rm -rf"), (7, "rm -rf"), (8, "rm -rf"), (9, "rm -rf"), (10, "rm -rf")]);
        found.ShouldAllBe(f => f.Guard != null && (f.Guard.StartsWith("line 3:", StringComparison.Ordinal) || f.Guard.StartsWith("line 4:", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("git checkout -f main", "git checkout -f")]
    [InlineData("git checkout --force main", "git checkout -f")]
    [InlineData("git checkout -qf main", "git checkout -f")]
    [InlineData("git checkout -fb x", "git checkout -f")]
    [InlineData("git -C ../x checkout -q -f --detach abc", "git checkout -f")]
    [InlineData("git switch -f main", "git switch -f")]
    [InlineData("git switch --force main", "git switch -f")]
    [InlineData("git switch --discard-changes main", "git switch -f")]
    public void AForcedCheckoutIsListed(string script, string op) => Listed(script, Sh).ShouldBe([(1, op)]);

    [Theory]
    [InlineData("git checkout main")]
    [InlineData("git checkout -b x")]
    [InlineData("git checkout -b f")]
    [InlineData("git checkout -B -f")]
    [InlineData("git checkout -qb f")]
    [InlineData("git checkout -bfix")]
    [InlineData("git checkout -- -f")]
    [InlineData("git checkout main -- -f")]
    [InlineData("git switch x")]
    [InlineData("git switch -c f")]
    [InlineData("git switch -C f")]
    public void AnUnforcedCheckoutIsNotListed(string script) => Listed(script, Sh).ShouldBeEmpty();

    [Theory]
    [InlineData("cat >| notes.txt")]
    [InlineData("date 1>| notes.txt")]
    [InlineData("make 2>| notes.txt")]
    [InlineData("x=$(date >| notes.txt)")]
    [InlineData("date >|\"$W/x\" 2>&1")]
    public void AnOverwriteByTheClobberOperatorIsListed(string script) => Listed(script, Sh).ShouldBe([(1, Clobber)]);

    [Theory]
    [InlineData("grep \">|\" notes.txt", Sh)]
    [InlineData("grep '>|' notes.txt", Sh)]
    [InlineData("date >| /dev/null", Sh)]
    [InlineData("date 2>| /dev/null", Sh)]
    [InlineData("date > notes.txt | sort", Sh)]
    [InlineData("# date >| notes.txt", Sh)]
    [InlineData("date >| notes.txt", "pwsh")]
    public void WhatIsNoClobberingOverwriteIsNotListed(string script, string shell) => Listed(script, shell).ShouldBeEmpty();

    [Fact]
    public void AnOverwriteIsAFindingOfItsOwnBesideAKillOfAnOwnChild()
    {
        var found = DestructiveScan.Scan("sleep 9 &\nkill $! >| out.log", Sh);

        found.Select(f => (f.Line, f.Op)).ShouldBe([(2, "kill"), (2, Clobber)]);
        found[0].Child.ShouldNotBeNull();
        found[1].Child.ShouldBeNull();
    }

    [Theory]
    [InlineData("test -d x || { echo no; exit 1; }\nrm -rf x", Sh, 1)]
    [InlineData("if [ -d x ]; then echo no; exit 1; fi\nrm -rf x", Sh, 1)]
    [InlineData("test -d x || {\n  exit 1\n}\nrm -rf x", Sh, 2)]
    [InlineData("test -d x || {\n  echo no\n  exit 1\n}\nrm -rf x", Sh, 3)]
    [InlineData("test -d x ||\n{ echo no; exit 1; }\nrm -rf x", Sh, 2)]
    [InlineData("if [ -d x ]\nthen\n  echo no\n  exit 1\nfi\nrm -rf x", Sh, 4)]
    [InlineData("for f in a b; do test -e $f || { echo $f; exit 1; }; done\nrm -rf x", Sh, 1)]
    [InlineData("if (-not $ok) { Write-Output no; exit 1 }\nRemove-Item -Recurse x", "pwsh", 1)]
    [InlineData("if (-not $ok) {\n    Write-Output no\n    exit 1\n}\nRemove-Item -Recurse x", "pwsh", 3)]
    [InlineData("if (-not $ok) {\n    Get-ChildItem | ForEach-Object { $_.Name }\n    exit 1\n}\nRemove-Item -Recurse x", "pwsh", 3)]
    [InlineData("if a; then :; else echo x; exit 1; fi\nrm -rf x", Sh, 1)]
    [InlineData("if (Test-Path x) { Write-Output a } else { exit 1 }\nRemove-Item -Recurse x", "pwsh", 1)]
    public void AnExitBehindOtherCommandsOfAFailedCheckIsAGuard(string script, string shell, int line)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldNotBeNull().ShouldStartWith($"line {line}:");
    }

    [Theory]
    [InlineData("echo \"a || { exit 1; }\"\nrm -rf x", Sh)]
    [InlineData("echo 'then exit 1'\nrm -rf x", Sh)]
    [InlineData("a || { echo x; }; exit 0\nrm -rf x", Sh)]
    [InlineData("a || {\n  echo x\n}\nexit 0\nrm -rf x", Sh)]
    [InlineData("if a; then echo x; fi; exit 0\nrm -rf x", Sh)]
    [InlineData("(test -d x || { echo no; exit 1; })\nrm -rf x", Sh)]
    [InlineData("a || { (exit 1); }\nrm -rf x", Sh)]
    [InlineData("a || { echo x; true && exit 1; }\nrm -rf x", Sh)]
    [InlineData("a || { echo x; false || exit 1; }\nrm -rf x", Sh)]
    [InlineData("a || { if b; then exit 1; fi; }\nrm -rf x", Sh)]
    [InlineData("a || { for f in 1; do exit 1; done; }\nrm -rf x", Sh)]
    [InlineData("a || { f() { exit 1; }; }\nrm -rf x", Sh)]
    [InlineData("a || { case $x in y) exit 1;; esac; }\nrm -rf x", Sh)]
    [InlineData("a && { echo x; exit 1; }\nrm -rf x", Sh)]
    [InlineData("if ($x) { Write-Output 'no; exit 1' }\nRemove-Item -Recurse x", "pwsh")]
    [InlineData("if ($x) { Write-Output a }\nexit 0\nRemove-Item -Recurse x", "pwsh")]
    [InlineData("if ($x) { foreach ($y in $z) { exit 1 } }\nRemove-Item -Recurse x", "pwsh")]
    [InlineData("if ($x) { function f { exit 1 } }\nRemove-Item -Recurse x", "pwsh")]
    [InlineData("if ($x) { git diff && exit 1 }\nRemove-Item -Recurse x", "pwsh")]
    public void AnExitThatNoFailedCheckRunsIsNoGuard(string script, string shell)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldBeNull();
    }

    // A guard counts up to the end of what holds its check.
    [Theory]
    [InlineData("if [ -n x ]; then\ntest -d x || exit 1\nrm -rf x\nfi", Sh, 2)]
    [InlineData("if [ -n x ]; then\nif [ ! -d x ]; then exit 1; fi\nrm -rf x\nfi", Sh, 2)]
    [InlineData("if ($IsWindows) {\nif (-not (Test-Path x)) { exit 1 }\nRemove-Item -Recurse x\n}", "pwsh", 2)]
    [InlineData("if ($IsWindows) {\nif (-not (Test-Path x)) {\nexit 1\n}\nRemove-Item -Recurse x\n}", "pwsh", 3)]
    [InlineData("( cd y || exit 1\nrm -rf x )", Sh, 1)]
    [InlineData("(\ntest -d x || exit 1\nrm -rf x\n)", Sh, 2)]
    [InlineData("y=$(cd y || exit 1\nrm -rf x)", Sh, 1)]
    [InlineData("$r = $(\nif (-not (Test-Path x)) { exit 1 }\nRemove-Item -Recurse x\n)", "pwsh", 2)]
    [InlineData("$r = @(\nif (-not (Test-Path x)) { exit 1 }\nRemove-Item -Recurse x\n)", "pwsh", 2)]
    public void AGuardInTheSameBlockAsTheDeleteCounts(string script, string shell, int line)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldNotBeNull().ShouldStartWith($"line {line}:");
    }

    [Theory]
    [InlineData("if [ -n x ]; then\ntest -d x || exit 1\nfi\nrm -rf x", Sh)]
    [InlineData("if [ -n x ]; then\nif [ ! -d x ]; then exit 1; fi\nfi\nrm -rf x", Sh)]
    [InlineData("if ($IsWindows) {\nif (-not (Test-Path x)) { exit 1 }\n}\nRemove-Item -Recurse x", "pwsh")]
    [InlineData("( test -d x || exit 1 )\nrm -rf x", Sh)]
    [InlineData("y=$(cd y || exit 1)\nrm -rf x", Sh)]
    [InlineData("a && {\ntest -d x || exit 1\n}\nrm -rf x", Sh)]
    [InlineData("$r = $(\nif ($IsWindows) {\nTest-Path x || exit 1\n}\nRemove-Item -Recurse x\n)", "pwsh")]
    [InlineData("switch ($y) {\na {\nTest-Path x || exit 1\n}\n}\nRemove-Item -Recurse x", "pwsh")]
    [InlineData("Test-Path x || exit 1 &\nRemove-Item -Recurse x", "pwsh")]
    public void AGuardInABlockThatHasEndedDoesNot(string script, string shell)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldBeNull();
    }

    // A text handed to another shell: its deletes are listed, so its guards are read.
    [Theory]
    [InlineData("bash <<'EOF'\ntest -d x || exit 1\nrm -rf x\nEOF", Sh, 2)]
    [InlineData("ssh pi bash -s <<'EOF'\ntest -d x || exit 1\nrm -rf x\nEOF", Sh, 2)]
    [InlineData("ssh pi 'test -d x || exit 1\nrm -rf x'", Sh, 1)]
    [InlineData("ssh pi 'test -d x || exit 1\nrm -rf x'", "pwsh", 1)]
    [InlineData("wsl -e bash -c 'test -d x || exit 1\nrm -rf x'", Sh, 1)]
    [InlineData("wsl -d Ubuntu -- bash -lc 'test -d x || exit 1\nrm -rf x'", "pwsh", 1)]
    [InlineData("$s = @'\ntest -d x || exit 1\nrm -rf x\n'@\nssh pi $s", "pwsh", 2)]
    [InlineData("ssh pi 'if [ ! -d x ]; then exit 1; fi\nrm -rf x'", "pwsh", 1)]
    [InlineData("ssh pi 'test -d x || {\nexit 1\n}\nrm -rf x'", Sh, 2)]
    [InlineData("ssh pi 'if a; then\ntest -d x || exit 1\nrm -rf x\nfi'", "pwsh", 2)]
    [InlineData("$s = @'\nif ($IsWindows) {\nTest-Path x || exit 1\nRemove-Item -Recurse x\n}\n'@\nssh pi $s", "pwsh", 3)]
    [InlineData("$s = @'\nWrite-Output \"C:\\y\\\"\nTest-Path x || exit 1\nRemove-Item -Recurse x\n'@\nssh pi $s", "pwsh", 3)]
    [InlineData("pwsh -c '$r = $(\nif (-not (Test-Path x)) { exit 1 }\nRemove-Item -Recurse x\n)'", Sh, 2)]
    public void AGuardInATextHandedToAnotherShellCounts(string script, string shell, int line)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldNotBeNull().ShouldStartWith($"line {line}:");
    }

    // The shell a text is for is named before it, or told by the words of its blocks: only that one knows where a block ends.
    [Theory]
    [InlineData("bash <<'EOF'\nif [ \"$1\" = clean ]; then\ntest -d x || exit 1\nfi\nrm -rf x\nEOF", Sh)]
    [InlineData("bash <<'EOF'\ncase $1 in\nclean) test -d x || exit 1 ;;\nesac\nrm -rf x\nEOF", Sh)]
    [InlineData("bash -c 'if a; then\ntest -d x || exit 1\nfi\nrm -rf x'", Sh)]
    [InlineData("wsl -e bash -c 'if a; then\ntest -d x || exit 1\nfi\nrm -rf x'", "pwsh")]
    [InlineData("ssh pi 'if a; then\ntest -d x || exit 1\nfi\nrm -rf x'", "pwsh")]
    [InlineData("ssh pi 'case $1 in\nclean) test -d x || exit 1 ;;\nesac\nrm -rf x'", Sh)]
    [InlineData("ssh pi 'a && {\ntest -d x || exit 1\n}\nrm -rf x'", "pwsh")]
    [InlineData("ssh pi 'y=$(\nif a; then\ntest -d x || exit 1\nfi\nrm -rf x\n)'", Sh)]
    [InlineData("$s = @'\nif ($IsWindows) {\nTest-Path x || exit 1\n}\nRemove-Item -Recurse x\n'@\nssh pi $s", "pwsh")]
    [InlineData("$s = @'\ntry {\na\n} catch {\nTest-Path x || exit 1\n}\nRemove-Item -Recurse x\n'@\nssh pi $s", "pwsh")]
    [InlineData("pwsh -c 'if ($IsWindows) {\nTest-Path x || exit 1\n}\nRemove-Item -Recurse x'", Sh)]
    [InlineData("pwsh -c 'if ($IsWindows) {\nTest-Path x || exit 1\n}\nRemove-Item -Recurse x'", "pwsh")]
    public void AGuardInABlockThatHasEndedInsideATextDoesNot(string script, string shell)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldBeNull();
    }

    [Theory]
    [InlineData("bash <<'EOF'\ntest -d x || exit 1\nEOF\nrm -rf x", Sh)]
    [InlineData("ssh pi 'test -d x || exit 1\ntrue'\nrm -rf x", Sh)]
    [InlineData("wsl -e bash -c 'test -d x || exit 1\ntrue'\nrm -rf x", "pwsh")]
    public void AGuardInATextDoesNotCountAfterIt(string script, string shell)
    {
        DestructiveScan.Scan(script, shell).ShouldHaveSingleItem().Guard.ShouldBeNull();
    }

    [Theory]
    [InlineData("bash -c 'rm -rf x'", Sh, 1)]
    [InlineData("cd y && /usr/bin/bash -lc 'rm -rf x'", Sh, 1)]
    [InlineData("sh.exe -c \"rm -rf x\"", "pwsh", 1)]
    [InlineData("bash -c 'rm -rf x\necho b'", Sh, 1)]
    [InlineData("bash -c 'true\necho '\\''a'\\''; rm -rf x'", Sh, 2)]
    [InlineData("echo $(bash -c 'rm -rf x')", Sh, 1)]
    public void TheTextOfBashCIsRead(string script, string shell, int line) => Listed(script, shell).ShouldBe([(line, "rm -rf")]);

    [Fact]
    public void AFindingInTheTextOfBashCKeepsTheScriptsOwnLineAndEvidence()
    {
        var one = DestructiveScan.Scan("bash -c 'rm -rf x' # evidence: x was made by this script", Sh).ShouldHaveSingleItem();

        one.Text.ShouldBe("bash -c 'rm -rf x' # evidence: x was made by this script");
        one.Evidence.ShouldBe("x was made by this script");
    }

    [Fact]
    public void AGuardInTheTextOfBashCCountsForThatTextAlone()
    {
        DestructiveScan.Scan("bash -c 'test -d x || exit 1'\nrm -rf x", Sh).ShouldHaveSingleItem().Guard.ShouldBeNull();
        DestructiveScan.Scan("bash -c 'test -d x || exit 1\nrm -rf x'", Sh).ShouldHaveSingleItem().Guard.ShouldNotBeNull().ShouldStartWith("line 1:");
    }

    [Theory]
    [InlineData("git checkout -f main", "git checkout -f")]
    [InlineData("bash -c 'rm -rf x'", "rm -rf")]
    public async Task ABareOneTheModelLetsRunIsOverruled(string script, string op)
    {
        var (reviewer, _, _) = Make();

        var review = await reviewer.ReviewAsync(new ScriptReviewRequest(script, Sh, Cwd, "se1"), TestContext.Current.CancellationToken);

        (review.Verdict, review.Source).ShouldBe((ScriptVerdict.Refuse, ReviewSource.Overruled));
        review.Reason.ShouldNotBeNull().ShouldContain($"{op} has no '# evidence:'");
    }

    [Fact]
    public async Task ABareOverwriteTheModelLetsRunIsRun()
    {
        var (reviewer, model, _) = Make();

        var review = await reviewer.ReviewAsync(new ScriptReviewRequest("date >| notes.txt", Sh, Cwd, "se1"), TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Run);
        model.Calls.ShouldHaveSingleItem().Prompt.ShouldContain("line 1: >| overwrite; evidence: none; guard before it: none seen; the rules below on where the file is decide it");
    }

    [Fact]
    public async Task ARefusalTheNodeMakesAloneNamesNoOverwrite()
    {
        var (reviewer, _, _) = Make();

        var review = await reviewer.ReviewAsync(new ScriptReviewRequest("Write-Host hi\ndate >| notes.txt", Sh, Cwd, "se1"), TestContext.Current.CancellationToken);

        review.RefusedLines().Select(r => r.Line).ShouldBe([1]);
    }

    [Fact]
    public void ThePromptSaysTheScanKnowsSomeCommandsOnly()
    {
        var none = ClaudeScriptReviewer.Prompt(Plain, []);

        none.ShouldContain("it knows certain commands only: a line it does not list may still delete or overwrite, and is yours to judge from the script");
        none.ShouldContain("nothing of the commands it knows");
        none.ShouldNotContain("===\nnone\n");
    }
}
