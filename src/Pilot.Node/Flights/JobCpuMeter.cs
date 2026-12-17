namespace Pilot.Node.Flights;

/// <summary>
/// The cores a job's process tree used, from its CPU time read at each look at the tree (PIL986). The average is all the CPU
/// over all the time seen, the peak the highest single difference between two looks over the time between them. It starts from the
/// first look it is given (so a job taken over after a node restart is measured from there, not from its start), the time a job
/// was paused counts for neither the CPU nor the time, and a reading that fell or could not be taken is skipped.
/// </summary>
public sealed class JobCpuMeter
{
    private DateTimeOffset? _at;
    private TimeSpan _paused;
    private TimeSpan? _cpu;
    private TimeSpan _cpuSeen;
    private TimeSpan _timeSeen;
    private double _peak;

    /// <summary>
    /// Notes the tree's CPU time <paramref name="cpu"/> (null when it could not be read) at <paramref name="now"/>, when the job had
    /// been paused <paramref name="pausedTotal"/> in all, the open span included.
    /// </summary>
    public void Look(DateTimeOffset now, TimeSpan? cpu, TimeSpan pausedTotal)
    {
        if (cpu is not { } reading)
        {
            return;
        }
        if (_at is { } before && _cpu is { } last && reading >= last)
        {
            var seen = now - before - (pausedTotal - _paused);
            if (seen > TimeSpan.Zero)
            {
                var used = reading - last;
                _cpuSeen += used;
                _timeSeen += seen;
                _peak = Math.Max(_peak, used / seen);
            }
        }
        // A reading that fell starts again from itself: what it was before is no base for the next difference.
        _at = now;
        _paused = pausedTotal;
        _cpu = reading;
    }

    /// <summary>All the CPU over all the time seen, in cores; null until two readings have been taken over some time.</summary>
    public double? CoresAverage => _timeSeen > TimeSpan.Zero ? _cpuSeen / _timeSeen : null;

    /// <summary>The highest cores between two looks; null until two readings have been taken over some time.</summary>
    public double? CoresPeak => _timeSeen > TimeSpan.Zero ? _peak : null;
}
