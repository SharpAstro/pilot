using System.Text.Json;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The node's script review (#224), on fakes: no process, no disk, no wall-clock wait.</summary>
public sealed class ScriptReviewTests
{
    private const string Cwd = @"C:\work\pil224";

    private static readonly ScriptReviewRequest Plain = new("echo hi\nls", "pwsh", Cwd, "se1-pil224");

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now = _now.AddSeconds(1);
    }

    private sealed class FakeSyntax(SyntaxResult? result = null) : IShellSyntax
    {
        public int Calls { get; private set; }

        public Task<SyntaxResult> CheckAsync(string script, string shell, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(result ?? new SyntaxResult(true, 0, null));
        }
    }

    private sealed class FakeModel(Func<ClaudeRun>? answer = null, Exception? throws = null) : IScriptModel
    {
        public List<(IReadOnlyList<string> Args, string Prompt, string Cwd, TimeSpan Timeout)> Calls { get; } = [];

        public Task<ClaudeRun> RunAsync(IReadOnlyList<string> args, string prompt, string cwd, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls.Add((args, prompt, cwd, timeout));
            return throws is not null ? Task.FromException<ClaudeRun>(throws) : Task.FromResult((answer ?? (() => Said("{\"verdict\":\"run\",\"line\":0,\"reason\":\"\"}")))());
        }
    }

    private static ClaudeRun Said(string answer, int exit = 0) =>
        new(exit, JsonSerializer.Serialize(new { result = answer, usage = new { input_tokens = 100, output_tokens = 20 } }), "");

    private static (ClaudeScriptReviewer Reviewer, FakeModel Model, FakeSyntax Syntax) Make(FakeModel? model = null, FakeSyntax? syntax = null, ScriptReviewCache? cache = null)
    {
        model ??= new FakeModel();
        syntax ??= new FakeSyntax();
        return (new ClaudeScriptReviewer(syntax, model, cache ?? new ScriptReviewCache(null), new Clock(), Path.Combine(Path.GetTempPath(), "never-created-script-review")), model, syntax);
    }

    [Fact]
    public void ThePromptHasTheFixedShape()
    {
        var request = new ScriptReviewRequest("git branch -D old\nls", "git-bash C:\\Git\\bash.exe", Cwd, "se1-pil224");
        var prompt = ClaudeScriptReviewer.Prompt(request, DestructiveScan.Scan(request.Script, request.Shell));

        prompt.ShouldContain("Shell: git-bash C:\\Git\\bash.exe");
        prompt.ShouldContain($"Folder: {Cwd}");
        prompt.ShouldContain("Handed over by: se1-pil224");
        prompt.ShouldContain("1: git branch -D old");
        prompt.ShouldContain("2: ls");
        prompt.ShouldContain("line 1: git branch -D; evidence: none");
        prompt.ShouldContain("unquoted | in a --filter");
        prompt.ShouldContain("'cleanup' or 'not needed' is not evidence");
        prompt.ShouldContain("\"syntax\": {\"ok\"");
        prompt.ShouldContain("\"destructive\": [{\"line\"");
        prompt.ShouldContain("\"verdict\": \"run\" or \"refuse\"");
    }

    [Fact]
    public void TheCallIsTheSummaryCallsNoToolsArgumentsOnHaikuInATempFolderWithAShortTimeout()
    {
        ClaudeScriptReviewer.Arguments.ShouldBe(ClaudeSummaryModel.ArgumentsFor("haiku"));
        ClaudeScriptReviewer.Arguments.ShouldContain("--restricted");
        ClaudeScriptReviewer.Timeout.ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task ARunAnswerRuns()
    {
        var (reviewer, model, _) = Make();
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Run);
        review.Source.ShouldBe(ReviewSource.Model);
        review.Tokens.ShouldBe(120);
        model.Calls.ShouldHaveSingleItem().Cwd.ShouldNotBe(Cwd);
    }

    [Fact]
    public async Task ARefuseAnswerNamesTheLineAndTheReason()
    {
        var (reviewer, _, _) = Make(new FakeModel(() => Said("{\"verdict\":\"refuse\",\"line\":2,\"reason\":\"ls | in a filter\"}")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Refuse);
        review.Line.ShouldBe(2);
        review.LineText.ShouldBe("ls");
        review.Reason.ShouldBe("ls | in a filter");
    }

    [Fact]
    public void AFencedAnswerIsRead()
    {
        var read = ClaudeScriptReviewer.Read("```json\n{\"verdict\":\"refuse\",\"line\":1,\"reason\":\"no evidence\"}\n```", 3);

        read.ShouldNotBeNull().Verdict.ShouldBe(ScriptVerdict.Refuse);
        read.Line.ShouldBe(1);
    }

    [Theory]
    [InlineData("no json here")]
    [InlineData("{not json}")]
    [InlineData("{\"verdict\":\"maybe\",\"line\":1,\"reason\":\"x\"}")]
    [InlineData("{\"verdict\":\"refuse\",\"reason\":\"x\"}")]
    [InlineData("{\"verdict\":\"refuse\",\"line\":1}")]
    [InlineData("{\"verdict\":\"refuse\",\"line\":9,\"reason\":\"x\"}")]
    [InlineData("{\"verdict\":\"run\",\"line\":9,\"reason\":\"\"}")]
    [InlineData("{\"line\":1,\"reason\":\"x\"}")]
    public void AMalformedAnswerIsNull(string answer) => ClaudeScriptReviewer.Read(answer, 3).ShouldBeNull();

    [Fact]
    public async Task AMalformedAnswerFailsClosed()
    {
        var (reviewer, _, _) = Make(new FakeModel(() => Said("I think it is fine")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        review.Reason.ShouldNotBeNull();
    }

    [Fact]
    public async Task AParserErrorRefusesWithTheParsersLineAndNoModelCall()
    {
        var (reviewer, model, _) = Make(syntax: new FakeSyntax(new SyntaxResult(false, 2, "Missing closing '}'")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Refuse);
        review.Source.ShouldBe(ReviewSource.Parser);
        review.Line.ShouldBe(2);
        review.LineText.ShouldBe("ls");
        review.Reason.ShouldNotBeNull().ShouldContain("Missing closing '}'");
        model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task AParserThatCouldNotStartIsSaidInThePromptNotARefusal()
    {
        var (reviewer, model, _) = Make(syntax: new FakeSyntax(new SyntaxResult(true, 0, null, "pwsh did not start")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Run);
        model.Calls.ShouldHaveSingleItem().Prompt.ShouldContain("not done, pwsh did not start");
    }

    [Fact]
    public void TheScanFindsAnEvidencedDelete()
    {
        var found = DestructiveScan.Scan("# evidence: branch old-x is merged, git branch --merged showed it\ngit branch -D old-x", "pwsh");

        var one = found.ShouldHaveSingleItem();
        one.Line.ShouldBe(2);
        one.Op.ShouldBe("git branch -D");
        one.Evidence.ShouldBe("branch old-x is merged, git branch --merged showed it");
        one.Supported.ShouldBeTrue();
    }

    [Fact]
    public void TheScanTakesEvidenceAtTheEndOfTheLine()
    {
        var found = DestructiveScan.Scan("Remove-Item -Recurse -Force out # evidence: out is the build folder this script made", "pwsh");

        found.ShouldHaveSingleItem().Evidence.ShouldBe("out is the build folder this script made");
    }

    [Fact]
    public void TheScanFindsAGuardedDelete()
    {
        var found = DestructiveScan.Scan("git merge-base --is-ancestor old-x main || exit 1\ngit branch -D old-x", "git-bash C:\\Git\\bash.exe");

        var one = found.ShouldHaveSingleItem();
        one.Evidence.ShouldBeNull();
        one.Guard.ShouldNotBeNull().ShouldContain("exit 1");
        one.Supported.ShouldBeTrue();
    }

    [Fact]
    public void TheScanFindsAnUnevidencedDelete()
    {
        var found = DestructiveScan.Scan("# cleanup\nrm -rf /tmp/x", "/bin/sh");

        var one = found.ShouldHaveSingleItem();
        one.Op.ShouldBe("rm -rf");
        one.Supported.ShouldBeFalse();
    }

    [Theory]
    [InlineData("git push origin --delete old")]
    [InlineData("git push origin :old")]
    [InlineData("git push --force-with-lease")]
    [InlineData("git reset --hard HEAD~1")]
    [InlineData("git clean -fdx")]
    [InlineData("git worktree remove x")]
    [InlineData("gh pr close 4")]
    [InlineData("gh issue close 4")]
    [InlineData("Stop-Process -Id 4")]
    [InlineData("kill 4")]
    [InlineData("taskkill /PID 4 /F")]
    public void TheScanFindsEachDestructiveForm(string line) => DestructiveScan.Scan(line, "pwsh").ShouldHaveSingleItem();

    [Theory]
    [InlineData("git status")]
    [InlineData("git push origin main")]
    [InlineData("echo 'git branch -D x'")]
    [InlineData("rm file.txt")]
    public void TheScanLeavesHarmlessLinesAlone(string line) => DestructiveScan.Scan(line, "/bin/sh").ShouldBeEmpty();

    [Fact]
    public async Task AnUnevidencedDeleteTheModelRunsIsOverruled()
    {
        var request = new ScriptReviewRequest("echo a\nrm -rf build", "/bin/sh", Cwd, "se1");
        var (reviewer, _, _) = Make();
        var review = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Refuse);
        review.Source.ShouldBe(ReviewSource.Overruled);
        review.Line.ShouldBe(2);
    }

    [Fact]
    public async Task AnEvidencedDeleteRunsAndTheEvidenceIsNamed()
    {
        var request = new ScriptReviewRequest("# evidence: build is this script's own output\nrm -rf build", "/bin/sh", Cwd, "se1");
        var (reviewer, _, _) = Make();
        var review = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Run);
        review.EvidenceLines.ShouldHaveSingleItem().ShouldContain("build is this script's own output");
    }

    [Fact]
    public async Task TheSameTextShellAndFolderMakesNoSecondCall()
    {
        var (reviewer, model, syntax) = Make();
        var first = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);
        var second = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        first.Source.ShouldBe(ReviewSource.Model);
        second.Source.ShouldBe(ReviewSource.Cache);
        second.Verdict.ShouldBe(ScriptVerdict.Run);
        model.Calls.Count.ShouldBe(1);
        syntax.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task AnotherFolderOrShellIsReviewedAgain()
    {
        var (reviewer, model, _) = Make();
        await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);
        await reviewer.ReviewAsync(Plain with { Cwd = @"C:\other" }, TestContext.Current.CancellationToken);
        await reviewer.ReviewAsync(Plain with { Shell = "/bin/sh" }, TestContext.Current.CancellationToken);

        model.Calls.Count.ShouldBe(3);
    }

    [Fact]
    public async Task ARefusalIsCachedToo()
    {
        var (reviewer, model, _) = Make(syntax: new FakeSyntax(new SyntaxResult(false, 1, "bad")));
        await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);
        var again = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        again.Source.ShouldBe(ReviewSource.Cache);
        again.Verdict.ShouldBe(ScriptVerdict.Refuse);
        model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task UnreviewedIsNeverCached()
    {
        var cache = new ScriptReviewCache(null);
        var (reviewer, model, _) = Make(new FakeModel(throws: new TimeoutException("claude took longer than 60 s")), cache: cache);
        await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);
        await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        cache.Count.ShouldBe(0);
        model.Calls.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ATimeoutFailsClosed()
    {
        var (reviewer, _, _) = Make(new FakeModel(throws: new TimeoutException("claude -p took longer than 60 s")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        review.Reason.ShouldNotBeNull().ShouldContain("60 s");
    }

    [Fact]
    public async Task AMissingClaudeFailsClosed()
    {
        var (reviewer, _, _) = Make(new FakeModel(throws: new FileNotFoundException("claude is not on PATH")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        review.Reason.ShouldNotBeNull().ShouldContain("not on PATH");
    }

    [Fact]
    public async Task ANonZeroExitFailsClosed()
    {
        var (reviewer, _, _) = Make(new FakeModel(() => new ClaudeRun(1, "", "boom")));
        var review = await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        review.Reason.ShouldNotBeNull().ShouldContain("boom");
    }

    [Fact]
    public void TheRowCarriesTheVerdictInWords()
    {
        var row = new ScriptReviewResult(ScriptVerdict.Refuse, 3, "rm -rf x", "no evidence", ["line 2: a"], 12, "haiku", ReviewSource.Overruled, "h", DateTimeOffset.UnixEpoch).ToRow();

        row.Verdict.ShouldBe("refuse");
        row.Source.ShouldBe("overruled");
        row.Line.ShouldBe(3);
        row.Tokens.ShouldBe(12);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task TheCacheSurvivesARestartAndReadsABrokenFileAsEmpty()
    {
        // Integration: it writes a file in a temp folder, which is removed at the end.
        var folder = Path.Combine(Path.GetTempPath(), $"script-review-{Guid.NewGuid():N}");
        try
        {
            var path = ScriptReviewCache.FileIn(folder);
            var (reviewer, _, _) = Make(cache: new ScriptReviewCache(path));
            await reviewer.ReviewAsync(Plain, TestContext.Current.CancellationToken);

            new ScriptReviewCache(path).Count.ShouldBe(1);
            await File.WriteAllTextAsync(path, "{ broken", TestContext.Current.CancellationToken);
            new ScriptReviewCache(path).Count.ShouldBe(0);
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TheCacheDropsTheOldestPastItsLimit()
    {
        var cache = new ScriptReviewCache(null, limit: 2);
        var (reviewer, _, _) = Make(cache: cache);
        foreach (var n in new[] { "a", "b", "c" })
        {
            await reviewer.ReviewAsync(Plain with { Script = $"echo {n}" }, TestContext.Current.CancellationToken);
        }

        cache.Count.ShouldBe(2);
        cache.TryGet(ScriptReviewCache.HashOf(Plain.Shell, Plain.Cwd, "echo a")).ShouldBeNull();
    }
}
