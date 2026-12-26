using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>What became of the PR a flight waits for (#2167).</summary>
internal enum FixPrFate
{
    Open,
    Merged,
    MergedWithoutFix,
    /// <summary>Merged into a branch that is not the flight's base, so the fix is not on it.</summary>
    MergedElsewhere,
    Closed,
    NotKnown,
}

/// <summary>
/// The verdict on a fix PR: its fate, the commit named (<see cref="Sha"/>, null when none), whether it is known that the PR holds it, and how many of the
/// PR's commits the name matches (0 only when the whole list has none).
/// </summary>
internal sealed record FixPrVerdict(FixPrFate Fate, PullRequest? Pull = null, string? Sha = null, bool ShaKnown = true, int Matches = 1);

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
    /// What a PR says about the wait for it, for the command and for the watch alike. A commit that a full list of <see cref="PullRequestCommits.ListedAtMost"/>
    /// does not hold is not known (<see cref="FixPrVerdict.ShaKnown"/> false), never absent. <paramref name="flightBase"/> is the flight's base
    /// (<c>origin/main</c>): a PR merged into another branch brought nothing to it.
    /// </summary>
    internal static FixPrVerdict JudgeFixPr(PullRequestCommits read, string? commit, string flightBase)
    {
        var pull = read.Pull;
        var found = commit is null ? [] : read.Commits.Append(pull.Head).Where(s => s.StartsWith(commit, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var (sha, known, matches) = (commit, found) switch
        {
            (null, _) => ((string?)null, true, 1),
            (_, [var one]) => (one, true, 1),
            (_, { Length: > 1 }) => (commit, true, found.Length),
            _ => (commit, read.Complete, read.Complete ? 0 : 1),
        };
        var fate = pull.State switch
        {
            "MERGED" => pull.Base.Length > 0 && pull.Base != BranchOfBase(flightBase) ? FixPrFate.MergedElsewhere
                : matches == 0 ? FixPrFate.MergedWithoutFix : FixPrFate.Merged,
            "OPEN" => FixPrFate.Open,
            _ => FixPrFate.Closed,
        };
        return new FixPrVerdict(fate, pull, sha, known, matches);
    }

    /// <summary>Reads the PR a flight waits for and judges it; a read GitHub would not answer is <see cref="FixPrFate.NotKnown"/>.</summary>
    internal async Task<FixPrVerdict> ReadFixPrAsync(string repoPath, int number, string? commit, string flightBase, CancellationToken cancellationToken)
    {
        try
        {
            return JudgeFixPr(await github.PullRequestWithCommitsAsync(repoPath, number, cancellationToken), commit, flightBase);
        }
        catch (FlightException)
        {
            return new FixPrVerdict(FixPrFate.NotKnown);
        }
    }

    private static string ShortSha(string sha) => sha.Length > 7 ? sha[..7] : sha;

    /// <summary>
    /// The PR a flight waited for merged with its fix in it: the nothing-to-plan card, with the merge as its evidence, then the report, which ends the wait.
    /// The row is read afresh, and nothing is written unless it waits for the same PR still. The node withdraws nothing and closes nothing itself.
    /// </summary>
    internal async Task FixPrMergedAsync(string code, FixPrVerdict verdict, CancellationToken cancellationToken)
    {
        if (verdict.Pull is not { } pull)
        {
            return;
        }
        var flight = FlightOf(Verbs.FlightTarget(code));
        var closedAlready = await IssueClosedAlreadyAsync(flight, cancellationToken);
        flight = FlightOf(Verbs.FlightTarget(code));
        if (!FlightWaiting.WaitsForFixPr(flight) || flight.PlannerAsks is not { FixPr: { } wait } asks || wait.Number != pull.Number)
        {
            return;
        }
        var merge = pull.MergeCommit is { Length: > 0 } made ? $" as {ShortSha(made)}" : "";
        var when = pull.MergedAt is { } at ? $" at {at.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC" : "";
        var holds = verdict.Sha is not { } sha ? ""
            : verdict.ShaKnown ? $", with {ShortSha(sha)} in it"
            : $"; whether it holds commit {ShortSha(sha)} could not be checked, GitHub lists at most {PullRequestCommits.ListedAtMost} commits";
        var evidence = $"PR #{pull.Number} merged{merge}{when}{holds}. {asks.Question}";
        var subject = Verbs.FlightTarget(flight.Code);
        if (!state.Cards(openOnly: true).Any(c => c.Kind == NothingToPlanKind && c.Subject == subject))
        {
            RaiseNothingToPlanCard(flight, evidence, time.GetUtcNow(), closedAlready, CardBin.Ring);
        }
        state.UpdateFlight(flight.Code, f => f.PlannerAsks is { Answer: null, FixPr: { MergedAs: null } kept } now && kept.Number == pull.Number
            ? f with { PlannerAsks = now with { Question = evidence, FixPr = kept with { MergedAs = pull.MergeCommit } } }
            : null);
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
        var verdict = JudgeFixPr(read, commit, flight.Base);
        var pull = read.Pull;
        var (sha, known) = (verdict.Sha, verdict.ShaKnown);
        if (verdict.Fate == FixPrFate.Closed)
        {
            throw new FlightException($"PR #{number} closed without merging: its fix is not coming, so {flight.Code} has work to plan");
        }
        if (verdict.Fate == FixPrFate.MergedElsewhere)
        {
            throw new FlightException($"PR #{number} merged into {pull.Base}, not {BranchOfBase(flight.Base)}: its fix is not on the flight's base, so {flight.Code} has work to plan");
        }
        if (verdict.Matches > 1)
        {
            throw new FlightException($"more than one commit of PR #{number} starts with {commit}: give more of its SHA");
        }
        if (verdict.Matches == 0)
        {
            throw new FlightException($"PR #{number} has no commit {commit}: it does not hold that fix, so the flight has work to plan");
        }
        if (verdict.Fate == FixPrFate.Merged)
        {
            var merge = ShortSha(pull.MergeCommit);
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
        // A flight waiting for a PR waits its turn for nothing: a queued or gate-held planner is dropped with the queue words, or the sweep would
        // start one and erase the wait, and the flight would hold its repo's turn meanwhile.
        state.UpdateFlight(flight.Code, f => f with
        {
            PlannerAsks = new PlannerQuestion { Session = PlannerSessionOf(flight, rows), Question = evidence, At = at, NothingToPlan = true, FixPr = wait },
            Queued = null,
            QueuedAt = null,
            QueuedSince = null,
            QueuedBehind = null,
        });
        _plannersWaiting.TryRemove(flight.Code, out _);
        _plannersGateHeld.TryRemove(flight.Code, out _);
        // A planner start still out gives itself up quietly when it comes up: its late record would clear the wait.
        if (_starting.TryGetValue(PlanKey(flight.Code), out var starting) && EndStart(PlanKey(flight.Code), starting))
        {
            Slots.End(PlanKey(flight.Code), starting);
        }
        // A card that asked about this flight is answered by the wait, held for an investigator or not.
        state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"waits for PR #{number}", NothingToPlanKind, LegWatch.PlannerAsksKind, LegWatch.PlanStalled, NextStepKind);
        await EndPlannersAsync(flight, rows, cancellationToken);
        return ($"{flight.Code} waits for the open {wait.Text()} to merge: no card rings and the node starts nothing for it; plan no leg, say no planned, and end your turn now; your session ends", evidence);
    }
}
