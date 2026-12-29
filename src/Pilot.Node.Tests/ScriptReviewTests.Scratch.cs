using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

// The handing session's scratch folder (#2152): who has one, what the prompt says about it, and which kept verdicts it binds. No process, no node.
public sealed partial class ScriptReviewTests
{
    private const string Overwrite = "Set-Content -Path C:\\x\\out.cs -Value $emit";

    private const string Refusal = "{\"verdict\":\"refuse\",\"line\":1,\"reason\":\"no\"}";

    /// <summary>A profile folder and a node with session rows, to ask the gate which scratch folders a session's script is reviewed with.</summary>
    private sealed class ScratchNode : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "p2scratch-" + Guid.NewGuid().ToString("N")[..8]);
        private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);

        public FakeScriptReviewer Reviewer { get; } = new();

        public ScriptReviewCache Cache { get; } = new(null);

        public string Folder(string job) => Path.GetFullPath(Path.Combine(_root, "jobs", job, "tmp"));

        public string Made(string job) => Directory.CreateDirectory(Folder(job)).FullName;

        public void Row(string id, string? sessionId = null, params string[] earlier) => _state.PutSession(new SessionRow
        {
            Id = id, SessionId = sessionId ?? id + "-0000-4000-8000-000000000000", Name = "se1-" + id, Kind = SessionKind.Background, Cwd = Cwd,
            Role = SessionRole.Worker, ContextTokens = 1, ContextWindow = 2, State = SessionState.Idle, SpendWeighted = 0,
            LastResponseAt = DateTimeOffset.UnixEpoch, StartedAt = DateTimeOffset.UnixEpoch, EarlierSessionIds = earlier.Length > 0 ? earlier : null,
        });

        private ScriptGate Gate(IScriptReviewer reviewer) => new(_state, reviewer, Cache, new ClaudeProfile(_root));

        /// <summary>The scratch folders the reviewer is told of for a script the session <paramref name="sessionKey"/> hands over.</summary>
        public async Task<IReadOnlyList<string>?> ScratchForJob(string? sessionKey, bool ownScratch = true)
        {
            await Gate(Reviewer).ForJobAsync(Overwrite, Cwd, "se1", sessionKey, TestContext.Current.CancellationToken, ownScratch: ownScratch);
            return Reviewer.Calls[^1].Scratch;
        }

        public async Task<IReadOnlyList<string>?> ScratchForCheck()
        {
            await Gate(Reviewer).RefusalForCheckAsync(Overwrite, Cwd, "PIL1", "leg", TestContext.Current.CancellationToken);
            return Reviewer.Calls[^1].Scratch;
        }

        public void Dispose() => TestDirs.DeleteTree(_root);
    }

    [Fact]
    public async Task ASessionWithARowIsReviewedWithTheScratchFolderOfTheJobItRunsAs()
    {
        using var node = new ScratchNode();
        node.Row("aaaa1111");
        var folder = node.Made("aaaa1111");

        (await node.ScratchForJob("aaaa1111")).ShouldBe([folder]);
        (await node.ScratchForJob("aaaa1111-0000-4000-8000-000000000000")).ShouldBe([folder]);
    }

    [Fact]
    public async Task ASessionResumedUnderANewIdHasTheFoldersOfBothIds()
    {
        using var node = new ScratchNode();
        node.Row("aaaa1111", "bbbb2222-0000-4000-8000-000000000000", "aaaa1111-0000-4000-8000-000000000000");
        var (old, resumed) = (node.Made("aaaa1111"), node.Made("bbbb2222"));

        (await node.ScratchForJob("aaaa1111")).ShouldBe([resumed, old]);
    }

    [Fact]
    public async Task NoRowNoFolderAnotherNodesSessionAndAnIdUnsafeInAPathHaveNoScratchFolder()
    {
        using var node = new ScratchNode();
        node.Row("aaaa1111");
        node.Row("cccc3333");
        node.Row("..");
        node.Made("aaaa1111");
        node.Made("dddd4444");

        (await node.ScratchForJob("dddd4444")).ShouldBeNull("no row here");
        (await node.ScratchForJob(null)).ShouldBeNull("no session");
        (await node.ScratchForJob("cccc3333")).ShouldBeNull("its folder is not there");
        (await node.ScratchForJob("..")).ShouldBeNull("an id that is not safe in a path");
        (await node.ScratchForJob("aaaa1111", ownScratch: false)).ShouldBeNull("a sender the key does not surely name");
    }

    [Fact]
    public async Task ALegCheckHasNoScratchFolder()
    {
        using var node = new ScratchNode();
        node.Row("aaaa1111");
        node.Made("aaaa1111");

        (await node.ScratchForCheck()).ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThePromptNamesTheScratchFolderAndItsRuleOnlyWhenThereIsOne(bool has)
    {
        var request = new ScriptReviewRequest(Overwrite, "pwsh", Cwd, "se1") { Scratch = has ? [@"C:\c\jobs\a\tmp", @"C:\c\jobs\b\tmp"] : null };

        var prompt = ClaudeScriptReviewer.Prompt(request, []);

        prompt.ShouldContain("inside a folder that this run makes new: mktemp -d");
        prompt.Contains(@"Scratch folder of the session that hands it over: C:\c\jobs\a\tmp and C:\c\jobs\b\tmp", StringComparison.Ordinal).ShouldBe(has);
        prompt.Contains("Overwriting a file inside the session's scratch folder", StringComparison.Ordinal).ShouldBe(has);
        prompt.Contains("$CLAUDE_JOB_DIR", StringComparison.Ordinal).ShouldBe(has);
        prompt.Contains("Only overwrites: a delete", StringComparison.Ordinal).ShouldBe(has);
    }

    [Theory]
    [InlineData(ScriptVerdict.Run)]
    [InlineData(ScriptVerdict.Refuse)]
    public async Task AVerdictKeptForOneSessionsFolderIsAskedAgainForAnother(ScriptVerdict verdict)
    {
        var answer = verdict == ScriptVerdict.Run ? "{\"verdict\":\"run\",\"line\":0,\"reason\":\"\"}" : Refusal;
        var (reviewer, model, _) = Make(new FakeModel(() => Said(answer)));
        var one = new ScriptReviewRequest(Overwrite, "pwsh", Cwd, "se1") { Scratch = [@"C:\c\jobs\a\tmp"] };
        var other = one with { Scratch = [@"C:\c\jobs\b\tmp"] };

        var first = await reviewer.ReviewAsync(one, TestContext.Current.CancellationToken);
        var again = await reviewer.ReviewAsync(one, TestContext.Current.CancellationToken);
        var others = await reviewer.ReviewAsync(other, TestContext.Current.CancellationToken);

        (first.Source, again.Source, others.Source).ShouldBe((ReviewSource.Model, ReviewSource.Cache, ReviewSource.Model));
        model.Calls.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(ScriptVerdict.Run)]
    [InlineData(ScriptVerdict.Refuse)]
    public async Task ARunKeptWithNoScratchFolderStandsForASessionWithOneAndARefusalDoesNot(ScriptVerdict verdict)
    {
        var (request, cache, _) = Kept(verdict, ScriptJudged.Now);
        var (reviewer, _, _) = Make(cache: cache);

        var review = await reviewer.ReviewAsync(request with { Scratch = [@"C:\c\jobs\a\tmp"] }, TestContext.Current.CancellationToken);

        review.Source.ShouldBe(verdict == ScriptVerdict.Run ? ReviewSource.Cache : ReviewSource.Model);
    }

    // Overrule and run finds its script by the key and reads it back from the card, so neither may carry the folders.
    [Fact]
    public async Task TheScratchFolderChangesNeitherTheKeyNorTheCardsDetailAndAnOverruleStands()
    {
        var plain = new ScriptReviewRequest(Overwrite, "pwsh", Cwd, "se1");
        var scratched = plain with { Scratch = [@"C:\c\jobs\a\tmp"] };
        var refused = new ScriptReviewResult(ScriptVerdict.Refuse, 1, Overwrite, "why", [], 9, "haiku", ReviewSource.Model, plain.CacheKey(), DateTimeOffset.UnixEpoch) { Judged = ScriptJudged.For(scratched) };

        scratched.CacheKey().ShouldBe(plain.CacheKey());
        ScriptGate.DetailOf(scratched, refused).ShouldBe(ScriptGate.DetailOf(plain, refused));
        var cache = new ScriptReviewCache(null);
        cache.Put(refused);
        cache.Overrule(plain.CacheKey(), "person", DateTimeOffset.UnixEpoch);
        var (reviewer, model, _) = Make(cache: cache);

        (await reviewer.ReviewAsync(plain, TestContext.Current.CancellationToken)).Source.ShouldBe(ReviewSource.RunAnyway);
        model.Calls.ShouldBeEmpty();
    }

    [Fact]
    public void WhichSessionsFolderAKeptVerdictWasJudgedForIsKeptInTheFile()
    {
        var folder = Path.Combine(Path.GetTempPath(), "pilot-review-scratch-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var file = ScriptReviewCache.FileIn(folder);
            var judged = ScriptJudged.Now with { Scratch = "C:\\c\\jobs\\a\\tmp\nC:\\c\\jobs\\b\\tmp" };
            new ScriptReviewCache(file).Put(new ScriptReviewResult(ScriptVerdict.Run, null, null, null, [], 0, null, ReviewSource.Model, "h", DateTimeOffset.UnixEpoch) { Judged = judged });

            new ScriptReviewCache(file).TryGet("h").ShouldNotBeNull().Judged.ShouldBe(judged);
        }
        finally
        {
            TestDirs.DeleteTree(folder);
        }
    }

    [Theory]
    [InlineData("rm -rf /c/c/jobs/a/tmp/out")]
    [InlineData("rm -rf \"$(mktemp -d)\"")]
    public async Task ADeleteInTheScratchFolderOrANewOneIsStillRefused(string script)
    {
        var (reviewer, _, _) = Make();
        var request = new ScriptReviewRequest(script, "/bin/sh", Cwd, "se1") { Scratch = ["/c/c/jobs/a/tmp"] };

        var review = await reviewer.ReviewAsync(request, TestContext.Current.CancellationToken);

        review.Verdict.ShouldBe(ScriptVerdict.Refuse);
        review.Reason.ShouldNotBeNull().ShouldStartWith("rm -rf has no '# evidence:'");
    }
}
