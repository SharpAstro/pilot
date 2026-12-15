namespace Pilot.Contracts;

/// <summary>What <see cref="RepoSetupOutcome.Status"/> can be.</summary>
public static class RepoSetupStatus
{
    /// <summary>The item was there already; nothing was changed.</summary>
    public const string Present = "present";

    /// <summary>The item was missing and setup made it (or, for a machine check, fixed it).</summary>
    public const string Made = "made";

    /// <summary>Setup left the item alone; the detail says why and what to do.</summary>
    public const string Skipped = "skipped";

    /// <summary>Setup tried and could not; the detail says where.</summary>
    public const string Failed = "failed";
}

/// <summary>What one item of a repo's setup did, as <c>setup-repo</c> reports it: one line per item.</summary>
public sealed record RepoSetupOutcome
{
    /// <summary>What was looked at, in words: <c>PILOT.md</c>, <c>label pilot: hold</c>, <c>Priority field</c>, <c>check hooks</c>.</summary>
    public required string Item { get; init; }

    /// <summary>One of <see cref="RepoSetupStatus"/>.</summary>
    public required string Status { get; init; }

    /// <summary>What happened, in a line: what was made, or why the item was left alone or failed.</summary>
    public string Detail { get; init => field = value ?? ""; } = "";

    /// <summary>The line a command result carries: item, status and detail, tab-separated.</summary>
    public string Line() => $"{Clean(Item)}\t{Status}\t{Clean(Detail)}";

    /// <summary>The outcomes in <paramref name="text"/>, as <see cref="Line"/> wrote them; a line that is not one is left out.</summary>
    public static RepoSetupOutcome[] Parse(string? text) =>
        [.. (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.Split('\t'))
            .Where(p => p.Length >= 2)
            .Select(p => new RepoSetupOutcome { Item = p[0], Status = p[1], Detail = p.Length > 2 ? p[2] : "" })];

    private static string Clean(string text) => text.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
}
