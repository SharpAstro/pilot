using Pilot.Contracts;

namespace Pilot.Gui.Tests;

/// <summary>
/// A two-node sample for the Repos page (PIL1849): this node SE1 (Here) and DE1, each a <see cref="ReposScreen"/> made by
/// <see cref="RepoLine.Build"/> from the repos that node read. Repo and org names are invented.
/// </summary>
internal static class TwoNodeRepos
{
    private static readonly DateTimeOffset At = Live.At;

    public static NodeMark Se1 { get; } = new("node.sock", "node.sock", "SE1", true);

    public static NodeMark De1 { get; } = new("10.0.0.2:47731", "10.0.0.2:47731", "DE1", false);

    private static PullRequestStatus Pr(int number, string title, string head, string? checks = "passing", bool draft = false, params string[] labels) => new()
    {
        Number = number, Title = title, Head = head, Checks = checks, Draft = draft, Labels = labels,
        Url = $"https://github.com/SharpAstro/pilot/pull/{number}",
    };

    private static WorktreeStatus[] Planes(string root, int count, string prefix) =>
    [
        .. Enumerable.Range(1, count).Select(i => new WorktreeStatus
        {
            Path = $"{root}/.claude/worktrees/{prefix}{i}", Branch = $"flight/{prefix}{i}", Flight = $"{prefix.ToUpperInvariant()}{i}", Files = i % 4, Added = i * 7 % 90, Removed = i % 9,
        }),
    ];

    private static RepoStatus Repo(string root, string name, string? gitHub, DateTimeOffset readAt, int flights = 0, string? branch = "main", int? behind = 0, bool dirty = false,
        WorktreeStatus[]? worktrees = null, PullRequestStatus[]? pulls = null, string[]? errors = null) => new()
    {
        Name = name, Path = $"{root}/{name}", GitHub = gitHub, Tracked = true, Flights = flights, DefaultBranch = "main", Branch = branch, Dirty = dirty, Ahead = 0, Behind = behind,
        Worktrees = worktrees ?? [], PullRequests = pulls ?? [], Errors = errors ?? [], UpdatedAt = readAt,
    };

    private static readonly PullRequestStatus[] PilotPulls = [Pr(184, "Repos page: one row per repo", "flight/pil1849", "pending", false, "pilot node: SE1")];

    /// <summary>The repos each node read: SE1's, then DE1's. <paramref name="many"/> adds a dozen long-named repos cloned on both, for the captures.</summary>
    public static (RepoStatus[] Se1, RepoStatus[] De1) Statuses(bool many = false)
    {
        var se = new List<RepoStatus>
        {
            // The same open PR and checks, read by both nodes; the later read (DE1) wins.
            Repo("/home/ada/src/SharpAstro", "pilot", "SharpAstro/pilot", At, 213, behind: 1, worktrees: Planes("/home/ada/src/SharpAstro/pilot", 20, "pil"), pulls: PilotPulls),
            Repo("/home/ada/src/SharpAstro", "tianwen", "SharpAstro/tianwen", At, 40, branch: "feature/focus", behind: 0, dirty: true),
            Repo("/home/ada/src/example-org", "orbit", "example-org/orbit", At, 8, worktrees: Planes("/home/ada/src/example-org/orbit", 1, "orb")),
            Repo("/home/ada/src/scratch", "notes", null, At, 0),
        };
        var de = new List<RepoStatus>
        {
            Repo("/c/src/SharpAstro", "pilot", "SharpAstro/pilot", At.AddMinutes(2), 386, behind: 11, worktrees: Planes("/c/src/SharpAstro/pilot", 2, "pil"),
                pulls: [Pr(184, "Repos page: one row per repo", "flight/pil1849", "passing", false, "pilot node: SE1")]),
            Repo("/c/src/SharpAstro", "fits-lib", "SharpAstro/FITS.Lib", At, 13),
            Repo("/c/src/other-org", "orbit", "other-org/orbit", At, 2),
            Repo("/c/src/scratch2", "notes", null, At, 0),
        };
        if (many)
        {
            for (var i = 1; i <= 12; i++)
            {
                var name = $"a-repository-with-a-rather-long-name-number-{i}";
                var title = $"Rework the whole of the long-running synchronisation between the clones and their remote, part {i}, with a title that never ends";
                se.Add(Repo("/home/ada/src/example-org", name, $"example-org/{name}", At, i, branch: $"feature/a-long-branch-name-for-the-item-{i}-that-keeps-going", behind: i,
                    dirty: i % 3 == 0, worktrees: Planes($"/home/ada/src/example-org/{name}", i % 4, "lib"), pulls: [Pr(100 + i, title, $"flight/lib{i}", i % 2 == 0 ? "failing" : "passing")]));
                de.Add(Repo("/c/src/example-org", name, $"Example-Org/{name}", At.AddMinutes(1), i * 2, branch: i % 5 == 0 ? $"feature/a-long-branch-name-for-the-item-{i}-that-keeps-going" : "main",
                    behind: i % 4, dirty: i % 4 == 0, worktrees: Planes($"/c/src/example-org/{name}", 1 + i % 3, "lib"),
                    pulls: [Pr(100 + i, title, $"flight/lib{i}", i % 2 == 0 ? "failing" : "passing")]));
            }
        }
        return ([.. se], [.. de]);
    }

    private static ReposScreen Screen(RepoStatus[] repos) => new(RepoLine.Build(repos, [], [], [], [], At), "sample", At) { ReadAt = At };

    /// <summary>SE1's and DE1's screens as each node's feed would give them, each with its mark.</summary>
    public static IReadOnlyList<(NodeMark Mark, ReposScreen Screen)> Screens(bool many = false)
    {
        var (se, de) = Statuses(many);
        return [(Se1, Screen(se)), (De1, Screen(de))];
    }
}
