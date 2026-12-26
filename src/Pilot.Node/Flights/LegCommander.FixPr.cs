using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>nothing-to-plan --pr</c> (#2167): the planner found the whole fix in an open PR that is no flight's. The flight waits for that PR
/// (<see cref="PlannerQuestion.FixPr"/>): no card, no ring, no fresh planner, and the repo is free for others.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The fewest hex digits a <c>--commit</c> may give: GitHub's own short form.</summary>
    private const int FixCommitFewest = 7;

    /// <summary>
    /// The leading <c>pr=</c> and <c>commit=</c> arguments of a nothing-to-plan, and the evidence after them. Refused when the number or the SHA is
    /// no such thing, and when a commit is named with no PR.
    /// </summary>
    private static (int? Pr, string? Commit, string Evidence) FixPrArgs(string[] args)
    {
        var named = args.TakeWhile(a => a.StartsWith(Verbs.FixPrArg, StringComparison.Ordinal) || a.StartsWith(Verbs.FixPrCommitArg, StringComparison.Ordinal)).ToArray();
        int? number = null;
        string? commit = null;
        foreach (var arg in named)
        {
            if (arg.StartsWith(Verbs.FixPrArg, StringComparison.Ordinal))
            {
                var said = arg[Verbs.FixPrArg.Length..].Trim().TrimStart('#');
                number = int.TryParse(said, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0
                    ? n
                    : throw new FlightException($"--pr takes a PR's number, not '{said}'");
            }
            else
            {
                var said = arg[Verbs.FixPrCommitArg.Length..].Trim();
                commit = said.Length is >= FixCommitFewest and <= 40 && said.All(char.IsAsciiHexDigit)
                    ? said.ToLowerInvariant()
                    : throw new FlightException($"--commit takes {FixCommitFewest} to 40 hex digits of a commit, not '{said}'");
            }
        }
        if (commit is not null && number is null)
        {
            throw new FlightException("--commit names a commit of the PR given with --pr: give --pr too");
        }
        return (number, commit, string.Join(' ', args.Skip(named.Length)).Trim());
    }

    /// <summary>
    /// The commit as the PR has it: the full SHA it starts, or <paramref name="commit"/> as given when GitHub's list is cut short, so that whether
    /// the PR holds it is not known (<c>Known</c> false). Refused when the whole list has no such commit, or more than one.
    /// </summary>
    private static (string? Sha, bool Known) FixCommitOf(PullRequestCommits read, string? commit)
    {
        if (commit is null)
        {
            return (null, true);
        }
        var found = read.Commits.Append(read.Pull.Head).Where(s => s.StartsWith(commit, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return found switch
        {
            [var one] => (one, true),
            { Length: > 1 } => throw new FlightException($"more than one commit of PR #{read.Pull.Number} starts with {commit}: give more of its SHA"),
            _ when !read.Complete => (commit, false),
            _ => throw new FlightException($"PR #{read.Pull.Number} has no commit {commit}: it does not hold that fix, so the flight has work to plan"),
        };
    }

    /// <summary>
    /// Reads the PR and either records the wait, returning what the planner is told, or, for a PR that has merged with the fix in it, returns the
    /// evidence with the merge added, for the plain report to go on with (<c>Waiting</c> null). Refused, changing nothing, for a PR that closed
    /// without merging, one that does not hold the commit, and one GitHub will not say.
    /// </summary>
    private async Task<(string? Waiting, string Evidence)> WaitForFixPrAsync(CommandRequest command, int number, string? commit, string evidence, CancellationToken cancellationToken)
    {
        var repo = FlightOf(command.Target).RepoPath;
        var read = await OffLockAsync(null, () => github.PullRequestWithCommitsAsync(repo, number, cancellationToken));
        // The lock was let go for the read: the flight may have changed meanwhile.
        var flight = FlightOf(command.Target);
        RefuseNothingToPlan(flight);
        var pull = read.Pull;
        if (pull.State is not ("OPEN" or "MERGED"))
        {
            throw new FlightException($"PR #{number} closed without merging: its fix is not coming, so {flight.Code} has work to plan");
        }
        var (sha, known) = FixCommitOf(read, commit);
        if (pull.State == "MERGED")
        {
            var merge = pull.MergeCommit is { Length: > 7 } full ? full[..7] : pull.MergeCommit;
            var holds = sha is null ? "" : known ? $" with commit {sha}" : $"; whether it holds commit {sha} is not known, GitHub lists at most {PullRequestCommits.ListedAtMost}";
            return (null, $"{evidence} (PR #{number} merged{(merge.Length > 0 ? $" as {merge}" : "")}{holds})");
        }
        if (flight.PlannerAsks is { Answer: null, FixPr: { MergedAs: null } kept } && kept.Number == number)
        {
            return ($"{flight.Code} waits for {kept.Text()} already: nothing changes; plan no leg and end your turn", evidence);
        }

        var rows = LivePlanners(flight);
        var at = time.GetUtcNow();
        var wait = new FixPrWait { Number = number, Commit = sha, Url = pull.Url is { Length: > 0 } url ? url : null, Since = at };
        state.UpdateFlight(flight.Code, f => f with
        {
            PlannerAsks = new PlannerQuestion { Session = PlannerSessionOf(flight, rows), Question = evidence, At = at, NothingToPlan = true, FixPr = wait },
        });
        // A card that asked about this flight is answered by the wait, held for an investigator or not.
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"waits for PR #{number}", NothingToPlanKind, LegWatch.PlannerAsksKind, LegWatch.PlanStalled);
        await EndPlannersAsync(flight, rows, cancellationToken);
        return ($"{flight.Code} waits for the open {wait.Text()} to merge: no card rings and the node starts nothing for it; plan no leg, say no planned, and end your turn now; your session ends", evidence);
    }
}
