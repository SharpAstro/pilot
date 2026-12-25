namespace Pilot.Node.Flights;

/// <summary>A PR that closed an issue: its repo (<c>owner</c>, <c>name</c>) and number, as GitHub's closedByPullRequestsReferences gives it.</summary>
public sealed record IssueCloser(string Owner, string Name, int Number);

/// <summary>What one read says of an issue's closing (pilot #1442), from <see cref="IGitHub.IssueClosureAsync"/>.</summary>
/// <param name="Closed">Whether the issue is closed.</param>
/// <param name="Reason">GitHub's stateReason (<c>COMPLETED</c>, <c>NOT_PLANNED</c>, <c>DUPLICATE</c>); null when it gives none.</param>
/// <param name="ClosedBy">The PRs that closed it; empty when a person closed it by hand.</param>
/// <param name="ClosedAt">When it was closed; null when GitHub gave none.</param>
public sealed record IssueClosure(bool Closed, string? Reason, IReadOnlyList<IssueCloser> ClosedBy, DateTimeOffset? ClosedAt = null);
