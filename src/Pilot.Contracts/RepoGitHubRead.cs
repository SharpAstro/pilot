namespace Pilot.Contracts;

/// <summary>
/// A node's last whole read of one repo's GitHub half (#1503), as its repo watch made it: what a granted peer may take instead of
/// reading the same repo again. Answered by <see cref="NodeWire.RepoGitHubReadsRoute"/>.
/// </summary>
public sealed record RepoGitHubRead
{
    /// <summary>The repo as GitHub names it, <c>owner/name</c>.</summary>
    public required string Repo { get; init; }

    /// <summary>The open issues, the ones with no milestone too, with their milestone, labels, times, author, url, body and priority.</summary>
    public RepoGitHubIssue[] Issues { get; init => field = value ?? []; } = [];

    /// <summary>The open milestones.</summary>
    public RepoGitHubMilestone[] Milestones { get; init => field = value ?? []; } = [];

    /// <summary>The issues of the Ideas milestone, open and closed.</summary>
    public RepoGitHubIssue[] Ideas { get; init => field = value ?? []; } = [];

    /// <summary>Whether GitHub says the repo has issues disabled: then the three lists above are empty.</summary>
    public bool IssuesOff { get; init; }

    /// <summary>When the node read it.</summary>
    public DateTimeOffset ReadAt { get; init; }

    /// <summary>When the node read the issues' priorities (the same read as the issues').</summary>
    public DateTimeOffset? PrioritiesReadAt { get; init; }

    /// <summary>The node that read it (its machine prefix).</summary>
    public string? Machine { get; init; }
}

/// <summary>An issue as GitHub has it, in a <see cref="RepoGitHubRead"/>.</summary>
public sealed record RepoGitHubIssue
{
    public required int Number { get; init; }

    public string Title { get; init; } = "";

    public string Body { get; init; } = "";

    public bool Open { get; init; } = true;

    /// <summary>The title of the milestone it is in; null for none.</summary>
    public string? Milestone { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public string Author { get; init; } = "";

    public string Url { get; init; } = "";

    public string[] Labels { get; init => field = value ?? []; } = [];

    public IssuePriority? Priority { get; init; }
}

/// <summary>A milestone as GitHub has it, in a <see cref="RepoGitHubRead"/>.</summary>
public sealed record RepoGitHubMilestone
{
    public required int Number { get; init; }

    public string Title { get; init; } = "";

    public DateTimeOffset? DueOn { get; init; }

    public string Description { get; init; } = "";

    public int OpenIssues { get; init; }

    public int ClosedIssues { get; init; }
}
