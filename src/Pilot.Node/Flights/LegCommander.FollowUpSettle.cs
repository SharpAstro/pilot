using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

public sealed partial class LegCommander
{
    /// <summary>
    /// A point of the follow-up issue that a later round of the filing flight found made (pilot #1831, tianwen #2755) is ticked there with its row, and once no
    /// line is left the issue is closed and the flight on it withdrawn, so it never flies with nothing to do. Returns the issue still holding the points: the
    /// flight's <see cref="FlightRow.FollowUpIssue"/>, or null once the node closed it (a point left later is filed in a new issue; the settled keys stay recorded
    /// so none is filed again). No GitHub call is made when no captured point is settled. A refused tick, row or close throws <see cref="MergeBlockedException"/>
    /// and the next call retries; a refused withdraw never holds the merge: the flight is held with one card.
    /// </summary>
    private async Task<int?> SettleFollowUpAsync(FlightRow flight, int? number, CancellationToken cancellationToken)
    {
        if (number is not { } issue)
        {
            return number;
        }
        var settled = ReviewFollowUp.SettledKeys(flight.ReviewRounds, flight.FollowUpPoints ?? []);
        if (settled.Count == 0)
        {
            return number;
        }
        string rows;
        bool closed;
        try
        {
            var current = await OffLockAsync(null, () => github.IssueNowAsync(flight.RepoPath, issue, cancellationToken));
            if (current is not { Open: true })
            {
                return number;
            }
            var body = current.Body;
            var fresh = new List<ReviewFollowUp.Settled>();
            var left = 0;
            var boxes = false;
            foreach (var point in settled)
            {
                var ticked = ReviewFollowUp.Tick(body, [$"{flight.Code}:{point.Key}", point.Key]);
                if (ticked.Ticked > 0)
                {
                    fresh.Add(point);
                    body = ticked.Body;
                }
                left = ticked.Left;
                boxes = ticked.HasBoxes;
            }
            string Row(ReviewFollowUp.Settled p)
            {
                var round = $"(round {p.Round.ToString(CultureInfo.InvariantCulture)})";
                var said = p.Where.Replace("|", "\\|");
                return $"| {flight.Code}:{p.Key} | {p.Answer} | {(said.Length > 0 ? said + " " : "")}{round} |";
            }
            const string Head = "| Point | Answer | Where or why |\n|---|---|---|";
            rows = Head + "\n" + string.Join('\n', settled.Select(Row));
            if (fresh.Count > 0)
            {
                var heading = $"## Settled by {flight.Code}'s later review rounds";
                var trimmed = body.TrimEnd();
                var lastLine = trimmed[(trimmed.LastIndexOf('\n') + 1)..];
                // A second batch goes under the table the first one wrote, not under a second heading.
                var written = trimmed.Contains(heading, StringComparison.Ordinal) && lastLine.StartsWith('|')
                    ? $"{trimmed}\n{string.Join('\n', fresh.Select(Row))}\n"
                    : $"{trimmed}\n\n{heading}\n\n{Head}\n{string.Join('\n', fresh.Select(Row))}\n";
                await OffLockAsync(null, () => github.EditIssueBodyAsync(flight.RepoPath, issue, written, cancellationToken));
            }
            closed = boxes && left == 0;
            if (closed)
            {
                await OffLockAsync(null, () => github.CloseIssueAsync(flight.RepoPath, issue, $"Every point this issue held was settled by {flight.Code}'s later review rounds:\n\n{rows}", cancellationToken));
            }
        }
        catch (Exception ex) when (ex is FlightException or IOException or InvalidOperationException)
        {
            throw new MergeBlockedException(MergeRefusals.Unclassified,
                $"{flight.Code} settled points its follow-up issue #{issue} holds, and the issue could not be ticked or closed, so it does not merge: {ex.Message}");
        }
        if (!closed)
        {
            return number;
        }
        var onIssue = flight.FollowUpFlight;
        // A later fresh point files a new issue and flight: the settled keys stay in FollowUpPoints, so none is filed again.
        Record(flight.Code, f => f with { FollowUpIssue = null, FollowUpFlight = null });
        await WithdrawSettledFlightAsync(flight, onIssue, issue, settled[^1].Round, rows, cancellationToken);
        return null;
    }

    /// <summary>The flight on a closed follow-up issue goes through the node's own withdraw; one with work is refused, and held with the card the closed-issue sweep would have raised.</summary>
    private async Task WithdrawSettledFlightAsync(FlightRow filing, string? code, int issue, int round, string rows, CancellationToken cancellationToken)
    {
        if (code is null || state.Flights().FirstOrDefault(f => f.Code == code) is not { State: not FlightState.Landed } onIssue)
        {
            return;
        }
        var why = $"its issue #{issue} was closed by the node: every point was settled by {filing.Code}'s round {round.ToString(CultureInfo.InvariantCulture)}, so it has nothing to do";
        string? refused = null;
        try
        {
            var result = await OffLockAsync(null, () => flights.RunAsync(new CommandRequest { Verb = Verbs.WithdrawFlight, Target = Verbs.FlightTarget(code), Args = [why], Who = "node" }, cancellationToken).ToEndAsync(cancellationToken));
            if (!result.Ok)
            {
                refused = result.Error ?? "refused";
            }
        }
        catch (FlightException ex)
        {
            refused = ex.Message;
        }
        if (refused is not null)
        {
            await ClosedIssueHold.HoldClosedByNodeAsync(state, github, time, state.Flights().FirstOrDefault(f => f.Code == code) ?? onIssue, filing.Code, round, rows, refused, cancellationToken);
        }
    }
}
