using System.Text.Json;
using System.Text.RegularExpressions;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What GitHub's answer to a merge, an enqueue or an auto-merge arm comes to.</summary>
public enum MergeAnswerKind
{
    /// <summary>The state wanted: it worked, or the PR is already queued, merged or armed.</summary>
    Done,
    /// <summary>"This branch can't be rebased": the rebase method needs the branch's shape changed first.</summary>
    NotRebaseable,
    /// <summary>The branch or its base moved behind the merge ("Base branch was modified").</summary>
    Behind,
    /// <summary>The branch conflicts with its base.</summary>
    Conflicts,
    /// <summary>The PR's head is not the commit the merge named ("Head branch was modified").</summary>
    HeadMoved,
    /// <summary>GitHub 5xx, a timeout, or GitHub's GraphQL internal error ("Something went wrong while executing your query"): worth asking again.</summary>
    Transient,
    /// <summary>GitHub's rate limit (primary or secondary): asked again once it resets, never at once and never a person's refusal.</summary>
    RateLimited,
    /// <summary>"Required status check X is expected": the gate job is created only once the builds end, so it passes by itself and rings only after repeated tries.</summary>
    CheckExpected,
    /// <summary>Anything else; the full message is kept.</summary>
    Refused,
}

/// <summary>One sorted answer: its kind and GitHub's whole message (every line, never cut).</summary>
public sealed record MergeAnswer(MergeAnswerKind Kind, string Message);

/// <summary>A merge GitHub refused: the kind of refusal and GitHub's whole message.</summary>
public sealed class MergeRefusedException(MergeAnswerKind kind, string said, string message) : FlightException(message)
{
    public MergeAnswerKind Kind { get; } = kind;

    /// <summary>GitHub's own text, every line.</summary>
    public string Said { get; } = said;

    /// <summary>The class of GitHub's sorted answer (<see cref="MergeRefusals.Of(MergeAnswerKind)"/>).</summary>
    public override MergeRefusal? Refusal => MergeRefusals.Of(Kind);
}

/// <summary>A merge asked of a PR GitHub has merged already: the state the merge wanted, never a refusal to ring (#799).</summary>
public sealed class AlreadyMergedException(string message) : FlightException(message)
{
    /// <summary>The state wanted, not a refusal: the node lands the flight, so nobody is asked.</summary>
    public override MergeRefusal? Refusal => MergeRefusals.NodeWait;
}

/// <summary>The merge methods a repo allows (<c>allow_squash_merge</c>, <c>allow_rebase_merge</c>, <c>allow_merge_commit</c>).</summary>
public sealed record AllowedMergeMethods(bool Squash, bool Rebase, bool Merge)
{
    public bool Allows(string method) => method.ToLowerInvariant() switch
    {
        "squash" => Squash,
        "rebase" => Rebase,
        "merge" => Merge,
        _ => false,
    };

    /// <summary><c>gh api repos/{owner}/{repo}</c>'s output; null when it is no JSON. A flag GitHub leaves out counts as allowed (the default).</summary>
    public static AllowedMergeMethods? Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            bool Flag(string name) => !doc.RootElement.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.False;
            return new AllowedMergeMethods(Flag("allow_squash_merge"), Flag("allow_rebase_merge"), Flag("allow_merge_commit"));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Which way a base branch merges its PRs, from what GitHub says of its merge queue and its repo.</summary>
public static class MergeMethods
{
    /// <summary>
    /// Whether the base merges by rebase: the merge queue's <c>merge_method</c> says <c>REBASE</c>; with no queue rule, the repo allows
    /// rebase and nothing else (as under <c>required_linear_history</c>, where a PR that cannot be rebased cannot merge). A queue that
    /// squashes, or a repo that also allows squash or a merge commit, is not.
    /// </summary>
    public static bool Rebases(string? queueMethod, AllowedMergeMethods? allowed) =>
        queueMethod is { Length: > 0 } ? queueMethod.Equals("REBASE", StringComparison.OrdinalIgnoreCase)
        : allowed is { Rebase: true, Squash: false, Merge: false };
}

/// <summary>The one table of GitHub's merge texts: the only place that matches them. The first row that matches decides.</summary>
public static class MergeAnswers
{
    private static bool Has(string said, string text) => said.Contains(text, StringComparison.OrdinalIgnoreCase);

    private static readonly Regex Http5xx = new(@"\bHTTP 50[234]\b|\b50[234] (Bad Gateway|Service Unavailable|Gateway Time-?out)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>"already in the queue" (gh, or GraphQL's enqueuePullRequest): the state wanted.</summary>
    public static bool AlreadyQueued(string said) => Has(said, "already in the queue") || Has(said, "already queued");

    /// <summary>Auto-merge is armed already: the state wanted. Narrow, so no other "already" answer passes.</summary>
    public static bool AlreadyArmed(string said) => (Has(said, "auto-merge") || Has(said, "auto merge")) && Has(said, "already enabled");

    private static readonly (MergeAnswerKind Kind, Func<string, bool> Matches)[] Table =
    [
        (MergeAnswerKind.Done, AlreadyQueued),
        (MergeAnswerKind.Done, AlreadyArmed),
        (MergeAnswerKind.Done, said => Has(said, "already merged")),
        (MergeAnswerKind.NotRebaseable, said => Has(said, "can't be rebased") || Has(said, "cannot be rebased") || Has(said, "can not be rebased")),
        (MergeAnswerKind.HeadMoved, said => Has(said, "Head branch was modified") || Has(said, "Head sha didn't match")),
        (MergeAnswerKind.Behind, said => Has(said, "Base branch was modified") || Has(said, "branch is behind")),
        (MergeAnswerKind.Conflicts, said => Has(said, "merge conflict") || Has(said, "has conflicts") || Has(said, "not mergeable")),
        (MergeAnswerKind.CheckExpected, said => Has(said, "Required status check") && Has(said, "is expected")),
        (MergeAnswerKind.RateLimited, GhBudget.IsRefusal),
        (MergeAnswerKind.Transient, said => Http5xx.IsMatch(said) || Has(said, "timed out") || Has(said, "timeout") || Has(said, "time-out") || Has(said, "Something went wrong while executing your query") || GitHubReach.IsUnreachable(said)),
    ];

    // Leaving the queue when not in it (dequeuePullRequest) is the state wanted. Read only for that call: for a merge, an enqueue or
    // an arm, an answer saying "not currently" is no merge.
    private static readonly Func<string, bool> NotInQueue = said => Has(said, "not in the merge queue") || Has(said, "not queued") || Has(said, "not currently");

    /// <summary>The text of an answer: stderr when it has any, else stdout, trimmed, every line kept.</summary>
    public static string Said(string stdout, string stderr) => (stderr.Trim().Length > 0 ? stderr : stdout).Trim();

    /// <summary>
    /// Sorts gh's exit code and streams. Exit 0 with no GraphQL <c>errors</c> is done. <paramref name="leavingQueue"/> is set for a
    /// dequeue only: there "not in the queue" is done too.
    /// </summary>
    public static MergeAnswer Classify(int exit, string stdout, string stderr, bool leavingQueue = false)
    {
        var said = Said(stdout, stderr);
        var failed = exit != 0 || stdout.Contains("\"errors\"", StringComparison.Ordinal);
        if (!failed)
        {
            return new MergeAnswer(MergeAnswerKind.Done, said);
        }
        var all = stderr + "\n" + stdout;
        if (leavingQueue && NotInQueue(all))
        {
            return new MergeAnswer(MergeAnswerKind.Done, said);
        }
        foreach (var (kind, matches) in Table)
        {
            if (matches(all))
            {
                return new MergeAnswer(kind, said);
            }
        }
        return new MergeAnswer(MergeAnswerKind.Refused, said);
    }
}
