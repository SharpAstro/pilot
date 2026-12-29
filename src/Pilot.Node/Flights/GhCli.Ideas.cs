using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class GhCli
{
    private static string Text(int number) => number.ToString(CultureInfo.InvariantCulture);

    private const string IssueFields = "number,title,body,state,milestone,createdAt,updatedAt,author,url,labels";

    public async Task<Milestone[]> MilestonesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["api", "repos/{owner}/{repo}/milestones?state=open&per_page=100"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the milestones: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return [.. doc.RootElement.EnumerateArray().Select(ParseMilestone)];
    }

    public async Task<Milestone> IdeasMilestoneAsync(string repoPath, CancellationToken cancellationToken)
    {
        if ((await MilestonesAsync(repoPath, cancellationToken)).FirstOrDefault(m => string.Equals(m.Title, IdeaIds.Milestone, StringComparison.OrdinalIgnoreCase)) is { } found)
        {
            return found;
        }
        var (exit, output, error) = await RunAsync(
            ["api", "-X", "POST", "repos/{owner}/{repo}/milestones", "-f", $"title={IdeaIds.Milestone}", "-f", "description=Ideas noted with pilot idea: plan one to move it to a real milestone and fly it"],
            repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not make the {IdeaIds.Milestone} milestone: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return ParseMilestone(doc.RootElement);
    }

    private static Milestone ParseMilestone(JsonElement m) => new(
        m.TryGetProperty("number", out var number) && number.TryGetInt32(out var n) ? n : 0,
        TextOf(m, "title") ?? "",
        TextOf(m, "due_on") is { } due && DateTimeOffset.TryParse(due, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
        TextOf(m, "description") ?? "",
        m.TryGetProperty("open_issues", out var openIssues) && openIssues.TryGetInt32(out var open) ? open : 0,
        m.TryGetProperty("closed_issues", out var closedIssues) && closedIssues.TryGetInt32(out var closed) ? closed : 0);

    public async Task<Milestone> CreateMilestoneAsync(string repoPath, string title, string description, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["api", "-X", "POST", "repos/{owner}/{repo}/milestones", "-f", $"title={title}", "-f", $"description={description}"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not make the milestone {title}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return ParseMilestone(doc.RootElement);
    }

    public async Task<MilestoneIssue[]> MilestoneIssuesAsync(string repoPath, string milestone, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "list", "--milestone", milestone, "--state", "all", "--limit", "200", "--json", IssueFields], repoPath, cancellationToken);
        if (exit != 0)
        {
            // A repo that never had the milestone has no ideas: gh says it found no milestone of that name.
            return error.Contains("milestone", StringComparison.OrdinalIgnoreCase) && error.Contains("not found", StringComparison.OrdinalIgnoreCase)
                || error.Contains("no milestone", StringComparison.OrdinalIgnoreCase)
                ? []
                : throw new FlightException($"gh could not list the {milestone} milestone's issues: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return await WithPrioritiesAsync(repoPath, [.. doc.RootElement.EnumerateArray().Select(ParseIssue).OrderByDescending(i => i.Number)], cancellationToken);
    }

    public async Task<MilestoneIssue[]> OpenMilestoneIssuesAsync(string repoPath, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "list", "--state", "open", "--limit", "500", "--json", IssueFields], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not list the open issues: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return await WithPrioritiesAsync(repoPath, [.. doc.RootElement.EnumerateArray().Select(ParseIssue).OrderByDescending(i => i.Number)], cancellationToken);
    }

    public async Task<MilestoneIssue> CreateIssueInMilestoneAsync(string repoPath, string title, string? body, string milestone, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "create", "--title", title, "--body", body ?? "", "--milestone", milestone], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not create the issue: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        var url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (!int.TryParse(url[(url.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            throw new FlightException($"gh created the issue but did not say which: {output.Trim()}");
        }
        // Read back as GitHub has it, so the row has its author and times; the URL gh printed stands in when it cannot be read.
        return await IssueNowAsync(repoPath, number, cancellationToken)
            ?? new MilestoneIssue(number, title, body ?? "", true, milestone, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "", url);
    }

    public async Task<MilestoneIssue?> IssueNowAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunAsync(["issue", "view", Text(number), "--json", IssueFields], repoPath, cancellationToken);
        if (exit != 0)
        {
            return error.Contains("Could not resolve", StringComparison.OrdinalIgnoreCase) || error.Contains("not found", StringComparison.OrdinalIgnoreCase)
                ? null
                : throw new FlightException($"gh could not read issue #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        using var doc = JsonDocument.Parse(output);
        return ParseIssue(doc.RootElement);
    }

    public async Task<string?> IssueAssociationAsync(string repoPath, int number, CancellationToken cancellationToken)
    {
        // The REST form: gh's own --json has no word for it.
        var (exit, output, error) = await RunAsync(["api", $"repos/{{owner}}/{{repo}}/issues/{Text(number)}", "-q", ".author_association"], repoPath, cancellationToken);
        return exit == 0 ? output.Trim() is { Length: > 0 } said ? said : null
            : throw new FlightException($"gh could not say who wrote issue #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
    }

    private static MilestoneIssue ParseIssue(JsonElement i)
    {
        DateTimeOffset Stamp(string name) => TextOf(i, name) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : default;
        return new MilestoneIssue(
            i.GetProperty("number").GetInt32(),
            TextOf(i, "title") ?? "",
            TextOf(i, "body") ?? "",
            string.Equals(TextOf(i, "state"), "OPEN", StringComparison.OrdinalIgnoreCase),
            i.TryGetProperty("milestone", out var milestone) && milestone.ValueKind == JsonValueKind.Object ? TextOf(milestone, "title") : null,
            Stamp("createdAt"),
            Stamp("updatedAt"),
            i.TryGetProperty("author", out var author) ? TextOf(author, "login") ?? "" : "",
            TextOf(i, "url") ?? "",
            i.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                ? [.. labels.EnumerateArray().Select(l => TextOf(l, "name")).OfType<string>()]
                : null);
    }

    // gh has no conditional write: the guard is a read of updated_at right before it, which leaves only the instant between the two.
    private async Task<bool> UnchangedAsync(string repoPath, int number, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken) =>
        await IssueNowAsync(repoPath, number, cancellationToken) is { } now && now.UpdatedAt == ifUpdatedAt;

    public async Task<bool> MoveIssueAsync(string repoPath, int number, string milestone, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!await UnchangedAsync(repoPath, number, ifUpdatedAt, cancellationToken))
        {
            return false;
        }
        var (exit, output, error) = await RunAsync(["issue", "edit", Text(number), "--milestone", milestone], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused to move #{number} to the milestone {milestone}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return true;
    }

    public async Task<bool> SetIssueMilestoneAsync(string repoPath, int number, string? milestone, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (milestone is not null)
        {
            return await MoveIssueAsync(repoPath, number, milestone, ifUpdatedAt, cancellationToken);
        }
        if (!await UnchangedAsync(repoPath, number, ifUpdatedAt, cancellationToken))
        {
            return false;
        }
        var (exit, output, error) = await RunAsync(["issue", "edit", Text(number), "--remove-milestone"], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"GitHub refused to take #{number} out of its milestone: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return true;
    }

    public async Task<MilestoneIssue?> TransferIssueAsync(string repoPath, int number, string toRepo, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!await UnchangedAsync(repoPath, number, ifUpdatedAt, cancellationToken))
        {
            return null;
        }
        var (exit, output, error) = await RunAsync(["issue", "transfer", Text(number), toRepo], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not transfer issue #{number} to {toRepo}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        var url = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? "";
        if (!int.TryParse(url[(url.LastIndexOf('/') + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var moved))
        {
            throw new FlightException($"gh transferred issue #{number} to {toRepo} but did not say which issue it is there: {output.Trim()}");
        }
        var (viewExit, view, viewError) = await RunAsync(["issue", "view", Text(moved), "-R", toRepo, "--json", IssueFields], repoPath, cancellationToken);
        if (viewExit != 0)
        {
            throw new FlightException($"gh transferred issue #{number} to {toRepo} as #{moved} but could not read it there: {(viewError.Trim().Length > 0 ? viewError : view).Trim()}");
        }
        using var doc = JsonDocument.Parse(view);
        return ParseIssue(doc.RootElement);
    }

    public async Task<bool> CloseIssueNotPlannedAsync(string repoPath, int number, string comment, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!await UnchangedAsync(repoPath, number, ifUpdatedAt, cancellationToken))
        {
            return false;
        }
        var (exit, output, error) = await RunAsync(["issue", "close", Text(number), "--reason", "not planned", "--comment", comment], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not close issue #{number} as not planned: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return true;
    }

    public async Task<bool> EditIssueAsync(string repoPath, int number, string title, string body, DateTimeOffset ifUpdatedAt, CancellationToken cancellationToken)
    {
        if (!await UnchangedAsync(repoPath, number, ifUpdatedAt, cancellationToken))
        {
            return false;
        }
        var (exit, output, error) = await RunAsync(["issue", "edit", Text(number), "--title", title, "--body", body], repoPath, cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not save issue #{number}: {(error.Trim().Length > 0 ? error : output).Trim()}");
        }
        return true;
    }

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    /// <summary>POSTs a git data object to the repo and returns the sha it answers.</summary>
    private static async Task<string> ApiShaAsync(string endpoint, string repoPath, Action<Utf8JsonWriter> body, CancellationToken cancellationToken)
    {
        var (exit, output, error) = await RunBytesAsync(["api", "-X", "POST", $"repos/{{owner}}/{{repo}}/{endpoint}", "--input", "-"], repoPath, Json(body), cancellationToken);
        if (exit != 0)
        {
            throw new FlightException($"gh could not make {endpoint}: {(error.Trim().Length > 0 ? error : Encoding.UTF8.GetString(output)).Trim()}");
        }
        return ParseGitSha(endpoint, Encoding.UTF8.GetString(output)) ?? throw new FlightException($"GitHub made {endpoint} but did not say its sha");
    }

    /// <summary>
    /// The sha a git data POST answers with: the object's own <c>sha</c> for <c>git/blobs</c>, <c>git/trees</c> and <c>git/commits</c>,
    /// and for <c>git/refs</c>, whose answer has none of its own, the commit it points at (<c>object.sha</c>). Null when it says none.
    /// </summary>
    internal static string? ParseGitSha(string endpoint, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return endpoint == "git/refs"
                ? root.ValueKind == JsonValueKind.Object && root.TryGetProperty("object", out var target) ? TextOf(target, "sha") : null
                : TextOf(root, "sha");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// What a <c>gh api</c> GET said of the thing it asked for: true when it answered, false when GitHub has none (gh exits 1 and
    /// says <c>gh: Not Found (HTTP 404)</c>), null for any other refusal (no access, no network), which says nothing either way.
    /// </summary>
    internal static bool? ParseFound(int exit, string error) =>
        exit == 0 ? true : error.Contains("(HTTP 404)", StringComparison.Ordinal) ? false : null;

    /// <summary>gh with bytes on stdin and bytes out: a design's file goes through a request body (too big for an argument) and comes back raw.</summary>
    internal static async Task<(int Exit, byte[] Output, string Error)> RunBytesAsync(IReadOnlyList<string> args, string cwd, byte[]? stdin, CancellationToken cancellationToken, [System.Runtime.CompilerServices.CallerMemberName] string? caller = null)
    {
        var start = new ProcessStartInfo("gh")
        {
            WorkingDirectory = cwd,
            RedirectStandardInput = stdin is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        AskForRepoOfOrigin(start);
        // While GitHub refuses, a call that spends points is answered as refused here, with no gh started (#1403). A background call
        // that spends points holds a slot for the whole run, so GitHub's secondary limit never sees a burst (#1503); the gate asks the
        // budget again once the slot is had, so a call that waited behind the cap never starts through a hold set meanwhile.
        using var slot = await NodeTraffic.Shared.GhGate.EnterAsync(args, NodeTraffic.Shared.GhBudget, cancellationToken);
        if (slot.Held is { } held)
        {
            NodeTraffic.Shared.GhCalls.RecordRefused(args, $"GhCli.{caller}");
            return (1, [], held);
        }
        var (process, counted) = await NodeTraffic.Shared.StartAsync("gh", start, cancellationToken: cancellationToken, caller: $"GhCli.{caller}");
        using var _ = process;
        using var __ = counted;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var overall = TimeSpan.FromMinutes(5);
        var startedAt = TimeProvider.System.GetTimestamp();
        budget.CancelAfter(overall);
        var output = new MemoryStream();
        var read = process.StandardOutput.BaseStream.CopyToAsync(output, budget.Token);
        var error = process.StandardError.ReadToEndAsync(budget.Token);
        if (stdin is not null)
        {
            await process.StandardInput.BaseStream.WriteAsync(stdin, budget.Token);
            process.StandardInput.Close();
        }
        await read;
        // One overall budget (PIL1516:R1.3): the exit wait gets what the read left of it, not a second full budget.
        var left = overall - TimeProvider.System.GetElapsedTime(startedAt);
        if (!await ProcessContainment.WaitForExitAsync(process, left > TimeSpan.Zero ? left : TimeSpan.Zero, TimeProvider.System, cancellationToken))
        {
            NodeTraffic.Shared.GitHubReach.Saw(-1, "gh timed out");
            throw new OperationCanceledException(budget.Token);
        }
        var said = await error;
        NodeTraffic.Shared.GitHubReach.Saw(process.ExitCode, said);
        NodeTraffic.Shared.GhBudget.Saw(args, process.ExitCode, said);
        return (process.ExitCode, output.ToArray(), said);
    }
}
