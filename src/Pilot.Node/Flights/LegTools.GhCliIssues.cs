using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Sessions;

namespace Pilot.Node.Flights;

public sealed partial class GhCli
{
    public async Task<IssueInfo[]> IssuesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "list", "--state", "open", "--limit", "200", "--json", "number,title,labels,updatedAt"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the issues: {error.Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return [.. doc.RootElement.EnumerateArray()
            .Select(i => new IssueInfo
            {
                Number = i.GetProperty("number").GetInt32(),
                Title = i.GetProperty("title").GetString() ?? "",
                Labels = i.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                    ? [.. labels.EnumerateArray().Select(l => l.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>()]
                    : [],
                UpdatedAt = i.TryGetProperty("updatedAt", out var at) && at.TryGetDateTimeOffset(out var when) ? when : null,
            })
            .OrderByDescending(i => i.UpdatedAt)];
    }

    /// <summary>A search that runs to more pages than this is cut short: 40 pages are 1200 open PRs.</summary>
    private const int MostPages = 40;

    public async Task CloseIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await GhAsync(["issue", "close", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--reason", "completed", "--comment", comment], repoPath, cancellationToken);
        // gh says so, and exits 0, for an issue closed already; anything else that failed is said.
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            // gh issue close is GraphQL; with GraphQL refused the REST form (comment, then state) has room (#1464).
            if (GhBudget.IsRefusal(said))
            {
                await CloseIssueOverRestAsync(repoPath, number, comment, said, cancellationToken);
                return;
            }
            throw new FlightException($"gh could not close issue #{number}: {said}");
        }
    }

    private async Task CloseIssueOverRestAsync(string repoPath, int number, string comment, string refused, CancellationToken cancellationToken)
    {
        var endpoint = $"repos/{{owner}}/{{repo}}/issues/{number.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        var (commentExit, commentOut, commentError) = await GhAsync(["api", "-X", "POST", $"{endpoint}/comments", "-f", $"body={comment}"], repoPath, cancellationToken);
        if (commentExit != 0)
        {
            var said = (commentError.Trim().Length > 0 ? commentError : commentOut).Trim();
            throw await FailedAsync($"gh could not close issue #{number}: {refused} (REST: {said})", said, cancellationToken);
        }
        var (exit, output, error) = await GhAsync(["api", "-X", "PATCH", endpoint, "-f", "state=closed", "-f", "state_reason=completed"], repoPath, cancellationToken);
        if (exit != 0)
        {
            var said = (error.Trim().Length > 0 ? error : output).Trim();
            throw await FailedAsync($"gh could not close issue #{number}: {refused} (REST: {said})", said, cancellationToken);
        }
    }

    public async Task ReopenIssueAsync(string repoPath, int number, string comment, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "reopen", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--comment", comment], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not reopen issue #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public async Task<string?> PullRequestBodyAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["pr", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "body", "--jq", ".body"], repoPath, cancellationToken);
        return exit == 0 ? output.TrimEnd((char)13, (char)10) : throw new FlightException($"gh could not read PR #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
    }

    public async Task EditPullRequestBodyAsync(string repoPath, int number, string body, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["pr", "edit", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--body", body], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not save PR #{number}'s body: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public async Task EditIssueBodyAsync(string repoPath, int number, string body, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "edit", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--body", body], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not save issue #{number}'s body: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public async Task<IssueInfo> CreateIssueAsync(string repoPath, string title, string? body, CancellationToken cancellationToken)
    {
        // An empty body is given explicitly: without one gh would ask for it, and the node has no terminal.
        var (exit, output, error) = await RunAsync(["issue", "create", "--title", title, "--body", body ?? ""], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not create the issue: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        // gh prints the new issue's URL, .../issues/<n>, as its last line.
        var url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        return int.TryParse(url[(url.LastIndexOf('/') + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? new IssueInfo { Number = number, Title = title, UpdatedAt = DateTimeOffset.UtcNow }
            : throw new FlightException($"gh created the issue but did not say which: {output.Trim()}");
    }

    public async Task<string?> IssueTitleAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "title"], repoPath, cancellationToken);
        if (exit != 0)
        {
            // A failed read is no issue without a title (pilot #1401: PIL1391 was made untitled when gh failed, and its PR said "issue #1391").
            throw new FlightException($"gh could not read issue #{number}'s title (exit {exit}): {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null;
    }

    public async Task<PrClosingIssues?> ClosingIssuesAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["pr", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "closingIssuesReferences,url,state"], repoPath, cancellationToken);
        return exit != 0 ? null : ClosingIssuesFrom(output);
    }

    /// <summary>
    /// The issue numbers and state in a <c>gh pr view --json closingIssuesReferences,url,state</c> answer; null when it has no list. A reference to
    /// another repo's issue is named in <see cref="PrClosingIssues.Foreign"/>: its number cannot be checked here, and an issue the node cannot check
    /// is never a reason to flag or close a PR.
    /// </summary>
    internal static PrClosingIssues? ClosingIssuesFrom(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("closingIssuesReferences", out var refs) || refs.ValueKind != JsonValueKind.Array)
        {
            return null;
        }
        // The PR's own repo, from its url: https://github.com/<owner>/<name>/pull/<n>.
        var own = doc.RootElement.TryGetProperty("url", out var url) && url.GetString() is { } text && Uri.TryCreate(text, UriKind.Absolute, out var uri)
            ? string.Join('/', uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(2))
            : null;
        var state = doc.RootElement.TryGetProperty("state", out var st) && st.GetString() is { } s ? s : "OPEN";
        var numbers = new List<int>();
        string? foreign = null;
        foreach (var r in refs.EnumerateArray())
        {
            if (!r.TryGetProperty("number", out var n) || n.ValueKind != JsonValueKind.Number)
            {
                continue;
            }
            if (own is not null && r.TryGetProperty("repository", out var repo) && repo.ValueKind == JsonValueKind.Object)
            {
                var name = repo.TryGetProperty("name", out var rn) ? rn.GetString() : null;
                var owner = repo.TryGetProperty("owner", out var ro) && ro.TryGetProperty("login", out var rl) ? rl.GetString() : null;
                if (name is not null && owner is not null && !string.Equals($"{owner}/{name}", own, StringComparison.OrdinalIgnoreCase))
                {
                    foreign ??= $"{owner}/{name}#{n.GetInt32()}";
                    continue;
                }
            }
            numbers.Add(n.GetInt32());
        }
        return new PrClosingIssues([.. numbers], state, foreign);
    }

    public async Task<bool?> IssueClosedAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "state"], repoPath, cancellationToken);
        if (exit != 0)
        {
            return null;
        }
        using var doc = JsonDocument.Parse(output);
        return doc.RootElement.TryGetProperty("state", out var state) && state.GetString() is { } text ? string.Equals(text, "CLOSED", StringComparison.OrdinalIgnoreCase) : null;
    }

    public async Task<IssueClosure?> IssueClosureAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "state,stateReason,closedByPullRequestsReferences,closedAt"], repoPath, cancellationToken);
        return exit == 0 ? ParseIssueClosure(output) : null;
    }

    /// <summary>
    /// <c>gh issue view --json state,stateReason,closedByPullRequestsReferences,closedAt</c>'s answer; null when it has no state. A closing PR without its
    /// repository or number is left out.
    /// </summary>
    internal static IssueClosure? ParseIssueClosure(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("state", out var state) || state.GetString() is not { } text)
        {
            return null;
        }
        var reason = root.TryGetProperty("stateReason", out var why) && why.ValueKind == JsonValueKind.String && why.GetString() is { Length: > 0 } said ? said : null;
        var closers = new List<IssueCloser>();
        if (root.TryGetProperty("closedByPullRequestsReferences", out var prs) && prs.ValueKind == JsonValueKind.Array)
        {
            foreach (var pr in prs.EnumerateArray())
            {
                if (pr.TryGetProperty("number", out var n) && n.TryGetInt32(out var prNumber)
                    && pr.TryGetProperty("repository", out var repo) && repo.TryGetProperty("name", out var name) && name.GetString() is { } repoName
                    && repo.TryGetProperty("owner", out var owner) && owner.TryGetProperty("login", out var login) && login.GetString() is { } ownerName)
                {
                    closers.Add(new IssueCloser(ownerName, repoName, prNumber));
                }
            }
        }
        DateTimeOffset? closedAt = root.TryGetProperty("closedAt", out var when) && when.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(when.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var at) ? at : null;
        return new IssueClosure(string.Equals(text, "CLOSED", StringComparison.OrdinalIgnoreCase), reason, closers, closedAt);
    }

    public async Task SetPilotLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        var (color, description) = PilotMarks.LabelStyle(label);
        // Made when missing: a repo that has it already answers "already exists", which is the state wanted.
        var (made, madeOutput, madeError) = await RunAsync(["label", "create", label, "--color", color, "--description", description], repoPath, cancellationToken);
        if (made != 0 && !(madeError + madeOutput).Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"GitHub refused the label {label} on the repo: {(madeError.Trim().Length > 0 ? madeError : madeOutput).Trim()}");
        }
        var text = number.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var (read, readOutput, readError) = await RunAsync(["pr", "view", text, "--json", "labels", "-q", ".labels[].name"], repoPath, cancellationToken);
        if (read != 0)
        {
            throw new FlightException($"gh could not read #{number}'s labels: {(readError.Trim().Length > 0 ? readError : readOutput).Trim()}");
        }
        var args = new List<string> { "pr", "edit", text, "--add-label", label };
        foreach (var other in PilotMarks.LabelsToRemove(readOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), label))
        {
            args.AddRange(["--remove-label", other]);
        }
        var (exit, output, error) = await RunAsync(args, repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused the label {label} on #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public async Task RemoveLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["pr", "edit", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--remove-label", label], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused to take the label {label} off #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public async Task<string[]> IssueLabelsAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, _) = await RunAsync(["issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "labels", "-q", ".labels[].name"], repoPath, cancellationToken);
        return exit != 0 ? [] : output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<ItemRead> IssueReadAsync(string repoPath, int number, bool wantTitle, CancellationToken cancellationToken)
    {
        if (!wantTitle)
        {
            return new ItemRead(await IssueLabelsAsync(repoPath, number, cancellationToken), null, null);
        }
        var (exit, output, error) = await RunAsync(["issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "labels,title"], repoPath, cancellationToken);
        if (exit != 0)
        {
            // As the two reads fail apart: no labels, and a title that could not be read (pilot #1401).
            return new ItemRead([], null, $"gh could not read issue #{number}'s title (exit {exit}): {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        var labels = doc.RootElement.TryGetProperty("labels", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(l => l.TryGetProperty("name", out var n) ? n.GetString() : null).OfType<string>().Where(n => n.Length > 0).ToArray()
            : [];
        return new ItemRead(labels, doc.RootElement.TryGetProperty("title", out var title) ? title.GetString() : null, null);
    }

    public async Task<string[]> IssueLabelsOrThrowAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "view", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--json", "labels", "-q", ".labels[].name"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not read #{number}'s labels: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task EnsureLabelAsync(string repoPath, string label, CancellationToken cancellationToken)
    {
        var (color, description) = PilotMarks.LabelStyle(label);
        var (made, madeOutput, madeError) = await RunAsync(["label", "create", label, "--color", color, "--description", description], repoPath, cancellationToken);
        if (made != 0 && !(madeError + madeOutput).Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            throw new FlightException($"GitHub refused the label {label} on the repo: {(madeError.Trim().Length > 0 ? madeError : madeOutput).Trim()}");
        }
    }

    public async Task AddIssueLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken)
    {
        await EnsureLabelAsync(repoPath, label, cancellationToken);
        await EditIssueAsync(repoPath, number, ["--add-label", label], label, cancellationToken);
    }

    public Task RemoveIssueLabelAsync(string repoPath, int number, string label, CancellationToken cancellationToken) =>
        EditIssueAsync(repoPath, number, ["--remove-label", label], label, cancellationToken);

    private static async Task EditIssueAsync(string repoPath, int number, string[] change, string label, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "edit", number.ToString(System.Globalization.CultureInfo.InvariantCulture), .. change], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused the label {label} on #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }

    public async Task CommentIssueAsync(string repoPath, int number, string body, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "comment", number.ToString(System.Globalization.CultureInfo.InvariantCulture), "--body", body], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused the comment on #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
    }
}
