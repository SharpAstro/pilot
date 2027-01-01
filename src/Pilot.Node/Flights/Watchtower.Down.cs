using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// How the watchtower stands while it does not run (#2301), the one place that says it: <see cref="DownNow()"/> reads what
/// <see cref="LookAsync"/> would do now, and changes nothing.
/// </summary>
public sealed partial class Watchtower
{
    private const string KeepsNone = "this node keeps no watchtower (--no-watchtower)";

    /// <summary>Called when <see cref="DownNow()"/> comes to say something else, so the node's row is published again; null for none.</summary>
    public Action? DownChanged { get; set; }

    // Starts, resumes and restarts whose process is being started now: counted, as a restart holds a start inside it.
    private int _startsUnderWay;

    private readonly Lock _downLock = new();
    private WatchtowerDown? _saidDown;

    /// <summary>
    /// Null while it runs. It neither waits for a look under way nor takes a start: no card is raised and no outage probe spent, so a page
    /// can ask it as often as it likes.
    /// </summary>
    public WatchtowerDown? DownNow() => DownNow(asked: false);

    // asked: a start is asked for, so whether there is something to watch does not decide it (BringUpAsync).
    private WatchtowerDown? DownNow(bool asked)
    {
        if (!options.Watchtower)
        {
            return new WatchtowerDown { WaitsFor = KeepsNone };
        }
        var row = Current();
        if (row is not null && Live(row))
        {
            return null;
        }
        var now = time.GetUtcNow();
        var ended = Generations().Where(g => g.EndedAt is not null).OrderByDescending(g => g.EndedAt).FirstOrDefault();
        var down = new WatchtowerDown { Since = ended?.EndedAt, EndedBecause = row?.EndedBecause ?? ended?.EndedBecause };
        // A background one is started by a process of its own: until the listing shows it, it is still coming up.
        var coming = Streams is null && (StartInFlight() || row is not null && row.Id == _wokeIn && now - _wokeAt < ShowUpGrace);
        if (Volatile.Read(ref _startsUnderWay) > 0 || coming)
        {
            return down with { Starting = true };
        }
        var when = WhenItStarts(row, down, now, asked);
        return Gate.Reboot?.Held is null ? when with { MessageStarts = true } : when;
    }

    // In the order of LookAsync, so that what is said is what the next looks do.
    private WatchtowerDown WhenItStarts(SessionRow? row, WatchtowerDown down, DateTimeOffset now, bool asked)
    {
        if (Gate.Reboot?.Held is { } reboot)
        {
            return HeldBy(reboot, down, now);
        }
        if (_parked && Version == _parkedVersion && _parkedOpen.All(state.Cards(openOnly: true).Select(c => c.Id).Contains))
        {
            return down with { WaitsFor = $"it failed to start {_failures} times, so the node tries again only after a new release or once a card is closed" };
        }
        if (row is not null && Owing(row) is not null)
        {
            return Due(down, null, now);
        }
        var unasked = Streams is null ? null : StreamToResume(row);
        // On a changed brief it is not resumed, but the fresh one in its place waits on the same hold as a resume would.
        var resumes = unasked is not null && IsBriefCurrent;
        if (!asked && !resumes && Keeping() is null)
        {
            return down with { WaitsFor = "there is nothing to watch, and the node starts it when there is (a flight, a job or a ring)" };
        }
        if (row is { ApiError: not null })
        {
            return row.ApiErrorResetsAt is not { } resets ? down with { WaitsFor = "the API stopped it with no time it clears, and its card starts a fresh one" }
                : now < resets + ResetMargin ? down with { StartsAt = resets + ResetMargin }
                : NextLookOf(down, now);
        }
        if (!resumes && _startedAt is not null && _job is { } unseen && _failCounted != unseen && state.Sessions().All(s => s.Id != unseen))
        {
            // Started and never listed: the next look counts that as a failed start and tries again after the retry time.
            return down with { StartsAt = now + RetryAfter };
        }
        var model = Models.Model(RoleModels.Watchtower);
        if (unasked is not null)
        {
            return Due(down, Gate.WouldHoldComeBack(model), now);
        }
        if (Streams is null && row is { State: SessionState.Ended } && IsBriefCurrent && row.Id != _resumeRefused)
        {
            var untold = HasSomethingToSay(row);
            if (untold && Warm(row, now))
            {
                // A say resumes it in place, which no hold and no retry time keeps back.
                return NextLookOf(down, now);
            }
            if (!untold && JobRecord(row.Id) is { TurnFinished: true })
            {
                return down with { WaitsFor = "its turn is over, and the node starts it again when there is a card to tell it" };
            }
        }
        return Due(down, Gate.WouldHold(Models.StartLimit, model: model), now);
    }

    // The later of the hold's end and the retry time; the next look when neither holds it.
    private WatchtowerDown Due(WatchtowerDown down, StartHeld? hold, DateTimeOffset now)
    {
        if (hold is not null && (hold.Reboot || hold.Resets <= now))
        {
            return HeldBy(hold, down, now);
        }
        if (_nextTry > now && (hold is null || _nextTry > hold.Resets))
        {
            return down with { StartsAt = _nextTry };
        }
        return hold is null ? NextLookOf(down, now) : HeldBy(hold, down, now);
    }

    private WatchtowerDown NextLookOf(WatchtowerDown down, DateTimeOffset now) => down with { StartsAt = now + Interval, NextLook = true };

    /// <summary><paramref name="down"/> with when <paramref name="held"/> lets it go: its end, or in words where it has no clock time (a reboot, an outage of turns).</summary>
    internal static WatchtowerDown HeldBy(StartHeld held, WatchtowerDown down, DateTimeOffset now) =>
        held.Reboot ? down with { WaitsFor = "a reboot was asked for, and the node starts it once that is done or cancelled" }
        : held.Resets <= now ? down with { WaitsFor = held.Say, MessageStarts = true }
        : down with { StartsAt = held.Resets, AtLatest = held.Projected ? true : null, MessageStarts = true };

    // Whether a look would have something to say to it, read without the look that Untold takes.
    private bool HasSomethingToSay(SessionRow row)
    {
        lock (_tellsLock)
        {
            var tells = Tells();
            if (state.Cards(openOnly: true).Any(c => Tellable(c) && c.Kind != RaisedKind && !tells.ContainsKey(c.Id)))
            {
                return true;
            }
        }
        return Wakes?.Pending.Count > 0 || DueRuns(row).Count > 0;
    }

    // Tells the chat page and the node's row when what DownNow says is another thing than it was.
    private void NoteDown()
    {
        var down = DownNow();
        lock (_downLock)
        {
            if (WatchtowerDown.Same(_saidDown, down))
            {
                return;
            }
            _saidDown = down;
        }
        Nudge.Now();
        DownChanged?.Invoke();
    }

    // The release of a look or a start has its own finally: a throw while saying how it stands must not keep the lock for good.
    private void NoteDownAndRelease()
    {
        try
        {
            NoteDown();
        }
        finally
        {
            _one.Release();
        }
    }

    // Held while a process is being started, and let go once it is up or has failed.
    private StartUnderWay UnderWay()
    {
        Interlocked.Increment(ref _startsUnderWay);
        NoteDown();
        return new StartUnderWay(this);
    }

    private sealed class StartUnderWay(Watchtower tower) : IDisposable
    {
        public void Dispose()
        {
            Interlocked.Decrement(ref tower._startsUnderWay);
            tower.NoteDown();
        }
    }
}
