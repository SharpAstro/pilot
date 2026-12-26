using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A flight whose issue someone else closed (another PR, a person) is held at its next step (pilot #1442). SE1's PIL1403 kept four legs
/// planned, and rang the owner to start them, after the hand PR #1404 had closed its issue: its legs would have written a second fix beside
/// the merged one. The repo watch's open-issue read finds the issue missing; one read of the issue confirms that it is closed and says what
/// closed it; the flight goes on hold, the cards that offer its next step close, and a For-you card offers to withdraw it or keep it flying
/// (an issue closed by mistake, or work of its own). The card is the record: once it is answered, or the hold lifted by hand, the flight is
/// not held again for the same closing. An issue reopened while the card is open lifts this hold and closes the card, once one read of the issue
/// confirms it: the list may be another node's read, and a flight goes on by what this node reads itself.
/// </summary>
internal static class ClosedIssueHold
{
    public const string Kind = "flight-issue-closed";

    /// <summary>Who the hold names, which tells it from the owner's and a label's: only this one is lifted when the issue reopens.</summary>
    public const string By = "the node";

    /// <summary>The outcome a card is closed with when its issue reopened: with <see cref="NotHeld"/>, a closing that does not count as dealt with.</summary>
    public const string Reopened = "its issue was reopened";

    /// <summary>The outcome of a card whose flight landed or was held another way while its issue was read: the hold never went on.</summary>
    public const string NotHeld = "not held: the flight landed or was put on hold meanwhile";

    /// <summary>
    /// The most issues the repo watch's open-issue read lists (<c>gh issue list --limit 500</c>): a list that long may leave open issues out,
    /// so nothing is concluded from an issue missing from it.
    /// </summary>
    public const int ReadLimit = 500;

    /// <summary>
    /// Looks at the GitHub flights of one repo against its open issues (<paramref name="openIssues"/>, the repo watch's read this pass) and its
    /// open PRs (<paramref name="openPrs"/>; null when that read failed). Never throws for GitHub: a read that fails leaves the flight as it is
    /// for the next pass.
    /// </summary>
    public static async Task SweepAsync(NodeState state, IGitHub github, TimeProvider time, string repoPath, IEnumerable<FlightRow> flights,
        IReadOnlyCollection<int> openIssues, IReadOnlyCollection<int>? openPrs, CancellationToken cancellationToken)
    {
        if (openIssues.Count >= ReadLimit)
        {
            return;
        }
        foreach (var listed in flights.Where(f => f.State != FlightState.Landed && f.Tracker == TrackerKind.GitHub && f.Issue > 0))
        {
            var flight = state.Flights().FirstOrDefault(f => f.Code == listed.Code) ?? listed;
            // A flight folded into another is retired when that one lands, whose PR may close this issue too: that closing is expected.
            if (flight.State == FlightState.Landed || flight.FoldedInto is not null)
            {
                continue;
            }
            var target = Verbs.FlightTarget(flight.Code);
            var mine = state.Cards(openOnly: false).Where(c => c.Kind == Kind && c.Subject == target && c.Title.Contains(flight.Item.Noun, StringComparison.Ordinal)).ToArray();
            var open = mine.FirstOrDefault(c => c.State == CardState.Open);
            if (openIssues.Contains(flight.Issue))
            {
                if (open is not null && await IsOpenAsync(github, repoPath, flight.Issue, cancellationToken))
                {
                    state.UpdateFlight(flight.Code, f => f.OnHold is { By: By } ? f with { OnHold = null, OffHoldAt = time.GetUtcNow() } : null);
                    state.CloseCardsAbout(target, Reopened, Kind);
                }
                continue;
            }
            if (open is not null)
            {
                // Its hold lifted by hand (unground) while the card was open: kept flying, and the closed card is the record of it.
                if (flight.OnHold is null)
                {
                    state.CloseCardsAbout(target, "kept flying: its hold was lifted", Kind);
                }
                continue;
            }
            // Dealt with already (answered, or its hold lifted): never held again for it. A card closed on a reopen, or whose hold never went on, does not count.
            if (mine.Any(c => c.Outcome is not { } outcome || !(outcome.StartsWith(Reopened, StringComparison.Ordinal) || outcome.StartsWith(NotHeld, StringComparison.Ordinal))))
            {
                continue;
            }
            // On hold already for another reason: looked at again once that hold lifts.
            if (flight.OnHold is not null)
            {
                continue;
            }
            // Its own PR is no longer open (merged or closed): what closed the issue is its landing's or the PR watch's business, not this.
            if (flight.PullRequest is { } pr && (openPrs is null || !openPrs.Contains(pr)))
            {
                continue;
            }
            IssueClosure? closure;
            try
            {
                closure = await github.IssueClosureAsync(repoPath, flight.Issue, cancellationToken);
            }
            catch (FlightException)
            {
                continue;
            }
            if (closure is not { Closed: true } || (flight.PullRequest is { } own && closure.ClosedBy.Any(c => c.Number == own && SameRepo(c, flight))))
            {
                continue;
            }
            // #2167: the PR the flight waits for, or waited for until its merge was seen, closed it: the flight's nothing-to-plan card says so.
            if (flight.PlannerAsks is { Answer: null, FixPr: { } fix } && closure.ClosedBy.Any(c => c.Number == fix.Number && SameRepo(c, flight)))
            {
                continue;
            }
            await HoldAsync(state, github, time, flight, closure, cancellationToken);
        }
    }

    // Whether GitHub says now that the issue is open. No answer is no reason to lift a hold: the next pass asks again.
    private static async Task<bool> IsOpenAsync(IGitHub github, string repoPath, int issue, CancellationToken cancellationToken)
    {
        try
        {
            return await github.IssueClosureAsync(repoPath, issue, cancellationToken) is { Closed: false };
        }
        catch (FlightException)
        {
            return false;
        }
    }

    private static Task HoldAsync(NodeState state, IGitHub github, TimeProvider time, FlightRow flight, IssueClosure closure, CancellationToken cancellationToken)
    {
        var closedBy = closure.ClosedBy.Count == 0
            ? "by hand"
            : "by " + JoinAnd(closure.ClosedBy.Select(c => SameRepo(c, flight) ? $"#{c.Number}" : $"{c.Owner}/{c.Name}#{c.Number}").ToArray());
        var how = closure.Reason switch
        {
            "NOT_PLANNED" => " as not planned",
            "DUPLICATE" => " as a duplicate",
            _ => "",
        };
        return HoldCoreAsync(state, github, time, flight, $"its {flight.Item.Noun} was closed {closedBy}",
            $"{flight.Item.Noun} was closed on GitHub {closedBy}{how}, not by a PR of {flight.Code}'s.", null, cancellationToken);
    }

    /// <summary>
    /// The node closed the issue of <paramref name="flight"/> itself (pilot #1831: every point of a follow-up issue was settled by its filing flight's later
    /// rounds) and the flight on it has work, so withdrawing it was refused (<paramref name="found"/>, what the refusal found): held with one card, which
    /// the sweep finds as its own, so it raises no second one for the same closing. Withdrawing is not offered, it was refused.
    /// </summary>
    public static Task HoldClosedByNodeAsync(NodeState state, IGitHub github, TimeProvider time, FlightRow flight, string filing, int round, string rows, string found, CancellationToken cancellationToken) =>
        HoldCoreAsync(state, github, time, flight, $"its {flight.Item.Noun} was closed by the node, every point settled by {filing}'s later rounds",
            $"The node closed {flight.Item.Noun} on GitHub after {filing}'s round {round} found every point it held made. The rows it closed it with:\n{rows}\n{flight.Code} has work of its own ({found}), so it was not withdrawn.",
            "Keep it flying if its work is still wanted, or close its PR and end it by hand.", cancellationToken);

    private static async Task HoldCoreAsync(NodeState state, IGitHub github, TimeProvider time, FlightRow flight, string why, string happened, string? nodeNote, CancellationToken cancellationToken)
    {
        var code = flight.Code;
        var target = Verbs.FlightTarget(code);
        // Withdraw is offered only where it is taken: a flight with a PR or a leg begun has work, which withdraw refuses.
        var begun = flight.PullRequest is not null || state.Legs(code).Any(l => l.State != LegState.Planned);
        List<CardChoice> choices = begun || nodeNote is not null ? [] : [new CardChoice { Label = $"Withdraw {code}", Verb = Verbs.WithdrawFlight, Target = target, Args = [why] }];
        choices.Add(new CardChoice { Label = $"Keep {code} flying", Verb = Verbs.Unground, Target = target, Args = [$"kept flying although {why}"] });
        // Raised before the hold goes on: a card about a held flight has the hold's words put on its title, which here would say the title twice.
        state.RaiseCard(CardBin.ForYou, Kind, target, $"{code} is held: {why}",
            $"{happened} The node holds {code} at its next step, so a second fix is not written beside the one that closed it: nothing new starts for it. "
            + LabelHold.RunningNote
            + (nodeNote is not null ? " " + nodeNote : begun
                ? $" {code} has work of its own ({(flight.PullRequest is { } pr ? $"PR #{pr}" : "a leg begun")}), so withdrawing it is refused: keep it flying, or close its PR and end it by hand."
                : $" Withdraw it, or keep it flying if the issue was closed by mistake or {code} still has work the closing did not do."),
            choices);
        var hold = new FlightOnHold { Reason = why, Since = time.GetUtcNow(), By = By };
        var held = state.UpdateFlight(code, f => f.State != FlightState.Landed && f.OnHold is null ? f with { OnHold = hold } : null);
        if (held is null)
        {
            // It landed or was put on hold while the issue was read: not this hold's, so neither is the card.
            state.CloseCardsAbout(target, NotHeld, Kind);
            return;
        }
        var (took, problem) = await LabelHold.LetGoOfMergeAsync(github, held, cancellationToken);
        state.RemoveMerge(code);
        state.UpdateFlight(code, f => f.MergeWhenGreen is null ? f : f with { MergeWhenGreen = null });
        // Its plan and start cards close with the hold: they offer a step that would write a second fix.
        state.CloseCardsAbout(target, $"{code} is on hold: {why}", LegCommander.PrReady, LegCommander.MergeFailed, PrChecks.NodeMergeRefused, LegCommander.NextStepKind, LegCommander.PlannedKind);
        state.CloseCardsAbout(target, "on hold", LegCommander.OnHoldKind);
        state.RaiseCard(CardBin.Handled, LegCommander.OnHoldKind, target, $"{code} is on hold by {By}: {why}",
            $"The node starts nothing for {code} and takes no outward step until it is released (`mcp__pilot__flight_unground {code}`, or Keep {code} flying on its card). "
            + LabelHold.RunningNote
            + (took.Count > 0 ? $" {string.Join(", ", took)}." : "")
            + (problem is not null ? $" {problem}." : ""));
    }

    private static bool SameRepo(IssueCloser closer, FlightRow flight) => string.Equals(closer.Name, flight.Repo, StringComparison.OrdinalIgnoreCase);

    private static string JoinAnd(string[] parts) => parts.Length switch
    {
        0 => "",
        1 => parts[0],
        _ => string.Join(", ", parts[..^1]) + " and " + parts[^1],
    };
}
