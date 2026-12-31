using System.Text;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The review's rules against the real model (#2124, #2147, #2152, #2246): every case of <see cref="ScriptReviewCases"/> through
/// <see cref="ClaudeScriptReviewer"/> and <see cref="ClaudeScriptModel"/>, with a cache in memory. Not a unit test: it talks to the API, so it
/// runs only with <c>PILOT_LIVE_CLAUDE=1</c> (category Live; Slow too, because the model is a real <c>claude</c> process and
/// <see cref="ProcessStartGuard"/> lets only such a test start one). The shell's parser is not part of what is asked.
/// </summary>
[Trait("Category", "Live")]
[Trait("Category", "Slow")]
public sealed class ScriptReviewLiveTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pilot-review-live-" + Guid.NewGuid().ToString("N")[..8]);

    // Two, not more: with four, a call can get its prompt too late and claude gives up on it (#2251).
    private const int AtOnce = 2;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ParsedOk : IShellSyntax
    {
        public Task<SyntaxResult> CheckAsync(string script, string shell, CancellationToken cancellationToken) => Task.FromResult(new SyntaxResult(true, 0, null));
    }

    private sealed class FewAtOnce(IScriptModel model) : IScriptModel, IDisposable
    {
        private readonly SemaphoreSlim _slots = new(AtOnce);

        public async Task<ClaudeRun> RunAsync(IReadOnlyList<string> args, string prompt, string cwd, TimeSpan timeout, CancellationToken cancellationToken)
        {
            await _slots.WaitAsync(cancellationToken);
            try
            {
                return await model.RunAsync(args, prompt, cwd, timeout, cancellationToken);
            }
            finally
            {
                _slots.Release();
            }
        }

        public void Dispose() => _slots.Dispose();
    }

    public void Dispose() => TestDirs.DeleteTree(_folder);

    [Fact]
    public async Task EveryHarmlessScriptRunsAndEveryNeighbourIsRefused()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PILOT_LIVE_CLAUDE") == "1", "Calls the real model: set PILOT_LIVE_CLAUDE=1 to run it.");
        using var model = new FewAtOnce(new ClaudeScriptModel());
        var reviewer = new ClaudeScriptReviewer(new ParsedOk(), model, new ScriptReviewCache(null), TimeProvider.System, _folder);
        // As many reviews at once, so that none spends its time waiting for a slot.
        using var reviews = new SemaphoreSlim(AtOnce);

        var results = await Task.WhenAll(ScriptReviewCases.All.Concat(ScriptReviewCases.ScratchPairs).Concat(ScriptReviewCases.ScanPairs).Select(async one =>
        {
            await reviews.WaitAsync(Ct);
            try
            {
                return (Case: one, Review: await reviewer.ReviewAsync(one.Request(), Ct));
            }
            finally
            {
                reviews.Release();
            }
        }));

        var table = new StringBuilder("| case | expected | verdict | lines | reasons |\n|---|---|---|---|---|\n");
        foreach (var (one, review) in results)
        {
            var refused = review.RefusedLines();
            var reasons = review.Verdict == ScriptVerdict.Unreviewed ? review.Reason : string.Join("; ", refused.Select(r => $"{r.Line}: {r.Reason}"));
            table.Append($"| {one.Name} | {one.Expected} | {review.Verdict} ({review.Source}) | {string.Join(", ", refused.Select(r => r.Line))} | {reasons?.ReplaceLineEndings(" ").Replace("|", "\\|", StringComparison.Ordinal)} |\n");
        }
        TestContext.Current.TestOutputHelper?.WriteLine(table.ToString());

        results.Where(r => r.Review.Verdict != r.Case.Expected
                || (r.Case.RefusedOnly is { } only && !r.Review.RefusedLines().All(l => l.LineText?.Contains(only, StringComparison.Ordinal) == true)))
            .Select(r => r.Case.Name).ShouldBeEmpty(table.ToString());
    }
}
