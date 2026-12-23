using System.Text.Json;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The review's second try and its line in node.log (pilot #2092), on a clock the test moves and calls the test ends.</summary>
public sealed class ScriptReviewTriesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Secret = "SECRET-TOKEN-ab12";

    private static readonly ScriptReviewRequest Plain = new($"echo {Secret}\nls", "pwsh", @"C:\work\pil2092", "de1-pil2092");

    private static readonly TimeSpan Second = ClaudeScriptReviewer.SecondTryAfter;

    private sealed class Syntax(bool ok = true) : IShellSyntax
    {
        public Task<SyntaxResult> CheckAsync(string script, string shell, CancellationToken cancellationToken) =>
            Task.FromResult(ok ? new SyntaxResult(true, 0, null) : new SyntaxResult(false, 2, $"unexpected {Secret}"));
    }

    private sealed record Call(TimeSpan Timeout, CancellationToken Token, TaskCompletionSource<ClaudeRun> Answer)
    {
        public void Says(string answer, int exit = 0, string error = "") => Answer.SetResult(
            new ClaudeRun(exit, JsonSerializer.Serialize(new { result = answer, usage = new { input_tokens = 100, output_tokens = 20 } }), error));

        public void Runs() => Says("{\"verdict\":\"run\",\"line\":0,\"reason\":\"\"}");

        public void Refuses(string reason) => Says($"{{\"verdict\":\"refuse\",\"line\":2,\"reason\":\"{reason}\"}}");

        public void GivesUp() => Answer.SetException(new TimeoutException("claude -p took too long"));
    }

    private sealed class Model : IScriptModel
    {
        private readonly TaskCompletionSource<Call>[] _made = [NewMade(), NewMade(), NewMade()];
        private int _count;

        public int Count => Volatile.Read(ref _count);

        public Task<Call> CallAsync(int number) => _made[number - 1].Task.WaitAsync(Ct);

        public Task<ClaudeRun> RunAsync(IReadOnlyList<string> args, string prompt, string cwd, TimeSpan timeout, CancellationToken cancellationToken)
        {
            var call = new Call(timeout, cancellationToken, new TaskCompletionSource<ClaudeRun>(TaskCreationOptions.RunContinuationsAsynchronously));
            cancellationToken.Register(() => call.Answer.TrySetCanceled(cancellationToken));
            _made[Interlocked.Increment(ref _count) - 1].SetResult(call);
            return call.Answer.Task;
        }

        private static TaskCompletionSource<Call> NewMade() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly PaceTime _time = new(new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero));
    private readonly Model _model = new();
    private readonly List<string> _log = [];
    private readonly SpendLedger _ledger;
    private readonly ScriptReviewCache _cache = new(null);
    private readonly ClaudeScriptReviewer _reviewer;

    public ScriptReviewTriesTests()
    {
        _ledger = new SpendLedger(null, _time);
        _reviewer = Reviewer(new Syntax(), _log.Add);
    }

    private ClaudeScriptReviewer Reviewer(Syntax syntax, Action<string> log) =>
        new(syntax, _model, _cache, _time, Path.Combine(Path.GetTempPath(), "never-created-tries-review")) { Log = log, Ledger = _ledger };

    private int Booked => _ledger.Since(DateTimeOffset.MinValue).Count;

    [Fact]
    public async Task AQuickAnswerMakesOneCallAndLogsItsLine()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        first.Timeout.ShouldBe(ClaudeScriptReviewer.Budget);
        _time.Advance(TimeSpan.FromSeconds(6));
        first.Runs();

        (await review).Verdict.ShouldBe(ScriptVerdict.Run);
        _model.Count.ShouldBe(1);
        _time.Waiting.ShouldBe(0);
        Booked.ShouldBe(1);
        var line = _log.ShouldHaveSingleItem();
        line.ShouldStartWith("script-review: run by model in 6.0 s: 2 lines, ");
        line.ShouldContain($"{Plain.Script.Length} characters, prompt ");
        line.ShouldContain($"20 output tokens, for de1-pil2092 in {Plain.Cwd}, hash {ScriptReviewCache.HashOf(Plain.Shell, Plain.Cwd, Plain.Script)[..8]}; tries: 1st answered in 6.0 s");
        line.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task SilenceToTheSecondTryStartsItOnceAndItsAnswerCancelsTheFirst()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        _time.Advance(Second - TimeSpan.FromSeconds(1));
        _model.Count.ShouldBe(1);
        _time.Advance(TimeSpan.FromSeconds(1));
        var second = await _model.CallAsync(2);
        second.Timeout.ShouldBe(ClaudeScriptReviewer.Budget - Second);
        _time.Advance(TimeSpan.FromSeconds(6));
        second.Runs();

        (await review).Verdict.ShouldBe(ScriptVerdict.Run);
        first.Token.IsCancellationRequested.ShouldBeTrue();
        _model.Count.ShouldBe(2);
        Booked.ShouldBe(1);
        _log.ShouldHaveSingleItem().ShouldContain("tries: 1st stopped at 41.0 s, 2nd answered in 6.0 s");
    }

    [Fact]
    public async Task TheFirstStillWinsAfterTheSecondBegan()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        _time.Advance(Second);
        var second = await _model.CallAsync(2);
        first.Refuses($"leaks {Secret}");

        var result = await review;
        result.Verdict.ShouldBe(ScriptVerdict.Refuse);
        result.Line.ShouldBe(2);
        second.Token.IsCancellationRequested.ShouldBeTrue();
        var line = _log.ShouldHaveSingleItem();
        line.ShouldStartWith("script-review: refuse line 2 by model in 35.0 s");
        line.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task ATryThatFailsWaitsForTheOtherAndBothAnswersAreBooked()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        _time.Advance(Second);
        var second = await _model.CallAsync(2);
        first.Says("I think it is fine");
        second.Runs();

        (await review).Verdict.ShouldBe(ScriptVerdict.Run);
        Booked.ShouldBe(2);
        _log.ShouldHaveSingleItem().ShouldContain("40 output tokens");
    }

    [Fact]
    public async Task BothGivingUpIsUnreviewedNamingBothAndIsNotKept()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        _time.Advance(Second);
        var second = await _model.CallAsync(2);
        _time.Advance(TimeSpan.FromSeconds(44));
        first.GivesUp();
        second.GivesUp();

        var result = await review;
        result.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        result.Reason.ShouldBe("the review could not be made: neither of two tries gave a verdict (the first gave up after 79 s, the second after 44 s)");
        _model.Count.ShouldBe(2);
        _cache.Count.ShouldBe(0);
        _log.ShouldHaveSingleItem().ShouldEndWith($"tries: 1st gave up after 79.0 s, 2nd gave up after 44.0 s; why: {result.Reason}");
    }

    [Fact]
    public async Task AnUnreadableAnswerGetsASecondCallAtOnce()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        _time.Advance(TimeSpan.FromSeconds(6));
        first.Says("I think it is fine");

        var second = await _model.CallAsync(2);
        second.Timeout.ShouldBe(ClaudeScriptReviewer.Budget - TimeSpan.FromSeconds(6));
        second.Refuses("deletes it");

        (await review).Verdict.ShouldBe(ScriptVerdict.Refuse);
        _model.Count.ShouldBe(2);
        Booked.ShouldBe(2);
    }

    [Fact]
    public async Task TwoUnreadableAnswersAreUnreviewedWithBothOnTheCardAndOnlyTheirKindsInTheLog()
    {
        var one = $"{{\"echo\": {Secret}}}";
        var two = $"{{\"verdict\":\"maybe\",\"reason\":\"{Secret}{new string('x', 400)}\"}}";
        var review = _reviewer.ReviewAsync(Plain, Ct);
        (await _model.CallAsync(1)).Says(one);
        (await _model.CallAsync(2)).Says(two);

        var result = await review;
        result.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        var reason = result.Reason.ShouldNotBeNull();
        reason.ShouldStartWith("the review could not be made: neither of two tries gave a verdict (the first failed after 0 s: the review's answer could not be read: not JSON (");
        reason.ShouldContain($"claude's answer began: {one}, the second failed after 0 s: the review's answer could not be read: no verdict; claude's answer began: {two[..300]} …)");
        _model.Count.ShouldBe(2);
        _cache.Count.ShouldBe(0);
        var line = _log.ShouldHaveSingleItem();
        line.ShouldEndWith("; why: the review could not be made: neither of two tries gave a verdict (the first failed after 0 s: not JSON, the second failed after 0 s: no verdict)");
        line.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task AFirstThatTurnsUnreadableAfterTheSecondBeganMakesNoThirdCall()
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        _time.Advance(Second);
        var second = await _model.CallAsync(2);
        first.Says("I think it is fine");
        second.Says("so do I");

        (await review).Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        _model.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData(false, "claude exited 1: no login run claude")]
    [InlineData(true, "the review could not be made: claude is not on PATH here")]
    public async Task AnEarlyFailureIsUnreviewedAtOnceWithNoSecondCall(bool missing, string why)
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        var first = await _model.CallAsync(1);
        if (missing)
        {
            first.Answer.SetException(new FileNotFoundException("claude is not on PATH here"));
        }
        else
        {
            first.Says("x", 1, "no login\nrun claude");
        }

        var result = await review;
        result.Verdict.ShouldBe(ScriptVerdict.Unreviewed);
        result.Reason.ShouldBe(why);
        _time.Advance(ClaudeScriptReviewer.Budget);
        _model.Count.ShouldBe(1);
    }

    // claude's own words can quote the script, so they are for the card and never for node.log.
    [Theory]
    [InlineData("""{"is_error":true,"result":"cannot review: echo SECRET-TOKEN-ab12"}""", 0, "", "claude failed")]
    [InlineData("I cannot review echo SECRET-TOKEN-ab12", 0, "", "claude did not answer in JSON")]
    [InlineData("", 1, "bad line: echo SECRET-TOKEN-ab12", "claude exited 1")]
    [InlineData("""{"result":"ok"}""", 2, "bad line: echo SECRET-TOKEN-ab12", "claude exited 2")]
    public async Task AFailureThatQuotesTheScriptReachesTheCardAndNotTheLog(string output, int exit, string error, string logged)
    {
        var review = _reviewer.ReviewAsync(Plain, Ct);
        (await _model.CallAsync(1)).Answer.SetResult(new ClaudeRun(exit, output, error));

        (await review).Reason.ShouldNotBeNull().ShouldContain(Secret);
        var line = _log.ShouldHaveSingleItem();
        line.ShouldEndWith($"; why: {logged}");
        line.ShouldNotContain(Secret);
    }

    [Fact]
    public async Task ACancelledCallerCancelsBothCalls()
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var review = _reviewer.ReviewAsync(Plain, caller.Token);
        var first = await _model.CallAsync(1);
        _time.Advance(Second);
        var second = await _model.CallAsync(2);
        await caller.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => review);
        first.Token.IsCancellationRequested.ShouldBeTrue();
        second.Token.IsCancellationRequested.ShouldBeTrue();
        _log.ShouldBeEmpty();
    }

    [Fact]
    public async Task AKeptVerdictLogsNothingAndAParserRefusalLogsItsLineOnly()
    {
        var parsed = await Reviewer(new Syntax(ok: false), _log.Add).ReviewAsync(Plain, Ct);
        var line = _log.ShouldHaveSingleItem();
        line.ShouldStartWith("script-review: refuse line 2 by parser in 0.0 s");
        line.ShouldEndWith("tries: none");
        line.ShouldNotContain(Secret);
        parsed.Reason.ShouldNotBeNull().ShouldContain(Secret);

        _cache.Overrule(parsed.Hash, "the person", _time.GetUtcNow());
        await _reviewer.ReviewAsync(Plain, Ct);

        _log.Count.ShouldBe(1);
        _model.Count.ShouldBe(0);
    }

    [Fact]
    public async Task ALogThatFailsDoesNotChangeTheVerdict()
    {
        var review = Reviewer(new Syntax(), _ => throw new IOException("disk full")).ReviewAsync(Plain, Ct);
        (await _model.CallAsync(1)).Runs();

        (await review).Verdict.ShouldBe(ScriptVerdict.Run);
    }
}
