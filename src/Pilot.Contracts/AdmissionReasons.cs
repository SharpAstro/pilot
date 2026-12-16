using System.Text.RegularExpressions;

namespace Pilot.Contracts;

/// <summary>
/// The sentence shapes of the reasons admission gives for a wait (<c>waiting for the repo pilot: PIL1856 on SE1 holds it (a leg is
/// flying)</c>), in one place (#1891). <c>Admission.cs</c> builds its reasons from the <c>Build</c> methods here and
/// <see cref="Short"/> reads them back with a pattern per shape, so a change to one without the other is caught by the round-trip
/// test (<c>FlightPlaceTests</c>). The stored reason is never changed: the short form is for display only.
/// </summary>
public static partial class AdmissionReasons
{
    /// <summary>One flight per repo, and <paramref name="first"/> goes first among holders: <c>waiting for the repo pilot: PIL1 goes first (a leg is flying); one flight per repo</c>.</summary>
    public static string BuildRepoFirst(string repo, string first, string because) => $"waiting for the repo {repo}: {first} goes first ({because}); one flight per repo";

    /// <summary>A holder in a cycle of waits, with the flight that goes first to break it.</summary>
    public static string BuildRepoCycle(string repo, string holder, string breaker) => $"waiting for the repo {repo}: {holder} holds it, and {breaker} goes first to break a cycle";

    /// <summary>A holder whose reason is not told (a cycle nobody breaks here).</summary>
    public static string BuildRepoHolds(string repo, string holder) => $"waiting for the repo {repo}: {holder} holds it";

    /// <summary>A holder and why it holds: <c>waiting for the repo pilot: PIL1856 on SE1 holds it (a leg is flying)</c>.</summary>
    public static string BuildRepoHolds(string repo, string holder, string because) => $"waiting for the repo {repo}: {holder} holds it ({because})";

    /// <summary>Nobody holds the repo and <paramref name="first"/> goes first; the count of flights that wait for it and the review-only note are optional.</summary>
    public static string BuildTurn(string repo, string first, int dependents, bool reviewNext) =>
        $"waiting for its turn on {repo}: {first} goes first"
        + (dependents > 0 ? $" ({dependents} {(dependents == 1 ? "flight waits" : "flights wait")} for it)" : "")
        + (reviewNext ? " (only its review is left)" : "");

    /// <summary>The memory floor: <c>waiting for memory: 0.4 GB available, 1.0 GB needed to start a session</c>.</summary>
    public static string BuildMemory(double freeGb, double neededGb) => $"waiting for memory: {freeGb:0.0} GB available, {neededGb:0.0} GB needed to start a session";

    /// <summary>The review limit: <c>waiting for a review slot: 2 of 2 reviews and fixers running: a, b</c>.</summary>
    public static string BuildReviewSlot(int running, int limit, string who) => $"waiting for a review slot: {running} of {limit} reviews and fixers running: {who}";

    /// <summary>The Opus cap: <c>waiting for an Opus slot: 3 of 3 flying: a, b, c</c>.</summary>
    public static string BuildOpus(int count, int cap, string who) => $"waiting for an Opus slot: {count} of {cap} flying: {who}";

    [GeneratedRegex(@"^waiting for the repo .+?: (?<who>.+?) goes first \(.*\); one flight per repo$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoFirstShape();

    [GeneratedRegex(@"^waiting for the repo .+?: (?<who>.+?) holds it(?:, and .+? goes first to break a cycle| \(.*\))?$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoHoldsShape();

    [GeneratedRegex(@"^waiting for its turn on .+?: (?<who>.+?) goes first(?: \(\d+ flights? waits? for it\))?(?: \(only its review is left\))?$", RegexOptions.CultureInvariant)]
    private static partial Regex TurnShape();

    [GeneratedRegex(@"^waiting for memory: (?<free>[^ ]+) GB available, (?<need>[^ ]+) GB needed to start a session$", RegexOptions.CultureInvariant)]
    private static partial Regex MemoryShape();

    [GeneratedRegex(@"^waiting for a review slot: (?<n>\d+) of (?<cap>\d+) reviews and fixers running(?:: .*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex ReviewSlotShape();

    [GeneratedRegex(@"^waiting for an Opus slot: (?<n>\d+) of (?<cap>\d+) flying(?:: .*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex OpusShape();

    /// <summary>
    /// A reason as a header says it, without the list of sessions and with no brackets: <c>waiting for the repo pilot: PIL1856 on SE1 holds it
    /// (a leg is flying)</c> becomes <c>waiting for PIL1856 on SE1</c>; the Opus, review slot, memory and its-turn reasons say the thing and the count.
    /// Any other text (an older node's, the start gate's) keeps every word with its brackets turned into commas (<see cref="Unbracket"/>).
    /// </summary>
    public static string Short(string why)
    {
        if (RepoFirstShape().Match(why) is { Success: true } first)
        {
            return $"waiting for {first.Groups["who"].Value}";
        }
        if (RepoHoldsShape().Match(why) is { Success: true } holds)
        {
            return $"waiting for {holds.Groups["who"].Value}";
        }
        if (TurnShape().Match(why) is { Success: true } turn)
        {
            return $"waiting for its turn behind {turn.Groups["who"].Value}";
        }
        if (MemoryShape().Match(why) is { Success: true } memory)
        {
            return $"waiting for memory, {memory.Groups["free"].Value} of {memory.Groups["need"].Value} GB";
        }
        if (ReviewSlotShape().Match(why) is { Success: true } review)
        {
            return $"waiting for a review slot, {review.Groups["n"].Value} of {review.Groups["cap"].Value} in use";
        }
        if (OpusShape().Match(why) is { Success: true } opus)
        {
            return $"waiting for an Opus slot, {opus.Groups["n"].Value} of {opus.Groups["cap"].Value} in use";
        }
        return Unbracket(why);
    }

    /// <summary>
    /// Turns round and square brackets into commas, so a line that sits in brackets never nests them: <c>a (b)</c> becomes <c>a, b</c>,
    /// <c>a (b) c</c> becomes <c>a, b, c</c>. No word is dropped.
    /// </summary>
    public static string Unbracket(string text)
    {
        if (text.AsSpan().IndexOfAny("()[]") < 0)
        {
            return text;
        }
        var open = Regex.Replace(text, @"\s*[(\[]\s*", ", ", RegexOptions.CultureInvariant);
        var closed = Regex.Replace(open, @"\s*[)\]](?:\s*(?=\w)|\s+(?=[^\s)\],.;:]))", ", ", RegexOptions.CultureInvariant);
        closed = Regex.Replace(closed, @"\s*[)\]]\s*", "", RegexOptions.CultureInvariant);
        closed = Regex.Replace(closed, @",(\s*,)+", ",", RegexOptions.CultureInvariant);
        return closed.TrimStart(',', ' ');
    }
}
