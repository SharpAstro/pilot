using Shouldly;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Tests;

/// <summary>
/// The opt-in real <see cref="GhCli"/> of <see cref="FakeGitHub"/> (#1464): a gh whose GraphQL calls all answer the rate limit while REST answers
/// from the fake's own PRs, in the shape of the recordings under Fixtures/gh. A merge over REST flips the fake's PR to merged.
/// </summary>
internal sealed partial class FakeGitHub
{
    private const string GraphQlLimit = "GraphQL: API rate limit already exceeded for user ID 1.";

    /// <summary>Every gh call the opted-in <see cref="Gh"/> made, in order.</summary>
    public ConcurrentQueue<IReadOnlyList<string>> GhCalls { get; } = [];

    /// <summary>The issues the REST route closed, with the comment each was closed with.</summary>
    public ConcurrentQueue<(int Number, string Comment)> ClosedOverRest { get; } = [];

    /// <summary>Whether the repo's base has a merge_queue rule, as <c>rules/branches</c> says it over REST.</summary>
    public bool RestQueueRule { get; set; }

    /// <summary>Hands the merge path's calls to a real <see cref="GhCli"/> whose GraphQL (and <c>pr</c> and <c>issue</c>) calls answer the rate limit.</summary>
    public void RefuseGraphQl() => Gh = new GhCli
    {
        Runner = (args, _, _) =>
        {
            GhCalls.Enqueue(args);
            return Task.FromResult(RestAnswer(args));
        },
        Delay = (_, _) => Task.CompletedTask,
    };

    private (int Exit, string Output, string Error) RestAnswer(IReadOnlyList<string> args)
    {
        if (GhBudget.IsProbe(args))
        {
            return RefusedProbe.Answer();
        }
        if (args is ["pr", ..] or ["issue", ..] or ["api", "graphql", ..])
        {
            return (1, "", GraphQlLimit);
        }
        if (args is ["api", "rate_limit", ..])
        {
            return RefusedProbe.CoreAnswer();
        }
        if (args is ["api", "-X", "PUT", var merge, ..] && merge.EndsWith("/merge", StringComparison.Ordinal))
        {
            var sha = args.Where(a => a.StartsWith("sha=", StringComparison.Ordinal)).Select(a => a[4..]).FirstOrDefault() ?? "";
            var method = args.Where(a => a.StartsWith("merge_method=", StringComparison.Ordinal)).Select(a => a[13..]).FirstOrDefault() ?? "";
            var number = NumberOf(merge[..^"/merge".Length]);
            Merged.Enqueue((number, sha, method));
            // The merged PR is read back from the recording of a merged one (GhFakeGuardTests: a gh-read record is built through GhAnswers).
            Update(number, pr => GhAnswers.PullRequestByBranch("merged", number: pr.Number, head: pr.Head, url: pr.Url, labels: pr.Labels,
                mergeCommit: "9d3b0f9f0a4c5e5a8d6b4f6c0f0b8e7a4a1c2d3e", mergedAt: DateTimeOffset.UtcNow) with { Base = pr.Base, HeadRef = pr.HeadRef, Title = pr.Title, Author = pr.Author });
            return (0, "{\"sha\":\"9d3b0f9f0a4c5e5a8d6b4f6c0f0b8e7a4a1c2d3e\",\"merged\":true,\"message\":\"Pull Request successfully merged\"}", "");
        }
        if (args is ["api", "-X", "POST", var comments, "-f", var body] && comments.EndsWith("/comments", StringComparison.Ordinal))
        {
            ClosedOverRest.Enqueue((NumberOf(comments.Replace("/comments", "", StringComparison.Ordinal)), body["body=".Length..]));
            return (0, "{}", "");
        }
        if (args is ["api", "-X", "PATCH", var issue, ..])
        {
            Closed(NumberOf(issue));
            return (0, "{}", "");
        }
        if (args is ["api", var path, ..])
        {
            if (path.Contains("/rules/branches/", StringComparison.Ordinal))
            {
                return (0, RestQueueRule ? "[{\"type\":\"merge_queue\",\"parameters\":{\"merge_method\":\"SQUASH\"}}]" : "[]", "");
            }
            if (path.Contains("/pulls?head=", StringComparison.Ordinal))
            {
                var branch = Uri.UnescapeDataString(path[(path.IndexOf(':', StringComparison.Ordinal) + 1)..path.IndexOf('&', StringComparison.Ordinal)]);
                return PullOfBranch(branch) is { } found ? (0, $"[{RestPullJson(found)}]", "") : (0, "[]", "");
            }
            if (path.Contains("/pulls/", StringComparison.Ordinal))
            {
                return PullByNumber(NumberOf(path)) is { } found ? (0, RestPullJson(found), "") : (1, "", "gh: Not Found (HTTP 404)");
            }
            if (path.Contains("/check-runs", StringComparison.Ordinal))
            {
                return (0, RunsRecording(), "");
            }
            if (path.Contains("/status", StringComparison.Ordinal))
            {
                return (0, GhRecordingTests.Recording("rest-commit-status", "green"), "");
            }
            if (path.StartsWith("repos/", StringComparison.Ordinal))
            {
                return (0, "{\"allow_squash_merge\":true,\"allow_rebase_merge\":true,\"allow_merge_commit\":true,\"default_branch\":\"main\"}", "");
            }
        }
        return (1, "", $"unscripted gh call: {string.Join(' ', args)}");
    }

    private static int NumberOf(string endpoint) => int.Parse(endpoint[(endpoint.LastIndexOf('/') + 1)..], System.Globalization.CultureInfo.InvariantCulture);

    private string RunsRecording() => (Summary?.Status ?? Checks) switch
    {
        ChoiceStatus.Failing => GhRecordingTests.Recording("rest-check-runs", "red"),
        ChoiceStatus.Passing => GhRecordingTests.Recording("rest-check-runs", "green"),
        _ => "{\"check_runs\":[{\"id\":1,\"name\":\"build\",\"status\":\"in_progress\",\"conclusion\":null,\"html_url\":\"https://github.com/acme/widget/actions/runs/1/job/1\"}]}",
    };

    private PullRequest? PullOfBranch(string branch) => PrOf.TryGetValue(branch, out var own) ? own : Pr;

    private PullRequest? PullByNumber(int number) =>
        PrOf.Values.Concat(Prs.Values).Concat(Pr is { } shown ? [shown] : []).FirstOrDefault(p => p.Number == number);

    // The PR as REST says it: the recording of an open PR with the fake's own fields written over it.
    private static string RestPullJson(PullRequest pr)
    {
        var json = JsonNode.Parse(GhRecordingTests.Recording("rest-pull-request", "open")).ShouldNotBeNull().AsObject();
        var merged = pr.MergedAt is not null;
        json["number"] = pr.Number;
        json["state"] = pr.State.Equals("OPEN", StringComparison.OrdinalIgnoreCase) ? "open" : "closed";
        json["merged_at"] = merged ? pr.MergedAt.ShouldNotBeNull().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture) : null;
        json["merge_commit_sha"] = merged ? pr.MergeCommit : null;
        json["html_url"] = pr.Url;
        json["title"] = pr.Title;
        json["draft"] = pr.Draft;
        json["mergeable"] = pr.Mergeable == "MERGEABLE" ? true : pr.Mergeable == "CONFLICTING" ? false : null;
        json["mergeable_state"] = pr.Mergeable == "MERGEABLE" ? "clean" : "unknown";
        json["head"].ShouldNotBeNull()["sha"] = pr.Head;
        json["head"].ShouldNotBeNull()["ref"] = pr.HeadRef;
        json["base"].ShouldNotBeNull()["ref"] = pr.Base.Length > 0 ? pr.Base : "main";
        json["user"].ShouldNotBeNull()["login"] = pr.Author;
        json["labels"] = new JsonArray([.. (pr.Labels ?? []).Select(l => (JsonNode?)new JsonObject { ["name"] = l })]);
        return json.ToJsonString();
    }

    private void Update(int number, Func<PullRequest, PullRequest> change)
    {
        if (Pr is { } shown && shown.Number == number)
        {
            Pr = change(shown);
        }
        foreach (var (branch, own) in PrOf.ToArray().Where(p => p.Value.Number == number))
        {
            PrOf[branch] = change(own);
        }
        foreach (var (key, own) in Prs.ToArray().Where(p => p.Value.Number == number))
        {
            Prs[key] = change(own);
        }
    }
}

/// <summary>What the GraphQL budget probe (<see cref="GhBudget.ProbeArgs"/>) answers while GitHub refuses: exit 1 with the enforced bucket's headers on stdout (#1305).</summary>
internal static class RefusedProbe
{
    /// <summary>The probe's own reset, a different time from <see cref="CoreReset"/> as on 2026-12-18, when /rate_limit's graphql figure was another bucket's.</summary>
    public const long Reset = 1_900_000_000;

    /// <summary>/rate_limit's core reset, the REST bucket's.</summary>
    public const long CoreReset = 1_800_000_000;

    public static (int Exit, string Output, string Error) Answer(long reset = Reset) =>
        (1, $"HTTP/2.0 403 Forbidden\nX-Ratelimit-Limit: 5000\nX-Ratelimit-Remaining: 0\nX-Ratelimit-Reset: {reset}\nX-Ratelimit-Resource: graphql\nX-Ratelimit-Used: 5000\n\n{{\"errors\":[{{\"type\":\"RATE_LIMITED\"}}]}}", "GraphQL: API rate limit already exceeded");

    /// <summary>/rate_limit asked for the core reset only: the one bucket it is read for.</summary>
    public static (int, string, string) CoreAnswer(long reset = CoreReset) => (0, $"{reset}\n", "");
}
