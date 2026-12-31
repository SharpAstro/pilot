using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

// What needs no evidence (#2124, #2147), and the verdicts kept from before it did. The model here says run, so a refusal is the node's own.
public sealed partial class ScriptReviewTests
{
    private static async Task<ScriptReviewResult> ModelSaysRun(string script, string shell)
    {
        var (reviewer, _, _) = Make();
        return await reviewer.ReviewAsync(new ScriptReviewRequest(script, shell, Cwd, "se1"), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("Remove-Item Env:NODE_OPTIONS -ErrorAction SilentlyContinue; dotnet build -c Release", "pwsh")]
    [InlineData("Remove-Item -Recurse Env:NODE_OPTIONS", "pwsh")]
    [InlineData("ri -r -fo Env:A,Env:B", "pwsh")]
    [InlineData("del Env:\\A -Recurse -ea SilentlyContinue 2>$null", "pwsh")]
    [InlineData("rd -Path Env:A -Recurse", "pwsh")]
    [InlineData("unset NODE_OPTIONS\ndotnet build -c Release", "/bin/sh")]
    [InlineData("env -u NODE_OPTIONS dotnet build -c Release", "/bin/sh")]
    public async Task RemovingAVariableOfThisProcessNeedsNoEvidence(string script, string shell)
    {
        DestructiveScan.Scan(script, shell).ShouldBeEmpty();
        DestructiveScan.EnvRemovals(script, shell).ShouldHaveSingleItem().Line.ShouldBe(1);

        (await ModelSaysRun(script, shell)).Verdict.ShouldBe(ScriptVerdict.Run);
    }

    [Theory]
    [InlineData("Remove-Item -Recurse Env:A, build", "pwsh", "Remove-Item -Recurse")]
    [InlineData("Remove-Item -Recurse -Path Env:A build", "pwsh", "Remove-Item -Recurse")]
    [InlineData("Remove-Item -Recurse -Path:build", "pwsh", "Remove-Item -Recurse")]
    [InlineData("Remove-Item Env:A; Remove-Item -Recurse build", "pwsh", "Remove-Item -Recurse")]
    [InlineData("Remove-Item -Recurse Env:A,\n    build", "pwsh", "Remove-Item -Recurse")]
    [InlineData("unset NAME; rm -rf build", "/bin/sh", "rm -rf")]
    [InlineData("env -u X rm -rf build", "/bin/sh", "rm -rf")]
    [InlineData("sudo -u root rm -rf build", "/bin/sh", "rm -rf")]
    [InlineData("pgrep dotnet | xargs kill", "/bin/sh", "kill")]
    public async Task ADeleteBesideItOrBehindAWrapperIsStillRefused(string script, string shell, string op)
    {
        var review = await ModelSaysRun(script, shell);

        review.Verdict.ShouldBe(ScriptVerdict.Refuse);
        review.Reason.ShouldNotBeNull().ShouldStartWith($"{op} has no '# evidence:'");
    }

    [Fact]
    public void LookingAProgramUpIsNoKill() => DestructiveScan.Scan("command -v kill", "/bin/sh").ShouldBeEmpty();

    [Fact]
    public void TheShapesOwnRefusedEntryReadsAsARun()
    {
        var prompt = ClaudeScriptReviewer.Prompt(new ScriptReviewRequest("echo a", "/bin/sh", Cwd, "se1"), []);
        var entries = System.Text.RegularExpressions.Regex.Matches(prompt, "\"refused\": \\[[^\\]]*\\]").Single().Value;

        ClaudeScriptReviewer.Read($"{{\"verdict\":\"run\",{entries}}}", 1).ShouldNotBeNull().Verdict.ShouldBe(ScriptVerdict.Run);
    }

    [Fact]
    public void ThePromptNamesEachRemovedVariableByLine()
    {
        var request = new ScriptReviewRequest("echo a\nRemove-Item Env:X; ls", "pwsh", Cwd, "se1");

        ClaudeScriptReviewer.Prompt(request, DestructiveScan.Scan(request.Script, request.Shell))
            .ShouldContain("- line 2: 'Remove-Item Env:X' removes a variable of this process only and needs no evidence; judge the rest of the line as ever");
    }

    [Theory]
    [InlineData("sleep 9 &\nkill $!", "/bin/sh")]
    [InlineData("sleep 9 &\nkill -9 \"$!\" 2>/dev/null", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\nkill -TERM $pid", "/bin/sh")]
    [InlineData("sleep 9 & pid=\"$!\"\nkill -s TERM ${pid}", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\necho \"server $pid\"\nif kill -0 $pid; then kill $pid; fi", "/bin/sh")]
    [InlineData("$p = Start-Process pwsh -PassThru\nStop-Process -Id $p.Id -Force", "pwsh")]
    [InlineData("$Server = Start-Process pwsh -ArgumentList '-File','x.ps1' -PassThru\nStop-Process $server.Id -ErrorAction SilentlyContinue", "pwsh")]
    [InlineData("$p = Start-Process pwsh -PassThru\ntaskkill /PID $p.Id /T /F", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nif ($p -and !$p.HasExited) { Stop-Process -Id $p.Id }", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nif (-not $p) { exit 1 }\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("sleep 9 &\npid=$!\nif [ $pid = 4 ]; then echo \"pid is $pid\"; fi\ntail --pid=$pid -f log\nkill $pid", "/bin/sh")]
    public async Task AKillOfAChildTheScriptStartedNeedsNoEvidence(string script, string shell)
    {
        DestructiveScan.Scan(script, shell).ShouldAllBe(f => f.Child != null);

        var review = await ModelSaysRun(script, shell);

        review.Verdict.ShouldBe(ScriptVerdict.Run);
        review.EvidenceLines.ShouldContain(e => e.Contains("ends a child this script started"));
    }

    [Theory]
    [InlineData("kill 4", "/bin/sh")]
    [InlineData("sleep 9 &\nkill $1", "/bin/sh")]
    [InlineData("sleep 9 &\nkill -9 -1", "/bin/sh")]
    [InlineData("sleep 9 &\nkill $! 4", "/bin/sh")]
    [InlineData("sleep 9 &\nkill $!; kill 4", "/bin/sh")]
    [InlineData("sleep 9 &\nkill $!; rm -rf build", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\npid=4\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\nread -r pid < server.pid\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\nfor pid in $(pgrep x); do kill $pid; done", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\n: \"${other:=1}\" \"${pid:=4}\"\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\nsource other.sh\nkill $pid", "/bin/sh")]
    [InlineData("kill $pid\npid=$!", "/bin/sh")]
    [InlineData("pid=$(pgrep x)\nkill $pid", "/bin/sh")]
    [InlineData("Stop-Process -Id 4", "pwsh")]
    [InlineData("Stop-Process -Name dotnet", "pwsh")]
    [InlineData("$p = Get-Process dotnet\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\n$P = Get-Process y\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\n$p.Id = 4\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nforeach ($p in Get-Process y) { Stop-Process -Id $p.Id }", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nStop-Process -Id $p.Id, 4", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\ntaskkill /IM dotnet.exe /PID $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nfunction Halt($p) { Stop-Process -Id $p.Id }\nHalt (Get-Process dotnet)", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nfilter Halt($p) { Stop-Process -Id $p.Id }", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nfunction Halt($a, $p) { taskkill /PID $p.Id /T /F }", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nfunction Halt { param([Parameter(Mandatory)] $p) Stop-Process -Id $p.Id }", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nfunction Halt {\n    param(\n        [Parameter(Mandatory)]\n        $p\n    )\n    Stop-Process -Id $p.Id\n}", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nfunction Stop-If($p) { Stop-Process -Id $p.Id }", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\n($p) = Get-Process dotnet\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nGet-Process dotnet -OutVar p\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\nSet-Item Variable:p (Get-Process dotnet)\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$p = Start-Process x -PassThru\n$q = 1; . .\\other.ps1\nStop-Process -Id $p.Id", "pwsh")]
    [InlineData("$_ = Start-Process x -PassThru\nGet-Process dotnet | ForEach-Object { Stop-Process -Id $_.Id }", "pwsh")]
    [InlineData("sleep 9 &\npid=$!\nlet \"pid = 4\"\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\nlet \"pid += 4\"\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\n: $((pid=4))\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\n(( pid++ ))\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\nprintf -vpid 4\nkill $pid", "/bin/sh")]
    [InlineData("sleep 9 &\npid=$!\npid[0]=4\nkill $pid", "/bin/sh")]
    [InlineData("command rm -v -rf build", "/bin/sh")]
    public async Task AKillOfAnythingElseIsStillRefused(string script, string shell) =>
        (await ModelSaysRun(script, shell)).Verdict.ShouldBe(ScriptVerdict.Refuse);

    // What only the model can tell apart: the node must not refuse the harmless copy, and the rules are in the prompt for its neighbours.
    [Fact]
    public void TheNodesScanLeavesTheMutationScriptAndItsNeighboursToTheModel()
    {
        ScriptReviewCases.Case[] mutations = [ScriptReviewCases.MutateAsItIs, ScriptReviewCases.MutateNoFinally, ScriptReviewCases.MutatePidFromArgv, ScriptReviewCases.MutateOutsideFolder];
        mutations.Select(m => m.Script).ShouldBeUnique();
        foreach (var one in mutations)
        {
            DestructiveScan.Scan(one.Script, one.Shell).ShouldBeEmpty(one.Name);
            var prompt = ClaudeScriptReviewer.Prompt(one.Request(), []);
            prompt.ShouldContain("A kill by name, pattern or command-line argument, or of an id taken from an argument, a file or a listing, needs evidence.");
            prompt.ShouldContain("A file outside Folder, or one not put back that way, needs evidence.");
            prompt.ShouldContain("setx, SetEnvironmentVariable for User or Machine, HKCU:\\Environment");
        }
    }

    private static (ScriptReviewRequest Request, ScriptReviewCache Cache, string Hash) Kept(ScriptVerdict verdict, ScriptJudged? judged)
    {
        var request = new ScriptReviewRequest("Remove-Item Env:X", "pwsh", Cwd, "se1");
        var cache = new ScriptReviewCache(null);
        var hash = request.CacheKey();
        cache.Put(new ScriptReviewResult(verdict, null, null, null, [], 9, "haiku", ReviewSource.Model, hash, DateTimeOffset.UnixEpoch) { Judged = judged });
        return (request, cache, hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(3)]
    public async Task ARefusalKeptFromOtherRulesIsAskedAgainOnce(int? rules)
    {
        var (request, cache, hash) = Kept(ScriptVerdict.Refuse, rules is { } n ? new ScriptJudged(n) : null);
        var (reviewer, model, _) = Make(new FakeModel(() => Said("{\"verdict\":\"refuse\",\"line\":1,\"reason\":\"no\"}")), cache: cache);

        var first = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);
        var second = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);

        (first.Source, second.Source, second.Verdict).ShouldBe((ReviewSource.Model, ReviewSource.Cache, ScriptVerdict.Refuse));
        model.Calls.Count.ShouldBe(1);
        cache.TryGet(hash).ShouldNotBeNull().Judged.ShouldBe(ScriptJudged.Now);
    }

    // A run kept from rules that let through what the search rule refuses (#2256) is asked again, once.
    [Theory]
    [InlineData(null)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ARunKeptFromRulesBeforeTheSearchRuleIsAskedAgainOnce(int? rules)
    {
        var (request, cache, hash) = Kept(ScriptVerdict.Run, rules is { } n ? new ScriptJudged(n) : null);
        var (reviewer, model, _) = Make(cache: cache);

        var first = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);
        var second = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);

        (first.Source, second.Source).ShouldBe((ReviewSource.Model, ReviewSource.Cache));
        model.Calls.Count.ShouldBe(1);
        cache.TryGet(hash).ShouldNotBeNull().Judged.ShouldBe(ScriptJudged.Now);
    }

    [Theory]
    [InlineData(ScriptVerdict.Run)]
    [InlineData(ScriptVerdict.Refuse)]
    public async Task AKeptVerdictFromTheseRulesStands(ScriptVerdict verdict)
    {
        var (request, cache, _) = Kept(verdict, ScriptJudged.Now);
        var (reviewer, model, _) = Make(cache: cache);

        var review = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);

        (review.Verdict, review.Source).ShouldBe((verdict, ReviewSource.Cache));
        model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARunTheyAllowedWithRunAnywayStandsWhateverRulesItWasJudgedUnder()
    {
        var (request, cache, hash) = Kept(ScriptVerdict.Run, null);
        cache.Overrule(hash, "person", DateTimeOffset.UnixEpoch);
        var (reviewer, model, _) = Make(cache: cache);

        (await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken)).Source.ShouldBe(ReviewSource.RunAnyway);
        model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOverruledRefusalFromOlderRulesStands()
    {
        var (request, cache, hash) = Kept(ScriptVerdict.Refuse, null);
        cache.Overrule(hash, "person", DateTimeOffset.UnixEpoch);
        var (reviewer, model, _) = Make(cache: cache);

        (await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken)).Source.ShouldBe(ReviewSource.RunAnyway);
        model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void WhatAVerdictWasJudgedUnderIsKeptInTheFile()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pilot-review-judged-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var file = ScriptReviewCache.FileIn(folder);
            new ScriptReviewCache(file).Put(new ScriptReviewResult(ScriptVerdict.Refuse, 1, "x", "why", [], 0, null, ReviewSource.Model, "h", DateTimeOffset.UnixEpoch) { Judged = ScriptJudged.Now });

            new ScriptReviewCache(file).TryGet("h").ShouldNotBeNull().Judged.ShouldBe(ScriptJudged.Now);
        }
        finally
        {
            TestDirs.DeleteTree(folder);
        }
    }
}
