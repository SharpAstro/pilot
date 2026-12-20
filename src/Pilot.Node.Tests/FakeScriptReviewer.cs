using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>
/// The script reviewer of every test node (#224): it says run for every script and starts no claude, so no existing test trips the process-start
/// guard (#933). A test of the review gives it a <see cref="Decide"/>, or a <see cref="Unreviewed"/> answer.
/// </summary>
internal sealed class FakeScriptReviewer : IScriptReviewer
{
    private readonly Lock _gate = new();

    /// <summary>What it answers; null passes every script.</summary>
    public Func<ScriptReviewRequest, ScriptReviewResult>? Decide { get; set; }

    /// <summary>Every request it was asked, in order.</summary>
    public List<ScriptReviewRequest> Calls { get; } = [];

    public Task<ScriptReviewResult> ReviewAsync(ScriptReviewRequest request, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            Calls.Add(request);
        }
        return Task.FromResult(Decide is { } decide ? decide(request) : Run(request));
    }

    private static string HashOf(ScriptReviewRequest request) => ScriptReviewCache.HashOf(request.Shell, request.Cwd, request.Script);

    public static ScriptReviewResult Run(ScriptReviewRequest request) =>
        new(ScriptVerdict.Run, null, null, null, [], 0, "fake", ReviewSource.Model, HashOf(request), DateTimeOffset.UnixEpoch);

    public static ScriptReviewResult Refuse(ScriptReviewRequest request, int line, string reason) =>
        new(ScriptVerdict.Refuse, line, request.Script.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')[line - 1].Trim(), reason, [], 0, "fake", ReviewSource.Model, HashOf(request), DateTimeOffset.UnixEpoch);

    public static ScriptReviewResult Unreviewed(ScriptReviewRequest request, string why) =>
        new(ScriptVerdict.Unreviewed, null, null, why, [], 0, "fake", ReviewSource.Model, HashOf(request), DateTimeOffset.UnixEpoch);
}
