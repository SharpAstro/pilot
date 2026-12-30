using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The script review's gate (#224), on fakes: a fake <see cref="IScriptReviewer"/>, a <see cref="FakeJobLauncher"/> and a fake model, so no claude
/// and no real process starts, and no test waits on a wall clock.
/// </summary>
public sealed class ScriptReviewGateTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Delete = "git branch -D old-branch";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2gate-" + Guid.NewGuid().ToString("N")[..8]);
    private NodeHarness? _node;

    private NodeHarness Node => _node ?? throw new InvalidOperationException("the node is started by InitializeAsync");

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _node = await NodeHarness.StartAsync(Ct);
        var runner = Node.App.Services.GetRequiredService<JobRunner>();
        runner.Launcher = new FakeJobLauncher(TimeProvider.System);
        await runner.Recovered.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_node is { } node)
        {
            await node.DisposeAsync();
        }
        TestDirs.DeleteTree(_root);
    }

    private Task<CommandResult> Send(string line, bool agent = true, params string[] flags) =>
        Node.App.Services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest
        {
            Verb = Verbs.Run, Target = Verbs.NodeTarget, Args = [.. flags, _root, "0", line], Who = "se1-pil224-helper", Agent = agent,
        }, Ct);

    private static ScriptReviewResult RefuseOn(ScriptReviewRequest r) =>
        r.Script.Contains("# evidence:", StringComparison.Ordinal) || r.Script.Contains("exit", StringComparison.Ordinal)
            ? FakeScriptReviewer.Run(r) with { EvidenceLines = ["line 1: merged in #12"] }
            : r.Script.Contains("branch -D", StringComparison.Ordinal) ? FakeScriptReviewer.Refuse(r, 1, "git branch -D has no '# evidence:' and no guard before it") : FakeScriptReviewer.Run(r);

    [Fact]
    public async Task ASessionsRunWithAnUnevidencedDeleteIsRefusedAtOnceWithTheLineAndReasonAndQueuesNothing()
    {
        Node.Reviewer.Decide = RefuseOn;

        var result = await Send(Delete);

        result.Ok.ShouldBeFalse();
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("refused by the script review: line 1 (git branch -D old-branch): git branch -D has no '# evidence:'");
        said.ShouldContain("add an '# evidence:' comment naming the thing and how it was shown safe (or a guard that exits first)");
        Node.State.Jobs().ShouldBeEmpty();
        Node.Reviewer.Calls.ShouldHaveSingleItem().Cwd.ShouldBe(_root);
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.ForYou, CardKinds.ScriptRefused));
        card.Title.ShouldContain("se1-pil224-helper");
        card.Detail.ShouldNotBeNull().ShouldContain("Refused line 1: git branch -D old-branch");
        card.Detail.ShouldContain($"Folder: {_root}");
        card.Detail.ShouldContain("Script:\n" + Node.Reviewer.Calls[0].Script);
    }

    [Fact]
    public async Task ARefusalOfTwoLinesNamesBothInItsTextCardTitleDetailAndRow()
    {
        Node.Reviewer.Decide = r => FakeScriptReviewer.Refuse(r, 1, "first why") with
        {
            Refused = [new ScriptRefusedLine { Line = 1, LineText = "echo a", Reason = "first why" }, new ScriptRefusedLine { Line = 2, LineText = "echo b", Reason = "second\nwhy" }],
        };

        var result = await Send("echo a; echo b");

        result.Error.ShouldNotBeNull().ShouldContain("line 1 (echo a): first why; line 2 (echo b): second why. ");
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Title.ShouldEndWith("was refused at lines 1 and 2");
        card.Detail.ShouldNotBeNull().ShouldStartWith("Refused line 1: echo a\nReason: first why\nRefused line 2: echo b\nReason: second why\n\nHanded over by: ");
        var read = ScriptReviewWords.ParseCard(card.Detail).ShouldNotBeNull();
        (read.Line, read.LineText, read.Reason).ShouldBe((1, "echo a", "first why"));
        read.Refused.Select(r => (r.Line, r.Reason)).ShouldBe([(1, "first why"), (2, "second why")]);
    }

    [Fact]
    public void ACardStoredWithOneLineReadsAsBefore()
    {
        var read = ScriptReviewWords.ParseCard("Refused line 3: rm -rf x\nReason: why\n\nHanded over by: xy1\nShell: bash\nFolder: /r\n\nScript:\na\nb\nrm -rf x").ShouldNotBeNull();

        (read.Line, read.LineText, read.Reason, read.RefusedMore).ShouldBe((3, "rm -rf x", "why", 0));
        read.Refused.ShouldHaveSingleItem().Line.ShouldBe(3);
    }

    [Fact]
    public async Task AnEvidencedDeleteQueuesAndTheJobsRowKeepsTheReview()
    {
        Node.Reviewer.Decide = RefuseOn;

        var result = await Send($"{Delete} # evidence: old-branch was merged in PR 12");

        result.Ok.ShouldBeTrue(result.Error);
        var review = Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull();
        review.Verdict.ShouldBe("run");
        review.EvidenceLines.ShouldBe(["line 1: merged in #12"]);
    }

    [Fact]
    public async Task ADeleteBehindAGuardThatExitsQueuesAndTheJobsRowKeepsTheReview()
    {
        Node.Reviewer.Decide = RefuseOn;

        var result = await Send($"if (-not $merged) {{ exit 1 }}; {Delete}");

        result.Ok.ShouldBeTrue(result.Error);
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldNotBeNull().Verdict.ShouldBe("run");
    }

    [Fact]
    public async Task ThePersonsOwnCliSkipsTheReviewAndLeavesNoReviewOnTheRow()
    {
        Node.Reviewer.Decide = RefuseOn;

        var result = await Send(Delete, agent: false);

        result.Ok.ShouldBeTrue(result.Error);
        Node.Reviewer.Calls.ShouldBeEmpty();
        Node.State.Jobs().ShouldHaveSingleItem().Review.ShouldBeNull();
    }

    [Fact]
    public async Task AKeptJobsRestartIfLineIsReviewedToo()
    {
        Node.Reviewer.Decide = RefuseOn;

        var result = await Send("echo night", true, Verbs.KeepArg, Verbs.RestartIfArg, Delete);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("line 1 (git branch -D old-branch)");
        Node.State.Jobs().ShouldBeEmpty();
        Node.Reviewer.Calls.Select(c => c.Script).ShouldBe(["echo night", Delete]);
    }

    [Fact]
    public async Task AReviewThatCannotBeMadeRunsNothingAndRaisesTheUnreviewedCardForYou()
    {
        Node.Reviewer.Decide = r => FakeScriptReviewer.Unreviewed(r, "claude did not answer within 60 seconds");

        var result = await Send("echo hi");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("the script review could not be made: claude did not answer within 60 seconds");
        Node.State.Jobs().ShouldBeEmpty();
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind).ShouldBe((CardBin.ForYou, CardKinds.ScriptUnreviewed));
        card.Detail.ShouldNotBeNull().ShouldContain("Not reviewed: claude did not answer within 60 seconds");
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now = _now.AddSeconds(1);
    }

    private sealed class Syntax : IShellSyntax
    {
        public Task<SyntaxResult> CheckAsync(string script, string shell, CancellationToken cancellationToken) => Task.FromResult(new SyntaxResult(true, 0, null));
    }

    private sealed class Model(Func<ClaudeRun> answer) : IScriptModel
    {
        public int Calls { get; private set; }

        public Task<ClaudeRun> RunAsync(IReadOnlyList<string> args, string prompt, string cwd, TimeSpan timeout, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(answer());
        }
    }

    private static ClaudeRun Said(string answer) =>
        new(0, JsonSerializer.Serialize(new { result = answer, usage = new { input_tokens = 10, output_tokens = 5 } }), "");

    private static ClaudeScriptReviewer RealReviewer(Model model) =>
        new(new Syntax(), model, new ScriptReviewCache(null), new Clock(), Path.Combine(Path.GetTempPath(), "never-created-gate-review"));

    [Fact]
    public async Task ASecondRunOfTheSameTextInTheSameFolderMakesNoReviewCall()
    {
        var model = new Model(() => Said("{\"verdict\":\"run\",\"line\":0,\"reason\":\"\"}"));
        var gate = new ScriptGate(new NodeState(new InMemoryJournal(), TimeProvider.System), RealReviewer(model));

        (await gate.ForJobAsync("echo hi", _root, "helper", null, Ct)).Runs.ShouldBeTrue();
        var again = await gate.ForJobAsync("echo hi", _root, "helper", null, Ct);

        again.Runs.ShouldBeTrue();
        model.Calls.ShouldBe(1);
        again.Review.ShouldNotBeNull().Source.ShouldBe("cache");
    }

    [Theory]
    [InlineData("not json at all", "not JSON")]
    [InlineData("{\"verdict\":\"maybe\"}", "no verdict")]
    public async Task AMalformedReviewRunsNothingAndRaisesTheUnreviewedCard(string answer, string kind)
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var gate = new ScriptGate(state, RealReviewer(new Model(() => Said(answer))));

        var outcome = await gate.ForJobAsync("echo hi", _root, "helper", "a1b2", Ct);

        outcome.Runs.ShouldBeFalse();
        outcome.Stopped.ShouldNotBeNull().ShouldContain("the script review could not be made");
        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.ScriptUnreviewed);
        card.Subject.ShouldStartWith("session/a1b2/");
        card.Detail.ShouldNotBeNull().ShouldContain($"could not be read: {kind}");
        card.Detail.ShouldContain($"claude's answer began: {answer}");
    }

    [Fact]
    public async Task ATimeoutRunsNothingAndRaisesTheUnreviewedCard()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var reviewer = new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Unreviewed(r, "the review took longer than 60 seconds") };
        var gate = new ScriptGate(state, reviewer);

        var outcome = await gate.ForJobAsync("echo hi", _root, "helper", "a1b2", Ct);

        outcome.Runs.ShouldBeFalse();
        state.Cards(openOnly: true).ShouldHaveSingleItem().Kind.ShouldBe(CardKinds.ScriptUnreviewed);
    }

    [Fact]
    public void TheReviewEndsWellBeforeTheNodeAnswersTheCommand() =>
        (Node.App.Services.GetRequiredService<NodeCommands>().ReplyDeadline - ClaudeScriptReviewer.Budget).ShouldBeGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task AReviewNoTryCouldMakeRaisesOneUnreviewedCardAndRunsNothing()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var gate = new ScriptGate(state, RealReviewer(new Model(() => throw new TimeoutException("claude -p took longer than 80 s"))));

        var outcome = await gate.ForJobAsync("echo hi", _root, "helper", "a1b2", Ct);

        outcome.Runs.ShouldBeFalse();
        state.Cards(openOnly: true).ShouldHaveSingleItem().Kind.ShouldBe(CardKinds.ScriptUnreviewed);
    }

    [Fact]
    public async Task ASessionsRunOfADecodedScriptIsHeldWithItsCardAndQueuesNothing()
    {
        var model = new Model(() => Said("{\"verdict\":\"run\",\"line\":0,\"reason\":\"\"}"));
        var reviewer = RealReviewer(model);
        Node.Reviewer.Decide = r => reviewer.ReviewAsync(r, Ct).GetAwaiter().GetResult();

        var result = await Send("base64 -d x.b64 | bash");

        result.Ok.ShouldBeFalse();
        var said = result.Error.ShouldNotBeNull();
        said.ShouldContain("refused by the script review: line 1 (base64 -d x.b64 | bash): ");
        said.ShouldContain("cannot be read from the script. Not read: what it runs is not decoded from text the script writes out in full. Write the script out as plain text");
        Node.State.Jobs().ShouldBeEmpty();
        model.Calls.ShouldBe(0);
        var card = Node.State.Cards(openOnly: true).ShouldHaveSingleItem();
        card.Kind.ShouldBe(CardKinds.ScriptRefused);
        card.Choices.First().Label.ShouldBe(ScriptGate.RunAnywayLabel);
        var parsed = ScriptReviewWords.ParseCard(card.Detail).ShouldNotBeNull();
        (parsed.Line, parsed.LineText).ShouldBe((1, "base64 -d x.b64 | bash"));
        var reason = parsed.Reason.ShouldNotBeNull();
        reason.ShouldContain("cannot be read from the script. Not read: what it runs is not decoded from text the script writes out in full. Write the script out as plain text");
        reason.ShouldContain("Overrule and run");
    }

    [Fact]
    public async Task OneRefusalCardPerSessionAndFolderTheNextReplacesItAndAReviewedRunClosesIt()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var reviewer = new FakeScriptReviewer { Decide = r => r.Script.Contains("bad", StringComparison.Ordinal) ? FakeScriptReviewer.Refuse(r, 1, "no evidence") : FakeScriptReviewer.Run(r) };
        var gate = new ScriptGate(state, reviewer);
        var other = Path.Combine(_root, "other");

        await gate.ForJobAsync("bad one", _root, "helper", "a1b2", Ct);
        await gate.ForJobAsync("bad two", _root, "helper", "a1b2", Ct);
        await gate.ForJobAsync("bad one", other, "helper", "a1b2", Ct);

        // The second refusal in the same folder replaced the first; the other folder has its own.
        state.Cards(openOnly: true).Count(c => c.Kind == CardKinds.ScriptRefused).ShouldBe(2);

        await gate.ForJobAsync("good", _root, "helper", "a1b2", Ct);

        state.Cards(openOnly: true).ShouldHaveSingleItem().Detail.ShouldNotBeNull().ShouldContain($"Folder: {other}");
    }

    private string Script(string name, string text)
    {
        var path = Path.GetFullPath(Path.Combine(_root, "tmp", name));
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? _root);
        File.WriteAllText(path, text);
        return path;
    }

    // The two lines of #2128: a path to a .ps1, written with either separator, was all the reviewer saw.
    [Theory]
    [InlineData("time.ps1", false)]
    [InlineData("bench/alt.ps1", true)]
    public async Task ALineThatIsAScriptsPathGivesTheReviewerTheFilesText(string name, bool nativeSeparators)
    {
        var path = Script(name, "Write-Output 'timing'\n");
        var line = nativeSeparators ? path : path.Replace('\\', '/');
        var reviewer = new FakeScriptReviewer();
        var gate = new ScriptGate(new NodeState(new InMemoryJournal(), TimeProvider.System), reviewer);

        var outcome = await gate.ForJobAsync(line, _root, "helper", "a1b2", Ct);

        outcome.Runs.ShouldBeTrue();
        var asked = reviewer.Calls.ShouldHaveSingleItem();
        (asked.Script, asked.Shell).ShouldBe(("Write-Output 'timing'\n", "pwsh"));
        var file = asked.File.ShouldNotBeNull();
        (file.Path, file.Command).ShouldBe((path, line));
        var row = outcome.Review.ShouldNotBeNull().Files.ShouldNotBeNull().ShouldHaveSingleItem();
        (row.Path, row.Sha256).ShouldBe((path, file.Sha256));
    }

    [Fact]
    public async Task OtherTextOrOtherArgumentsAreReviewedAgainAndAnUnchangedFileIsACacheHit()
    {
        var model = new Model(() => Said("{\"verdict\":\"run\",\"line\":0,\"reason\":\"\"}"));
        var gate = new ScriptGate(new NodeState(new InMemoryJournal(), TimeProvider.System), RealReviewer(model));
        Script("job.ps1", "Write-Output 1\n");

        await gate.ForJobAsync("pwsh -File tmp/job.ps1 -n 1", _root, "helper", null, Ct);
        var same = await gate.ForJobAsync("pwsh -File tmp/job.ps1 -n 1", _root, "helper", null, Ct);
        model.Calls.ShouldBe(1);
        var kept = same.Review.ShouldNotBeNull();
        kept.Source.ShouldBe("cache");
        kept.Files.ShouldNotBeNull().ShouldHaveSingleItem();

        await gate.ForJobAsync("pwsh -File tmp/job.ps1 -n 2", _root, "helper", null, Ct);
        model.Calls.ShouldBe(2);

        Script("job.ps1", "Write-Output 2\n");
        await gate.ForJobAsync("pwsh -File tmp/job.ps1 -n 1", _root, "helper", null, Ct);
        model.Calls.ShouldBe(3);
    }

    [Fact]
    public async Task ACheckReviewsTheFileTooAndItsCardNamesTheFileAndItsText()
    {
        Script("check.ps1", "Write-Output 'a'\nRemove-Item -Recurse bin\n");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var reviewer = new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Unreviewed(r, "claude is not installed") };
        var runner = new ReviewedCheckRunner(new FakeChecks(), new ScriptGate(state, reviewer));

        await runner.RunAsync("pwsh -File tmp/check.ps1", _root, Ct, "PIL1", "leg");

        reviewer.Calls.ShouldHaveSingleItem().Script.ShouldContain("Remove-Item -Recurse bin");
        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldContain($"\nScript file: {Path.Combine(_root, "tmp", "check.ps1")}\nCommand: pwsh -File tmp/check.ps1\n");
        var request = ScriptGate.RequestOf(detail).ShouldNotBeNull();
        request.Script.ShouldBe("Write-Output 'a'\nRemove-Item -Recurse bin\n");
        request.CacheKey().ShouldBe(reviewer.Calls[0].CacheKey());
        ScriptReviewWords.ParseCard(detail).ShouldNotBeNull().Script.ShouldBe(request.Script);
    }

    [Fact]
    public async Task ARefusedFilesCardIsTitledWithTheFilesName()
    {
        Script("wipe.ps1", "Remove-Item -Recurse bin\n");
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var gate = new ScriptGate(state, new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Refuse(r, 1, "no evidence") });

        await gate.ForJobAsync("pwsh -File tmp/wipe.ps1", _root, "helper", "a1b2", Ct);

        state.Cards(openOnly: true).ShouldHaveSingleItem().Title.ShouldContain("helper's script wipe.ps1 in ");
    }

    [Fact]
    public async Task ASessionsEndClosesItsScriptCards()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var gate = new ScriptGate(state, new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Refuse(r, 1, "no evidence") });
        await gate.ForJobAsync("bad", _root, "helper", "a1b2", Ct);

        state.CloseCardsAbout(Verbs.SessionTarget("a1b2"), "the session is seen ended", CardKinds.ScriptRefused, CardKinds.ScriptUnreviewed);

        state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task AReviewedCheckRunnerRunsAPassedCheckAndNeverStartsARefusedOne()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var inner = new FakeChecks { Next = new CheckRun(0, "all green") };
        var reviewer = new FakeScriptReviewer { Decide = r => r.Script.Contains("rm -rf", StringComparison.Ordinal) ? FakeScriptReviewer.Refuse(r, 1, "rm -rf has no evidence") : FakeScriptReviewer.Run(r) };
        var runner = new ReviewedCheckRunner(inner, new ScriptGate(state, reviewer));

        (await runner.RunAsync("dotnet test", _root, Ct, "PIL1", "leg")).Passed.ShouldBeTrue();
        var refused = await runner.RunAsync("rm -rf bin", _root, Ct, "PIL1", "leg");

        refused.Passed.ShouldBeFalse();
        refused.Tail.ShouldContain("refused by the script review: line 1 (rm -rf bin): rm -rf has no evidence");
        refused.Review.ShouldNotBeNull().Verdict.ShouldBe("refuse");
        inner.Runs.Select(r => r.Command).ShouldBe(["dotnet test"]);
        reviewer.Calls.Select(c => c.HandedBy).ShouldAllBe(h => h.Contains("PIL1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ACheckThatCannotBeReviewedFailsAndRingsTheFlightWithTheUnreviewedCard()
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var inner = new FakeChecks();
        var runner = new ReviewedCheckRunner(inner, new ScriptGate(state, new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Unreviewed(r, "claude is not installed") }));

        var run = await runner.RunAsync("dotnet test", _root, Ct, "PIL1", "leg");

        run.Passed.ShouldBeFalse();
        run.Review.ShouldNotBeNull().Verdict.ShouldBe("unreviewed");
        inner.Runs.ShouldBeEmpty();
        var card = state.Cards(openOnly: true).ShouldHaveSingleItem();
        (card.Bin, card.Kind, card.Subject).ShouldBe((CardBin.Ring, CardKinds.ScriptUnreviewed, "flight/PIL1/leg"));
        card.Detail.ShouldNotBeNull().ShouldContain("Not reviewed: claude is not installed");
    }

    [Fact]
    public void ARefusedChecksFailureNamesTheRefusedLineAsTheLegFailedCause()
    {
        var tail = $"{ScriptGate.RefusedWords}line 2 (rm -rf bin): rm -rf has no evidence. Fix the script, or add an '# evidence:' comment naming the thing and how it was shown safe (or a guard that exits first), and run it again.";

        var reading = LegFailure.Read($"check `dotnet test` failed (-1):\n{tail}", "all steps done");

        reading.CheckFailed.ShouldBeTrue();
        reading.Cause.ShouldBe("its check was refused by the script review: line 2 (rm -rf bin): rm -rf has no evidence");
    }
}

/// <summary>A refused leg check fails the finish, is not retried, and its leg-failed ring names the refused line (#224).</summary>
public sealed class ScriptReviewGateLegTests : LegCommanderTestsBase
{
    [Fact]
    public async Task ARefusedLegCheckFailsTheFinishIsNotRetriedAndTheLegFailedRingNamesTheLine()
    {
        var flight = await FlightWithTwoLegs();
        await Leg(Verbs.StartLeg, "flight/TIA1/parser");
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        var reviewer = new FakeScriptReviewer { Decide = r => FakeScriptReviewer.Refuse(r, 1, "dotnet test has no evidence") };
        var reviewed = new LegCommander(_state, _workers, new ReviewedCheckRunner(_checks, new ScriptGate(_state, reviewer)), _github, _git, new Planes(_git), _flights,
            new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), TimeProvider.System);
        Task<CommandResult> Finish(string who, params string[] args) =>
            reviewed.RunAsync(new CommandRequest { Verb = Verbs.FinishLeg, Target = "flight/TIA1/parser", Args = args, Who = who }, Ct);

        var refused = await Finish("tests", "done", "parser in");

        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldNotBeNull().ShouldContain("refused by the script review: line 1");
        _checks.Runs.ShouldBeEmpty();
        reviewer.Calls.Count.ShouldBeGreaterThan(0);

        (await Finish("du1-tia1-parser", "failed", "stopped")).Ok.ShouldBeTrue();
        var ring = _state.Cards(openOnly: true).Single(c => c.Kind == "leg-failed");
        ring.Title.ShouldContain("its check was refused by the script review: line 1");
        _checks.Runs.ShouldBeEmpty();
    }
}
