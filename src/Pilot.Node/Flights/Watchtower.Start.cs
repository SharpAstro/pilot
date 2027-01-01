using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>A start of the watchtower that is asked for (#2301): by a message to it, or by <c>pilot watchtower start</c>.</summary>
public sealed partial class Watchtower
{
    /// <summary>
    /// The watchtower after <see cref="BringUpAsync"/>: the session a message goes to, or null with the words why not in
    /// <see cref="Error"/>. Null in both is one still coming up, which has no session to say it to yet (<see cref="NotRunningWords"/>).
    /// </summary>
    /// <param name="Way">What was done where it is worth saying: it ran already, or a start under way was joined.</param>
    public sealed record BroughtUp(string? Target, string? Error = null, string? Way = null);

    /// <summary>How the watchtower stands while it does not run, in words.</summary>
    public string NotRunningWords() =>
        options.Watchtower && DownNow() is { } down ? WatchtowerWords.Down(down, time.GetUtcNow()) : KeepsNone;

    /// <summary>
    /// The watchtower, started where it does not run: on <c>--resume</c> of its conversation, or a fresh one when the brief changed or there
    /// is none. One start at a time with the look. It is released before a message is said to it, as the say takes the stream's lock.
    /// </summary>
    /// <param name="persons">
    /// The person's own start, as the button is: nothing holds it but a reboot that was asked for, and it clears the failures and the
    /// parking. Anybody else's is held as the node's own start is.
    /// </param>
    public async Task<BroughtUp> BringUpAsync(bool persons, string why, CancellationToken cancellationToken)
    {
        if (!options.Watchtower)
        {
            // It starts none; one there is all the same is still said to.
            return Current() is { } kept && (Live(kept) || kept.State == SessionState.Ended)
                ? new BroughtUp(Verbs.SessionTarget(kept.Id))
                : new BroughtUp(null, KeepsNone);
        }
        await _one.WaitAsync(cancellationToken);
        try
        {
            CloseStoredStreamRows();
            var now = time.GetUtcNow();
            var row = Current();
            if (row is not null && Live(row))
            {
                return new BroughtUp(Verbs.SessionTarget(row.Id), Way: $"the watchtower runs already ({row.Id}): nothing was started");
            }
            if (StartInFlight())
            {
                return new BroughtUp(null, Way: JoinedWay);
            }
            if (Gate.Reboot?.Held is not null)
            {
                return new BroughtUp(null, NotRunningWords());
            }
            var owed = row is not null && Owing(row) is not null;
            var unasked = Streams is null ? null : StreamToResume(row);
            if (persons)
            {
                ClearFailures();
                _transientWhy = null;
            }
            else if (IsOwnStartHeld(row, owed, unasked, now))
            {
                return new BroughtUp(null, WatchtowerWords.Down(DownNow(asked: true) ?? new WatchtowerDown(), now));
            }
            if (unasked is not null && IsBriefCurrent)
            {
                return await ResumeForAsync(unasked with { KeepsModel = owed }, why, now, cancellationToken);
            }
            if (Streams is null && row is { State: SessionState.Ended } && IsBriefCurrent && row.Id != _resumeRefused)
            {
                // A background one is resumed by the say itself.
                return new BroughtUp(Verbs.SessionTarget(row.Id), Way: "its session has ended, and the next message to it resumes it");
            }
            _adopted = true;
            if (!await StartAsync(why, cancellationToken))
            {
                return new BroughtUp(null, $"the watchtower did not start: {_failReason ?? "its card says why"}; {NotRunningWords()}");
            }
            // A background one has no session until the listing shows it.
            return Streams is not null && _job is { } job ? new BroughtUp(Verbs.SessionTarget(job)) : new BroughtUp(null, Way: "a watchtower is starting");
        }
        finally
        {
            NoteDown();
            _one.Release();
        }
    }

    // Whether the look would not start it now: the parking, the retry time, and the hold its own start would have.
    private bool IsOwnStartHeld(SessionRow? row, bool owed, StreamResume? unasked, DateTimeOffset now)
    {
        if ((_parked && !ParkedChanged()) || now < _nextTry)
        {
            return true;
        }
        // A restart that is still to be made tells it nothing, so no usage limit holds it (RetryRestartAsync).
        if (owed)
        {
            return false;
        }
        if (row is { ApiError: not null } && (row.ApiErrorResetsAt is not { } resets || now < resets + ResetMargin))
        {
            return true;
        }
        return unasked is not null
            ? HoldsComeBack()
            : Gate.Hold(WatchtowerGateKey, Models.StartLimit, Models.WeekLimit, Waits, Verbs.WatchtowerTarget, "The watchtower waits to start", model: Models.Model(RoleModels.Watchtower));
    }

    private async Task<BroughtUp> ResumeForAsync(StreamResume plan, string why, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            await _streamGate.WaitAsync(cancellationToken);
            try
            {
                await ResumeLockedAsync(plan, why, cancellationToken);
            }
            finally
            {
                _streamGate.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            _nextTry = now + RetryAfter;
            if (!NoteFailure(ex.Message))
            {
                RaiseDown("The watchtower could not be resumed", ex.Message);
            }
            return new BroughtUp(null, $"the watchtower did not start: {ex.Message}; {NotRunningWords()}");
        }
        _startedAt = now;
        _resumedAfter = null;
        await Error.WriteLineAsync($"watchtower: resumed the stream session {plan.RowId}: {why}");
        state.CloseCardsAbout(Verbs.WatchtowerTarget, "it runs again", Down);
        Gate.Taken(WatchtowerGateKey);
        return new BroughtUp(Verbs.SessionTarget(plan.RowId));
    }
}
