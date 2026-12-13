namespace Pilot.Contracts;

/// <summary>
/// Puts a file written beside its target in the target's place (<c>File.Move</c> with overwrite), as every atomic writer of pilot does, and
/// tries again while Windows refuses the rename because something holds the target open for a moment (Defender, the indexer, a reader): pilot
/// #1250, where DesignStore's single move threw <see cref="UnauthorizedAccessException"/> in a merge-queue run and would throw a design update
/// on a node the same way. A source that is not there is no sharing refusal and throws at once; past <see cref="Deadline"/> the last refusal is
/// thrown. The waits are on a timer, never a spin, and both the clock and the timer are a <see cref="TimeProvider"/>'s (pilot#1790: a test hands
/// a fake one, so a held target costs it no real wait). In Contracts so the GUI's writers use it too (pilot#1787: the cat's settings file lost a
/// click's setting while the Settings pane's watcher was reading it); <c>EveryOverwritingRenameGoesThroughAtomicFileTests</c> holds every writer to it.
/// </summary>
public static class AtomicFile
{
    /// <summary>How long a held target is waited for before its refusal is thrown.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Puts <paramref name="source"/> in <paramref name="target"/>'s place. <paramref name="move"/> is the rename (a test's seam); <paramref name="time"/> is the
    /// clock the deadline is measured on and the timer each wait is made of (<see cref="TimeProvider.System"/> when null; a test's seam too).
    /// </summary>
    public static void Replace(string source, string target, Action<string, string>? move = null, TimeSpan? deadline = null, TimeProvider? time = null)
    {
        move ??= static (from, to) => File.Move(from, to, overwrite: true);
        time ??= TimeProvider.System;
        var limit = deadline ?? Deadline;
        var started = time.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                move(source, target);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException)
                && time.GetElapsedTime(started) < limit)
            {
                // 10, 20, 40, 80, 160, then 200 ms: a moment's hold passes within the first few.
                Wait(time, TimeSpan.FromMilliseconds(Math.Min(200, 10 << Math.Min(attempt, 5))));
            }
        }
    }

    // The wait is the provider's timer setting an event the caller sleeps on (a kernel wait, not a spin, which ManualResetEventSlim would do first), and a
    // fake provider ends it by firing the timer. The real wait is bounded by the delay as well, so WaitOne times out at about the moment the timer fires
    // on the system clock; Timer.Dispose neither waits for nor cancels a callback already running, so that callback can reach the event after it is
    // disposed. Set on a disposed handle throws on the timer thread and would end the process, hence the catch: the wait is over either way.
    private static void Wait(TimeProvider time, TimeSpan delay)
    {
        using var elapsed = new ManualResetEvent(false);
        using var timer = time.CreateTimer(_ =>
        {
            try
            {
                elapsed.Set();
            }
            catch (ObjectDisposedException)
            {
                // The wait timed out and returned first; nothing is left to wake.
            }
        }, null, delay, Timeout.InfiniteTimeSpan);
        elapsed.WaitOne(delay);
    }
}
