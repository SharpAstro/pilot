using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The head a flight's merge is of, and what is done with a PR whose head is another by then.</summary>
public sealed partial class LegCommander
{
    /// <summary>
    /// The head a flight's merge is offered and made at: the one its passed review read, whatever head the PR shows by now
    /// (<paramref name="shown"/>, the answer while no such review is on record). A merge at it meets a newer head in
    /// <see cref="RepinMovedHeadAsync"/>, which carries the pass or has the new head read first.
    /// </summary>
    internal static string HeadToMerge(FlightRow flight, string shown) =>
        flight.Review is { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } read } ? read : shown;

    /// <summary>Whether <paramref name="flight"/>'s review passed and read this very <paramref name="head"/>.</summary>
    internal static bool PassedAt(FlightRow flight, string head) =>
        flight.Review is { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } read } && string.Equals(read, head, StringComparison.OrdinalIgnoreCase);

    // A merge that waits for its checks because a person asked for it, at the head they named: that one is their own word.
    private static bool ArmedByPersonAt(FlightRow flight, string head) =>
        flight.MergeWhenGreen is [var armed, _, ..] && flight.MergeWhenGreen[^1] != ArmedByRules && string.Equals(armed, head, StringComparison.OrdinalIgnoreCase);

    private const string HeadMovedMarker = "look again before it lands";

    /// <summary>True for the head-moved refusal of <see cref="RepinMovedHeadAsync"/> (a PR head past the reviewed one, in words).</summary>
    private static bool HeadMoved(string error) => error.EndsWith(HeadMovedMarker, StringComparison.Ordinal) && error.Contains("head is ", StringComparison.Ordinal);

    /// <summary>
    /// A merge refused because the PR's head moved past the reviewed head and the pass was not carried to it: the merge row is dropped saying
    /// a review of the new head starts and the merge is offered again once it passes, and that review is started the way the sweep starts an
    /// unread-head review. A head of merge commits alone is read as any other is: a merge can hold more than the two sides it joins. A head
    /// pushed from outside the plane is taken into it first. Returns the error the command answers. Outside the lock.
    /// </summary>
    private async Task<string> HeadMovedAsync(CommandRequest command, string error, CancellationToken cancellationToken)
    {
        var flight = FlightOf(command.Target);
        var reviewed = flight.Review?.ReviewedHead;
        var pr = await github.PullRequestAsync(flight.RepoPath, flight.Branch, cancellationToken);
        if (reviewed is not { Length: > 0 } || pr is null)
        {
            DropMerge(flight.Code, error);
            return error;
        }
        if (Directory.Exists(flight.Worktree))
        {
            await git.RunAsync(["fetch", "--quiet", "origin"], flight.Worktree, cancellationToken);
        }
        // The review reads the plane. A head pushed from outside it (a person on GitHub, another machine) leaves the plane at the reviewed
        // head: it is named, so the start takes it into the plane first. One that the fetch above did not bring cannot be read yet, and is said so.
        var plane = await git.RunAsync(["rev-parse", "HEAD"], flight.Worktree, cancellationToken);
        if (plane.Ok && string.Equals(plane.Output.Trim(), reviewed, StringComparison.OrdinalIgnoreCase)
            && !(await git.RunAsync(["cat-file", "-e", $"{pr.Head}^{{commit}}"], flight.Worktree, cancellationToken)).Ok)
        {
            var absent = $"the head moved to {CommitRefs.Short(pr.Head)} past the reviewed {CommitRefs.Short(reviewed)}, and neither the plane nor origin holds it: no review starts until one does";
            DropMerge(flight.Code, absent);
            return $"{error}; {absent}";
        }
        var reason = $"the head moved to {CommitRefs.Short(pr.Head)} past the reviewed {CommitRefs.Short(reviewed)}: a review of it starts, and the merge is offered again once it passes";
        DropMerge(flight.Code, reason);
        var started = await RunAsync(new CommandRequest { Verb = Verbs.StartReview, Target = Verbs.FlightTarget(flight.Code), Args = [UnreadHeadArg, pr.Head], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken);
        return started.Ok ? $"{error}; {reason}" : $"{error}; {reason}, but the review did not start: {started.Error ?? "no reason given"}";
    }

    /// <summary>A moved head in words (<see cref="HeadWords"/>, shas after them); the plain form when the plane cannot say.</summary>
    internal async Task<string> MovedHeadWordsAsync(FlightRow flight, string reviewed, string head, CancellationToken cancellationToken)
    {
        if (Directory.Exists(flight.Worktree))
        {
            await git.RunAsync(["fetch", "--quiet", "origin"], flight.Worktree, cancellationToken);
            return (await HeadWords.DescribeAsync(git, flight.Worktree, flight.Base, $"origin/{BaseBranch(flight)}", reviewed, head, cancellationToken)).Text;
        }
        return $"newer than the review ({CommitRefs.Short(head)} · reviewed {CommitRefs.Short(reviewed)})";
    }

    private static string BehindText(int number, string? words = null) => words is null ? $"#{number} is behind its base" : $"#{number} is behind its base ({words})";

    /// <summary>
    /// The PR's head is not the one the card named. A head moved only by its base or by documentation (.md) changes is re-pinned: the
    /// review's head and marks move to it and the landing goes on with it. Any other change throws, in words (<see cref="HeadWords"/>),
    /// asking for a re-review.
    /// </summary>
    private async Task<PullRequest> RepinMovedHeadAsync(FlightRow flight, PullRequest pr, string head, CancellationToken cancellationToken)
    {
        if (flight.Review is { State: ReviewState.Passed, ReviewedHead: { Length: > 0 } reviewed } && Directory.Exists(flight.Worktree)
            && reviewed.StartsWith(head, StringComparison.OrdinalIgnoreCase))
        {
            await git.RunAsync(["fetch", "--quiet", "origin"], flight.Worktree, cancellationToken);
            var tip = await BaseTip.AskAsync(git, github, flight.Worktree, flight.Base, cancellationToken);
            var words = await HeadWords.DescribeAsync(git, flight.Worktree, flight.Base, tip ?? $"origin/{BaseBranch(flight)}", reviewed, pr.Head, cancellationToken);
            if (tip is not null && words.Repinnable && words.Relation != HeadRelation.Unknown)
            {
                Record(flight.Code, f => f with { Review = f.Review is { } held ? held with { ReviewedHead = pr.Head, StatusState = null } : null });
                await _marks.ApplyAsync(flight.Code, cancellationToken);
                state.CloseCardsAbout(Verbs.FlightTarget(flight.Code), $"{flight.Code}'s head moved by {flight.Base} or by documentation only; its review carries to {CommitRefs.Short(pr.Head)}", PrReady, MergeFailed, PrChecks.NodeMergeRefused);
                return pr;
            }
            // The node starts a review of the new head (HeadMovedAsync): it waits on that.
            throw new MergeBlockedException(MergeRefusals.NodeWait, $"#{pr.Number}'s head is {words.Text}: look again before it lands");
        }
        throw new MergeBlockedException(MergeRefusals.NodeWait, $"#{pr.Number}'s head is newer than the one you reviewed ({CommitRefs.Short(pr.Head)} · reviewed {CommitRefs.Short(head)}): look again before it lands");
    }
}
