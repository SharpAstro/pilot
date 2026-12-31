using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Keeps each working flight's doing line current by itself (pilot #1854), within a fixed cost limit. Like <see cref="SummaryFollower"/> it is a
/// timer on the node's clock, one look that outlives a throw, and a step a test can call; it never spins.
/// <list type="bullet">
/// <item>Nothing is asked with no client attached, during a usage hold, or when <see cref="PerHour"/> is 0 (which also takes the kept lines away).</item>
/// <item>A flight is worked on while it is not landed, folded, moved or on hold and a leg of it flies or a planner, worker, reviewer or fixer session of it
/// works or waits, or is idle only until a job of its own (queued or running) wakes it, so the line does not blink off at every such wait. The line of any other
/// flight is taken off with no call: nothing is being done there, and its place already says why it waits. Its gap still holds when work starts again.</item>
/// <item>A change of the flight's steps is asked for after <see cref="Quiet"/> without a further change and at most once per <see cref="StepGap"/> per flight;
/// a change of the transcript alone at most once per <see cref="TalkGap"/>. A flight whose kept fingerprints still match is not asked, also after a restart.</item>
/// <item>At most <see cref="PerHour"/> calls in any hour on the node; the flight whose line is oldest first (one with none before all), so the cap starves none.
/// One call at a time. A failed call counts, and waits for its gap: it is never retried at once.</item>
/// </list>
/// </summary>
public sealed class DoingFollower(NodeState state, DoingLines lines, TimeProvider time) : BackgroundService
{
    /// <summary>How long a flight's steps must hold still before its line is asked for again.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromSeconds(30);

    /// <summary>The least time between two asks for one flight when its steps changed.</summary>
    public static readonly TimeSpan StepGap = TimeSpan.FromMinutes(5);

    /// <summary>The least time between two asks for one flight when only its transcript changed.</summary>
    public static readonly TimeSpan TalkGap = TimeSpan.FromMinutes(15);

    /// <summary>The window the per-hour cap counts over.</summary>
    public static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    /// <summary>How often it looks at the node: a timer on the node's clock, never a spin.</summary>
    public static readonly TimeSpan Look = TimeSpan.FromSeconds(5);

    /// <summary>The most calls in any hour (the <c>doing-lines-per-hour</c> setting, read at every look so a change is in force at once); 20 unless the node wires its settings.</summary>
    public Func<int> PerHour { get; set; } = () => 20;

    /// <summary>Whether a usage hold is open (sessions cannot take turns, or an account limit is on); nothing is asked while it is.</summary>
    public Func<bool> Held { get; set; } = () => false;

    /// <summary>Where this says what it would have said on stderr: the node's log; nothing for one built without.</summary>
    public TextWriter Error { get; set; } = TextWriter.Null;

    private readonly Dictionary<string, (string Steps, DateTimeOffset Since)> _stepsSeen = new(StringComparer.OrdinalIgnoreCase);
    // When each flight was last asked for. Kept when its line is taken off, so a flight that is picked up again still waits for its gap; dropped once the node has no such flight.
    private readonly Dictionary<string, DateTimeOffset> _lastAsk = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<DateTimeOffset> _calls = new();
    private bool _seeded;
    private int _busy;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Look, time, stopping);
                await LookAsync(stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }

    /// <summary>One look that outlives anything the step throws (the model, a transcript read, a state call): the follower runs for the node's whole lifetime. The failure goes to the log and the next look goes on.</summary>
    public async Task LookAsync(CancellationToken cancellationToken)
    {
        try
        {
            await StepAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await Error.WriteLineAsync($"doing follower: one look failed, looking again: {ex.Message}");
        }
    }

    /// <summary>Whether flight <paramref name="flight"/> is being worked on: see the class summary.</summary>
    public static bool Working(FlightRow flight, IReadOnlyList<LegRow> legs, IEnumerable<SessionRow> sessions, IEnumerable<JobRow> jobs)
    {
        if (flight.State == FlightState.Landed || flight.FoldedInto is not null || flight.MovedTo is not null || flight.OnHold is not null)
        {
            return false;
        }
        if (legs.Any(l => string.Equals(l.Flight, flight.Code, StringComparison.Ordinal) && l.State == LegState.Flying))
        {
            return true;
        }
        return sessions.Any(s => string.Equals(s.Flight, flight.Code, StringComparison.OrdinalIgnoreCase) && !s.Archived
            && s.Role is SessionRole.Planner or SessionRole.Worker or SessionRole.Reviewer or SessionRole.Fixer
            && (s.State is SessionState.Working or SessionState.Waiting
                || s.State == SessionState.Idle && OwnsLiveJob(s.Id, jobs)));
    }

    // Beside the lambda, not in it: a lambda in there that captures the session makes a closure for every session looked at.
    private static bool OwnsLiveJob(string session, IEnumerable<JobRow> jobs) =>
        jobs.Any(j => j.State is JobState.Queued or JobState.Running && string.Equals(j.Owner, session, StringComparison.Ordinal));

    /// <summary>One look at the node: takes off the lines nothing works on, and asks for at most one line that is due.</summary>
    public async Task StepAsync(CancellationToken cancellationToken)
    {
        var cap = PerHour();
        var snapshot = state.Snapshot();
        var sessions = state.Sessions();
        var jobs = state.Jobs();
        var now = time.GetUtcNow();

        // A flight nothing works on, or every flight with the lines off, keeps no line; no call is made for that.
        foreach (var flight in snapshot.Flights.Where(f => f.Doing is not null))
        {
            if (cap <= 0 || !Working(flight, snapshot.Legs, sessions, jobs))
            {
                state.UpdateFlight(flight.Code, f => f.Doing is null ? f : f with { Doing = null });
                _stepsSeen.Remove(flight.Code);
            }
        }
        if (cap <= 0 || state.ClientsAttached == 0 || Held())
        {
            // Nobody looks, or sessions cannot take turns: nothing is asked, and a change made now starts its quiet spell when asking is possible.
            _stepsSeen.Clear();
            return;
        }

        if (!_seeded)
        {
            // After a restart the spend ledger is the node's record of what it asked this hour, lines since taken off and refused answers too; a line kept with
            // no entry there counts as one call. They count against the cap, and each flight's gap goes on from its last.
            _seeded = true;
            var booked = lines.CallsSince(now - Hour);
            var asks = booked.Concat(snapshot.Flights
                .Where(f => f.Doing is { } kept && now - kept.At < Hour && !booked.Any(b => string.Equals(b.Flight, f.Code, StringComparison.OrdinalIgnoreCase)))
                .Select(f => (Flight: f.Code, At: f.Doing?.At ?? now)));
            foreach (var (code, at) in asks.OrderBy(a => a.At))
            {
                _calls.Enqueue(at);
                _lastAsk[code] = at;
            }
        }
        while (_calls.Count > 0 && now - _calls.Peek() >= Hour)
        {
            _calls.Dequeue();
        }
        if (_calls.Count >= cap || Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var due = new List<(FlightRow Flight, DateTimeOffset Oldest)>();
            var current = snapshot.Flights.Select(f => f.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var gone in _stepsSeen.Keys.Where(k => !current.Contains(k)).ToList())
            {
                _stepsSeen.Remove(gone);
            }
            foreach (var gone in _lastAsk.Keys.Where(k => !current.Contains(k)).ToList())
            {
                _lastAsk.Remove(gone);
            }
            foreach (var flight in snapshot.Flights.Where(f => Working(f, snapshot.Legs, sessions, jobs)))
            {
                if (lines.Records(flight.Code) is not { } records)
                {
                    continue;
                }
                var last = _lastAsk.TryGetValue(flight.Code, out var asked) ? asked : flight.Doing?.At;
                var steps = records.StepsFingerprint();
                if (flight.Doing?.StepsFingerprint != steps)
                {
                    // The quiet spell is the steps holding still, whatever the gap since the last ask: it starts when they change, not when the gap ends.
                    if (!_stepsSeen.TryGetValue(flight.Code, out var seen) || seen.Steps != steps)
                    {
                        _stepsSeen[flight.Code] = (steps, now);
                        continue;
                    }
                    if (now - seen.Since < Quiet || last is { } l && now - l < StepGap)
                    {
                        continue;
                    }
                }
                else
                {
                    _stepsSeen.Remove(flight.Code);
                    if (flight.Doing?.Fingerprint == records.Fingerprint() || last is { } t && now - t < TalkGap)
                    {
                        continue;
                    }
                }
                due.Add((flight, flight.Doing?.At ?? DateTimeOffset.MinValue));
            }

            if (due.OrderBy(d => d.Oldest).ThenBy(d => d.Flight.Code, StringComparer.Ordinal).FirstOrDefault().Flight is not { } next)
            {
                return;
            }

            // Counted and stamped before the call: a failed call keeps its place in the hour and waits for its gap, never retried at once.
            _calls.Enqueue(now);
            _lastAsk[next.Code] = now;
            var (_, error) = await lines.MakeAsync(next.Code, cancellationToken);
            if (error is not null)
            {
                await Error.WriteLineAsync($"doing follower: no line for {next.Code}: {error}");
            }
        }
        finally
        {
            Interlocked.Exchange(ref _busy, 0);
        }
    }
}
