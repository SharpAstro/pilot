using System.Collections.Concurrent;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>The review threads of <see cref="FakeGitHub"/> (pilot #1970): a store per PR, and a switch that makes the read refuse.</summary>
internal sealed partial class FakeGitHub
{
    /// <summary>The review threads of each PR, by <c>owner/name#number</c>; a PR with none listed has none.</summary>
    public ConcurrentDictionary<string, ReviewThread[]> Threads { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The review id a test gives a thread's comments to say they belong to the review the node posts.</summary>
    public const long ThisReview = long.MinValue;

    /// <summary>True makes the thread read throw a <see cref="FlightException"/>, as gh failing does.</summary>
    public bool ThreadReadFails { get; set; }

    /// <summary>Calls made to the thread read.</summary>
    public int ThreadReads => _threadReads;

    private int _threadReads;

    public Task<IReadOnlyList<ReviewThread>?> ReviewThreadsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _threadReads);
        if (ThreadReadFails)
        {
            throw new FlightException($"gh could not read the review threads of #{number}: refused");
        }
        var found = Threads.FirstOrDefault(t => t.Key.EndsWith($"#{number}", StringComparison.Ordinal)).Value ?? [];
        // A comment made under ThisReview belongs to the review the node posted last on this PR, whose id the test cannot know before it posts.
        if (ReviewsOnPrs.LastOrDefault(r => r.Number == number) is { Review: { } posted })
        {
            found = [.. found.Select(t => t with { Comments = [.. t.Comments.Select(c => c.ReviewId == ThisReview ? c with { ReviewId = posted.Id } : c)] })];
        }
        return Task.FromResult<IReadOnlyList<ReviewThread>?>(found);
    }
}
