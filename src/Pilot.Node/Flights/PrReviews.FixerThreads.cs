using System.Text;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class PrReviews
{
    /// <summary>When each fixer job's review threads were last read for a relay, so a fixer is read at most once per <see cref="ThreadReadEvery"/>.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _threadRead = new(StringComparer.Ordinal);

    /// <summary>Fixer jobs already told once that some of their review's findings matched no thread, so the relay says it once, not at every read.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _threadUnmatchedTold = new(StringComparer.Ordinal);

    /// <summary>The keys of the replies and resolutions among <paramref name="threads"/>: what a brief or a relay tells a fixer.</summary>
    internal static IEnumerable<string> ThreadKeys(IEnumerable<FindingThread> threads) =>
        threads.Where(t => t.HasNews).SelectMany(t => t.Replies.Select(r => r.Key).Concat(t.ResolvedKey is { } k ? [k] : []));

    /// <summary>
    /// A reply or a resolution that lands on a finding's review thread while the PR's fixer works and has not pushed is said to it, once (pilot #1970,
    /// tianwen#2829). Read at most once per <see cref="ThreadReadEvery"/>, only for a review with an inline finding and a listed, running fixer session.
    /// What was said is recorded on the row (<see cref="PrReviewRow.FixThreadsSaid"/>), so no sweep or restart says it again; a refused delivery says
    /// one line and records nothing. True when the relay resumed an idle fixer, so the look ends there.
    /// </summary>
    private async Task<bool> RelayThreadsAsync(PrRef pr, PrReviewRow review, CancellationToken cancellationToken)
    {
        if (review.FixerJob is not { } job || ResumeFixer is not { } resume || !review.Findings.Any(f => f.Inline)
            || state.Sessions().FirstOrDefault(s => string.Equals(s.Id, job, StringComparison.Ordinal)) is not { } live
            || live.State is SessionState.Ended or SessionState.Failed)
        {
            return false;
        }
        var now = time.GetUtcNow();
        if (_threadRead.TryGetValue(job, out var last) && now - last < ThreadReadEvery)
        {
            return false;
        }
        _threadRead[job] = now;
        IReadOnlyList<FindingThread> threads;
        try
        {
            threads = ReviewThreads.Match(review, await github.ReviewThreadsAsync(TrackedClone(pr) ?? review.ClonePath, pr.Number, cancellationToken));
        }
        catch (FlightException)
        {
            return false;
        }
        if (threads.Count < review.Findings.Count(f => f.Inline) && _threadUnmatchedTold.TryAdd(job, 0))
        {
            await Error.WriteLineAsync($"pr reviews: {threads.Count} of {review.Findings.Count(f => f.Inline)} inline findings of {pr} matched a review thread, so replies on the rest are not relayed to its fixer");
        }
        var said = (Of(pr) ?? review).FixThreadsSaid ?? [];
        var fresh = new List<string>();
        var text = new StringBuilder();
        foreach (var thread in threads.Where(t => t.HasNews))
        {
            var replies = thread.Replies.Where(r => !said.Contains(r.Key)).ToArray();
            var resolved = thread.ResolvedKey is { } rk && !said.Contains(rk);
            if (replies.Length == 0 && !resolved)
            {
                continue;
            }
            fresh.AddRange(replies.Select(r => r.Key));
            if (resolved && thread.ResolvedKey is { } resolvedKey)
            {
                fresh.Add(resolvedKey);
            }
            text.AppendLine($"- {thread.Finding.Path}:{thread.Finding.Line} {thread.Finding.Body}");
            foreach (var reply in replies)
            {
                text.AppendLine($"  - reply by {(reply.Author.Length > 0 ? reply.Author : "someone")}: {reply.Body.Trim().ReplaceLineEndings(" ")}");
            }
            text.AppendLine(thread.Resolved
                ? $"  - this thread is resolved{(thread.ResolvedBy is { Length: > 0 } by ? $" by {by}" : "")}"
                : "  - this thread is still open");
        }
        if (fresh.Count == 0)
        {
            return false;
        }
        var message = "New on your review's threads since you started:\n" + text
            + "Follow the reply. If it declines the change, do not make it, take out any commit already made for it before you push, "
            + "and end that point in your PR comment as not work, with the reply as the reason.";
        string? refused;
        try
        {
            refused = await resume(job, message, cancellationToken);
        }
        catch (FlightException ex)
        {
            refused = ex.Message;
        }
        if (refused is not null)
        {
            await Error.WriteLineAsync($"pr reviews: {pr}'s fixer could not be told of its review threads' replies: {refused}");
            return false;
        }
        if (Of(pr) is { } latest)
        {
            state.PutPrReview(latest with { FixThreadsSaid = [.. (latest.FixThreadsSaid ?? []).Union(fresh)] });
        }
        return live.State == SessionState.Idle;
    }
}
