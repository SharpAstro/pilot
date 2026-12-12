using System.Diagnostics;

namespace Pilot.Contracts;

/// <summary>
/// Puts a file written beside its target in the target's place (<c>File.Move</c> with overwrite), as every atomic writer of pilot does, and
/// tries again while Windows refuses the rename because something holds the target open for a moment (Defender, the indexer, a reader): pilot
/// #1250, where DesignStore's single move threw <see cref="UnauthorizedAccessException"/> in a merge-queue run and would throw a design update
/// on a node the same way. A source that is not there is no sharing refusal and throws at once; past <see cref="Deadline"/> the last refusal is
/// thrown. The waits are on a timer, never a spin. In Contracts so the GUI's writers use it too (pilot#1787: the cat's settings file lost a
/// click's setting while the Settings pane's watcher was reading it); <c>EveryOverwritingRenameGoesThroughAtomicFileTests</c> holds every writer to it.
/// </summary>
public static class AtomicFile
{
    /// <summary>How long a held target is waited for before its refusal is thrown.</summary>
    public static readonly TimeSpan Deadline = TimeSpan.FromSeconds(2);

    /// <summary>Puts <paramref name="source"/> in <paramref name="target"/>'s place. <paramref name="move"/> is the rename (a test's seam).</summary>
    public static void Replace(string source, string target, Action<string, string>? move = null, TimeSpan? deadline = null)
    {
        move ??= static (from, to) => File.Move(from, to, overwrite: true);
        var limit = deadline ?? Deadline;
        var started = Stopwatch.GetTimestamp();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                move(source, target);
                return;
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException and not (FileNotFoundException or DirectoryNotFoundException)
                && Stopwatch.GetElapsedTime(started) < limit)
            {
                // 10, 20, 40, 80, 160, then 200 ms: a moment's hold passes within the first few.
                Thread.Sleep(TimeSpan.FromMilliseconds(Math.Min(200, 10 << Math.Min(attempt, 5))));
            }
        }
    }
}
