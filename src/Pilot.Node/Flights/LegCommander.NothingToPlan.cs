using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// <c>nothing-to-plan</c> (#1929): a planner reports that its flight has nothing to plan, with its evidence, instead of reporting blocked.
/// Reporting blocked made the ladder replace the planner each time its session ended; this report is kept on the flight like a question
/// and carried by one card, so nothing replaces the planner until the person answers.
/// </summary>
public sealed partial class LegCommander
{
    /// <summary>The card a planner's nothing-to-plan report rings: Withdraw, Withdraw and close the issue, or Plan again.</summary>
    public const string NothingToPlanKind = "nothing-to-plan";

    /// <summary>The longest a card title keeps of the evidence; the detail holds all of it.</summary>
    private const int NothingToPlanTitleCut = 120;

    /// <summary>
    /// <c>nothing-to-plan flight/&lt;code&gt; [pr=&lt;n&gt; [commit=&lt;sha&gt;]] &lt;evidence…&gt;</c>: returns what the planner is told. Refused with no evidence, on a landed
    /// or held flight, one with a PR or a merged PR and one with legs. With <c>pr=</c> and that PR open the flight waits for it (#2167,
    /// <c>LegCommander.FixPr.cs</c>). Otherwise the report is recorded on the flight, one Ring card is raised (a repeat while it is open names it and
    /// raises none) and the planner's session is ended by the node.
    /// </summary>
    private async Task<string> NothingToPlanAsync(CommandRequest command, CancellationToken cancellationToken)
    {
        var flight = FlightOf(command.Target);
        var (fixPr, fixCommit, evidence) = FixPrArgs(command.Args ?? []);
        if (evidence.Length == 0)
        {
            throw new FlightException($"nothing-to-plan needs the evidence: the commit, PR or code on main that already does {flight.Code}'s issue, as in nothing-to-plan flight/{flight.Code} <evidence>");
        }
        RefuseNothingToPlan(flight);
        if (fixPr is { } number)
        {
            var (waiting, merged) = await WaitForFixPrAsync(command, number, fixCommit, evidence, cancellationToken);
            if (waiting is not null)
            {
                return waiting;
            }
            evidence = merged;
            flight = FlightOf(command.Target);
        }
        var subject = Verbs.FlightTarget(flight.Code);
        if (state.Cards(openOnly: true).FirstOrDefault(c => c.Kind == NothingToPlanKind && c.Subject == subject) is { } open)
        {
            return $"{flight.Code}'s nothing-to-plan is on card {open.Id} already and no card rings again: plan nothing and end your turn, your session ends";
        }

        var rows = LivePlanners(flight);
        var at = time.GetUtcNow();
        // Kept as a question nobody has answered: the ladder leaves the flight alone, and the person's Plan again or Withdraw ends it (#1929).
        state.UpdateFlight(flight.Code, f => f with
        {
            PlannerAsks = new PlannerQuestion { Session = PlannerSessionOf(flight, rows), Question = evidence, At = at, NothingToPlan = true },
        });
        var card = RaiseNothingToPlanCard(flight, evidence, at, issueClosed: false, CardBin.Ring);

        // After the card: the session ends by the node's own word, so the report is never lost with it.
        await EndPlannersAsync(flight, rows, cancellationToken);
        return $"card {card.Id} asks the person what to do with {flight.Code}: plan no leg, say no planned, and end your turn now; your session ends";
    }

    /// <summary>
    /// #2167: the card of a nothing-to-plan report that stands with no card open (an older node's investigator closed it), raised again in For you,
    /// which does not ring. The row is read afresh, and nothing is raised for a report that is answered, waits for a PR or has a card again.
    /// </summary>
    internal async Task RaiseNothingToPlanAgainAsync(string code, CancellationToken cancellationToken)
    {
        var closedAlready = await IssueClosedAlreadyAsync(FlightOf(Verbs.FlightTarget(code)), cancellationToken);
        var flight = FlightOf(Verbs.FlightTarget(code));
        if (flight.PlannerAsks is { NothingToPlan: true, Answer: null } asks && !FlightWaiting.WaitsForFixPr(flight))
        {
            RaiseNothingToPlanCard(flight, asks.Question, asks.At, closedAlready, CardBin.ForYou);
        }
    }

    private async Task<bool> IssueClosedAlreadyAsync(FlightRow flight, CancellationToken cancellationToken) =>
        flight.Tracker == TrackerKind.GitHub && flight.Issue > 0 && await github.IssueClosedAsync(flight.RepoPath, flight.Issue, cancellationToken) == true;

    // The one card of a nothing-to-plan report, from the planner's word or from the merge of the PR the flight waited for (#2167). An issue closed
    // already is not offered to be closed again.
    private CardRow RaiseNothingToPlanCard(FlightRow flight, string evidence, DateTimeOffset at, bool issueClosed, CardBin bin)
    {
        var subject = Verbs.FlightTarget(flight.Code);
        var line = OneLine(evidence);
        var title = $"{flight.Code} has nothing to plan: {(line.Length > NothingToPlanTitleCut ? line[..(NothingToPlanTitleCut - 3)] + "..." : line)}";
        List<CardChoice> choices =
        [
            new CardChoice { Label = $"Withdraw {flight.Code}", Verb = Verbs.WithdrawFlight, Target = subject, Args = [evidence] },
        ];
        if (!issueClosed)
        {
            choices.Add(new CardChoice { Label = $"Withdraw {flight.Code} and close {flight.Item.Display}", Verb = Verbs.WithdrawFlight, Target = subject, Args = [Verbs.CloseIssueArg, evidence] });
        }
        choices.Add(new CardChoice { Label = $"Plan {flight.Code} again", Verb = Verbs.PlanFlight, Target = subject });
        var closed = issueClosed ? $" {flight.Item.Display} is closed already." : "";
        // A planner's words often end with no full stop, and the node's own sentences follow them.
        var said = evidence.TrimEnd() is { } words && words.Length > 0 && !".!?".Contains(words[^1]) ? words + "." : evidence.TrimEnd();
        var closeToo = issueClosed ? "" : " Withdraw and close also closes the issue,";
        return state.RaiseCard(bin, NothingToPlanKind, subject, title,
            $"{flight.Code}'s planner found nothing to plan and says: {said}{closed}",
            choices,
            cause: $"{NothingToPlanKind} {at:O}",
            summary: $"The planner of {flight.Code} says its issue needs no plan: {said}{closed} Withdraw removes the flight,{closeToo} Plan again starts a new planner.");
    }

    // The refusals that hold for every nothing-to-plan: a flight with no work left to plan is the only one.
    private void RefuseNothingToPlan(FlightRow flight)
    {
        if (flight.State == FlightState.Landed)
        {
            throw new FlightException($"{flight.Code} has landed; it has nothing to plan now");
        }
        if (flight.State == FlightState.Held)
        {
            throw new FlightException($"{flight.Code} is held ({FlightWaiting.For(flight)}): it plans nothing until it flies");
        }
        RefuseIfOnHold(flight.Code);
        if (flight.PullRequest is { } pr)
        {
            throw new FlightException($"{flight.Code} has PR #{pr}: it has work, so it has no plan to skip");
        }
        if (flight.MergedPullRequest is { } merged)
        {
            throw new FlightException($"{flight.Code}'s PR #{merged} merged: land the flight");
        }
        if (state.Legs(flight.Code).Length > 0)
        {
            throw new FlightException($"{flight.Code} has legs: nothing-to-plan is for a flight with none; plan what is left or end its legs");
        }
    }

    private List<SessionRow> LivePlanners(FlightRow flight)
    {
        var planner = PlannerName(flight);
        return state.Sessions().Where(s => string.Equals(s.Name, planner, StringComparison.OrdinalIgnoreCase) && !s.Gone
            && s.State is SessionState.Working or SessionState.Waiting or SessionState.Idle && !_plannersEnded.ContainsKey(s.Id)).ToList();
    }

    private string PlannerSessionOf(FlightRow flight, List<SessionRow> rows) =>
        rows.FirstOrDefault()?.Id ?? (_plannerJobs.TryGetValue(flight.Code, out var job) ? job : "none");

    // The node ends the flight's planner: its report is on the flight's record, so nothing is lost with the session.
    private async Task EndPlannersAsync(FlightRow flight, List<SessionRow> rows, CancellationToken cancellationToken)
    {
        var allRows = state.Sessions().ToList();
        var jobs = rows.Select(r => r.Id).Concat(_plannerJobs.TryGetValue(flight.Code, out var started) ? new[] { started } : []).Distinct()
            .SelectMany(j => Sessions.SessionJobs.ToStop(allRows, j)).Distinct(StringComparer.Ordinal).ToList();
        await Sessions.SessionJobs.StopAllQuietlyAsync(workers, jobs, SessionEndReasons.NothingToPlan, "node", cancellationToken);
        foreach (var row in rows)
        {
            _plannersEnded[row.Id] = true;
        }
        _plannerJobs.TryRemove(flight.Code, out _);
        _plannersStarted.TryRemove(flight.Code, out _);
    }
}
