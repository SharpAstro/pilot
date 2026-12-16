using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// A grounded flight's live sessions (#962). Before, a hold stopped nothing: a worker went on with its turn, and a reviewer or planner
/// worked on to a report the hold refused, its tokens spent twice. Now each live session of a held flight is told at once that it is
/// grounded and given <see cref="GroundGrace"/> to finish the edit it is on and commit it; then the node ends it, as <c>pilot session
/// end</c> does (its jobs cancelled, the ground's reason in the ledger). What it ended is wound down for good (<see cref="WindDown"/>), so no
/// tell resumes it. On the release the node starts afresh what the ground ended (the leg's worker, validator, the flight's planner or
/// reviewer), and a session that was told but not yet ended is told it may carry on.
/// </summary>
public sealed partial class LegWatch
{
    /// <summary>How long a grounded flight's live sessions have to finish the edit they are on and commit it before the node ends them.</summary>
    public TimeSpan GroundGrace { get; init; } = LabelHold.Grace;

    /// <summary>The kind of the Handled card that says the node ended a grounded flight's sessions at the end of the grace.</summary>
    public const string GroundedSessionsEnded = "grounded-sessions-ended";

    // By session row: the flight and the hold (by its start) it was told of; and what the node ended for a hold, by the flight it was of.
    private readonly Dictionary<string, (string Flight, DateTimeOffset Since)> _groundTold = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _groundEnded = new(StringComparer.Ordinal);

    // The ended sessions a release was acted on for, once each: a role started afresh is a new row, and the old one stays ended.
    private readonly HashSet<string> _groundAfresh = new(StringComparer.Ordinal);

    private async Task LookAtGroundedAsync(SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var flight in state.Flights().Where(f => f.State != FlightState.Landed))
        {
            if (flight.OnHold is not { } hold)
            {
                continue;
            }
            var ends = hold.Since + GroundGrace;
            var ended = new List<SessionRow>();
            foreach (var row in sessions.Where(s => LiveOf(s, flight.Code)))
            {
                if (now < ends)
                {
                    if (!_groundTold.TryGetValue(row.Id, out var told) || told.Since != hold.Since)
                    {
                        _groundTold[row.Id] = (flight.Code, hold.Since);
                        await SayAsync(row.Id, GroundedTell(flight.Code, hold, ends), cancellationToken);
                    }
                    continue;
                }
                // A stop tried is not tried again before the stop grace, as for a done leg's worker.
                if (_duplicateTried.TryGetValue(row.Id, out var tried) && now - tried < StopGrace)
                {
                    continue;
                }
                _duplicateTried[row.Id] = now;
                if (await EndGroundedAsync(row, flight.Code, hold, cancellationToken))
                {
                    ended.Add(row);
                }
            }
            if (ended.Count > 0)
            {
                var names = string.Join(", ", ended.Select(r => $"{r.Name} ({r.Id})"));
                state.RaiseCard(CardBin.Handled, GroundedSessionsEnded, Verbs.FlightTarget(flight.Code), $"{flight.Code}'s sessions were ended: it is grounded",
                    $"{names} had {Minutes(GroundGrace)} to finish and commit after {flight.Code} was grounded by {hold.By} ({hold.Reason}), and the node ended "
                    + $"{(ended.Count == 1 ? "it" : "them")} at the end of the grace; their commits stay in the plane. `mcp__pilot__flight_unground {flight.Code}` starts afresh what was ended.",
                    summary: $"{flight.Code} is grounded, so the node ended its sessions once their grace was over. Nothing to do; ungrounding it starts them afresh.");
            }
        }
        await LookAtReleasedAsync(sessions, now, cancellationToken);
    }

    /// <summary>
    /// A session of the flight the ground ends: one the node started (a background session, not the watchtower), live, of the flight by its row.
    /// </summary>
    private static bool LiveOf(SessionRow row, string code) =>
        row is { Kind: SessionKind.Background, Gone: false, Archived: false } && row.Role != SessionRole.Watchtower
        && row.State is SessionState.Working or SessionState.Waiting or SessionState.Idle
        && string.Equals(row.Flight, code, StringComparison.OrdinalIgnoreCase);

    /// <summary>What a live session of a grounded flight is told: what the hold is, what it may still do, and when it is ended.</summary>
    internal string GroundedTell(string code, FlightOnHold hold, DateTimeOffset ends) =>
        $"{code} is grounded by {hold.By}: {hold.Reason}. Finish the edit you are on and commit it, so nothing is lost, then stop and start nothing new: "
        + $"a push, a PR, a plan or a review's verdict is refused while it is grounded. The node ends this session at {ends.ToLocalTime():HH:mm} "
        + $"({Minutes(GroundGrace)} after the ground); when {code} is ungrounded, a fresh session takes the work up from your commits.";

    private static string Minutes(TimeSpan span) => span.TotalMinutes == 1 ? "a minute" : $"{span.TotalMinutes:0} minutes";

    /// <summary>Ends a session of a grounded flight through the node's own end-session path; whether it is ended (or was already).</summary>
    private async Task<bool> EndGroundedAsync(SessionRow row, string code, FlightOnHold hold, CancellationToken cancellationToken)
    {
        var reason = $"{SessionEndReasons.Grounded}: {code} was grounded by {hold.By} ({hold.Reason}) and the grace to finish and commit was over";
        var request = new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(row.Id), Args = [reason], Who = Who };
        CommandResult result;
        try
        {
            result = await run(request, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            result = state.Complete(request, ex.Message);
        }
        // A session that ended between the look and the stop is done, not unconfirmed.
        var ended = result.Ok || state.Sessions().FirstOrDefault(r => r.Id == row.Id) is not { State: SessionState.Working or SessionState.Waiting or SessionState.Idle };
        if (!ended)
        {
            Sessions.SessionMessenger.RaiseStopUnconfirmed(state, row, $"{row.Name} ({row.Id}) is a session of the grounded {code} and could not be stopped: {result.Error}. Not confirmed: the session may still run.",
                "end-session by the node", reason);
            return false;
        }
        _groundEnded[row.Id] = code;
        _groundTold.Remove(row.Id);
        return true;
    }

    /// <summary>Whether the node ended <paramref name="row"/> for a ground: this watch did, or the ledger says so (across a node restart).</summary>
    private bool EndedByGround(SessionRow row) =>
        _groundEnded.ContainsKey(row.Id) || WindDown.Grounded(Ledger?.Find([row.SessionId, row.Id, .. row.EarlierSessionIds ?? []]));

    /// <summary>
    /// A released flight: what the ground ended is started afresh, each once (the leg's worker or ticker, its validator, the flight's planner
    /// or reviewer, while it is still that role's current one), and a session told of the ground and not ended is told it may carry on.
    /// </summary>
    private async Task LookAtReleasedAsync(SessionRow[] sessions, DateTimeOffset now, CancellationToken cancellationToken)
    {
        foreach (var (id, (code, _)) in _groundTold.ToArray())
        {
            if (HeldOrGone(code))
            {
                continue;
            }
            _groundTold.Remove(id);
            // Told to carry on counts as a wake: the idle grace runs from it, so it is not nudged on top of it in the same look.
            if (sessions.FirstOrDefault(s => s.Id == id) is { } row && LiveOf(row, code)
                && (await SayAsync(id, $"{code} is no longer grounded: carry on with your work from where you stopped.", cancellationToken)).Ok)
            {
                _wokenAt[id] = now;
            }
        }
        foreach (var flight in state.Flights().Where(f => f is { OnHold: null, State: not FlightState.Landed }))
        {
            var ended = sessions.Where(s => string.Equals(s.Flight, flight.Code, StringComparison.OrdinalIgnoreCase) && !_groundAfresh.Contains(s.Id) && EndedByGround(s)).ToArray();
            if (ended.Length == 0)
            {
                continue;
            }
            foreach (var row in ended)
            {
                _groundAfresh.Add(row.Id);
                _groundEnded.Remove(row.Id);
            }
            var ids = ended.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var leg in state.Legs(flight.Code))
            {
                if (leg.State == LegState.Flying && (ids.Contains(leg.WorkerJob ?? "") || ids.Contains(leg.TickerJob ?? "")))
                {
                    await AfreshAsync(flight.Code, $"{Name(leg)}'s worker", token => RestartWorker(flight.Code, leg.Name, token), cancellationToken);
                }
                else if (leg.ValidatorJob is { } validator && ids.Contains(validator))
                {
                    await AfreshAsync(flight.Code, $"{Name(leg)}'s validator", token => RestartValidator(flight.Code, leg.Name, token), cancellationToken);
                }
            }
            // The planner is the flight's newest planner row, as the planner look reads it, and only while the flight has no legs yet.
            if (sessions.Where(s => s.Role == SessionRole.Planner && string.Equals(s.Flight, flight.Code, StringComparison.OrdinalIgnoreCase)).MaxBy(s => s.StartedAt) is { } planner
                && ids.Contains(planner.Id) && flight.State == FlightState.Flying && state.Legs(flight.Code).Length == 0)
            {
                await AfreshAsync(flight.Code, $"{flight.Code}'s planner", token => RestartPlanner(flight.Code, token), cancellationToken);
            }
            if (flight.Review is { State: ReviewState.Reviewing, ReviewerJob: { } reviewer } && ids.Contains(reviewer))
            {
                await AfreshAsync(flight.Code, $"{flight.Code}'s reviewer", async token =>
                {
                    var restarted = await run(new CommandRequest { Verb = Verbs.StartReview, Target = Verbs.FlightTarget(flight.Code), Who = Who }, token);
                    if (!restarted.Ok)
                    {
                        throw new InvalidOperationException(restarted.Error);
                    }
                }, cancellationToken);
            }
        }
    }

    private bool HeldOrGone(string code) =>
        state.Flights().FirstOrDefault(f => string.Equals(f.Code, code, StringComparison.OrdinalIgnoreCase)) is not { OnHold: null, State: not FlightState.Landed };

    /// <summary>One start afresh after a release; a refusal is written to the log, and the stall's own ladder takes the role up from there.</summary>
    private async Task AfreshAsync(string code, string what, Func<CancellationToken, Task> start, CancellationToken cancellationToken)
    {
        try
        {
            await start(cancellationToken);
        }
        catch (Exception ex) when (ex is FlightException or InvalidOperationException or IOException)
        {
            await Error.WriteLineAsync($"leg watch: {what} was not started afresh after {code}'s release: {ex.Message}");
        }
    }
}
