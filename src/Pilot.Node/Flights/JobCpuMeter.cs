namespace Pilot.Node.Flights;

/// <summary>
/// The cores a job's process tree used, from its CPU time read at each look at the tree (PIL986). The average is all the CPU
/// over all the time seen, the peak the highest single difference between two looks over the time between them. It starts from the
/// first look it is given (so a job taken over after a node restart is measured from there, not from its start), the time a job
/// was paused counts for neither the CPU nor the time, and a reading that fell or could not be taken is skipped.
/// <see cref="CoresRecent"/> is what the job used lately, the figure the queue books a running job at (PIL2114).
/// </summary>
public sealed class JobCpuMeter
{
    /// <summary>
    /// The least seen time one slice of <see cref="CoresRecent"/> holds. The difference between two looks 2 s apart peaks at a spike
    /// (a compiler starting its workers), which would book a job at cores it held for a moment; over 10 s it is a load.
    /// </summary>
    public static readonly TimeSpan SliceAtLeast = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The slices with room <see cref="CoresRecent"/> is taken over: 18 slices of <see cref="SliceAtLeast"/>, 3 minutes of seen time.
    /// Fewer would free a job's cores in a quiet stretch before its heavy part, such as the restore before a test run.
    /// </summary>
    public const int RecentSlices = 18;

    /// <summary>
    /// The machine CPU percent at or below which a look had room: above it, what a job used says what it could get and not what it wants.
    /// The machine's reading is an average over 5 to 15 s, so 80 already hides full moments.
    /// </summary>
    public const double RoomAtMost = 80;

    // Oldest first: the slices with room, at most RecentSlices of them, and among them the slices without room that were higher than all before.
    private readonly List<(double Cores, bool Room)> _slices = [];
    private int _withRoom;
    private TimeSpan _sliceCpu;
    private TimeSpan _sliceSeen;
    private bool _sliceRoom = true;
    private DateTimeOffset? _at;
    private TimeSpan _paused;
    private TimeSpan? _cpu;
    private TimeSpan _cpuSeen;
    private TimeSpan _timeSeen;
    private double _peak;

    /// <summary>
    /// Notes the tree's CPU time <paramref name="cpu"/> (null when it could not be read) at <paramref name="now"/>, when the job had
    /// been paused <paramref name="pausedTotal"/> in all, the open span included, and the machine's CPU was at
    /// <paramref name="machineCpu"/> percent (null when it was not read, which counts as no room).
    /// </summary>
    public void Look(DateTimeOffset now, TimeSpan? cpu, TimeSpan pausedTotal, double? machineCpu = null)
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
                Gather(used, seen, machineCpu is <= RoomAtMost);
            }
        }
        // A reading that fell starts again from itself: what it was before is no base for the next difference.
        _at = now;
        _paused = pausedTotal;
        _cpu = reading;
    }

    private void Gather(TimeSpan used, TimeSpan seen, bool room)
    {
        _sliceCpu += used;
        _sliceSeen += seen;
        _sliceRoom &= room;
        if (_sliceSeen < SliceAtLeast)
        {
            return;
        }
        var cores = _sliceCpu / _sliceSeen;
        // A slice without room is a floor on what the job wants: kept when it raises the figure, and never counted or able to lower it.
        if (_sliceRoom || _slices.All(s => cores > s.Cores))
        {
            _slices.Add((cores, _sliceRoom));
            _withRoom += _sliceRoom ? 1 : 0;
        }
        if (_withRoom > RecentSlices)
        {
            // The oldest slice with room goes, and with it what is older than the next one.
            _slices.RemoveAt(_slices.FindIndex(s => s.Room));
            _slices.RemoveRange(0, _slices.FindIndex(s => s.Room));
            _withRoom--;
        }
        _sliceCpu = TimeSpan.Zero;
        _sliceSeen = TimeSpan.Zero;
        _sliceRoom = true;
    }

    /// <summary>
    /// The highest slice among the last <see cref="RecentSlices"/> with room, or a higher one without room since the oldest of them;
    /// null until that many slices with room are held.
    /// </summary>
    public double? CoresRecent => _withRoom >= RecentSlices ? _slices.Max(s => s.Cores) : null;

    /// <summary>All the CPU over all the time seen, in cores; null until two readings have been taken over some time.</summary>
    public double? CoresAverage => _timeSeen > TimeSpan.Zero ? _cpuSeen / _timeSeen : null;

    /// <summary>The highest cores between two looks; null until two readings have been taken over some time.</summary>
    public double? CoresPeak => _timeSeen > TimeSpan.Zero ? _peak : null;
}
