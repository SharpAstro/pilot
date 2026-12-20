namespace Pilot.Node;

public sealed partial class NodeState
{
    /// <summary>How long a slept span is kept, in memory and in the data folder (#1889).</summary>
    public static readonly TimeSpan SleptKept = TimeSpan.FromDays(14);

    private readonly List<SleptSpan> _slept = [];
    private SleepSpansFile? _sleptFile;

    /// <summary>Keeps the slept spans in <paramref name="file"/> from now on and seeds them from it, once (called by the node's wiring at start). It is on no stored or wire type.</summary>
    public void KeepSleptIn(SleepSpansFile file)
    {
        _sleptFile = file;
        var rows = file.Read();
        var cut = _time.GetUtcNow() - SleptKept;
        lock (_gate)
        {
            var merged = _slept.Concat(rows.Where(s => s.To >= cut)).Distinct().OrderBy(s => s.From).ToArray();
            _slept.Clear();
            _slept.AddRange(merged);
        }
    }

    /// <summary>Records a span the machine slept, and drops the ones older than <see cref="SleptKept"/>.</summary>
    public void PutSlept(SleptSpan span)
    {
        SleptSpan[] kept;
        lock (_gate)
        {
            _slept.Add(span);
            var cut = _time.GetUtcNow() - SleptKept;
            _slept.RemoveAll(s => s.To < cut);
            _slept.Sort((a, b) => a.From.CompareTo(b.From));
            kept = [.. _slept];
        }
        _sleptFile?.Save(kept);
    }

    /// <summary>
    /// Run before every read of the slept spans: the sleep clock's look (#1889). On wake every overdue timer fires together, so a stall or stale reader
    /// that runs before the clock's own tick would take the whole sleep as quiet time; this has the span counted first. Null with no clock.
    /// </summary>
    public Action? BeforeSleptRead { get; set; }

    /// <summary>The spans the machine slept, oldest first.</summary>
    public SleptSpan[] Slept()
    {
        BeforeSleptRead?.Invoke();
        lock (_gate)
        {
            return [.. _slept];
        }
    }

    /// <summary>The time the machine slept between <paramref name="from"/> and <paramref name="to"/>: each span's overlap with that window, summed.</summary>
    public TimeSpan SleptBetween(DateTimeOffset from, DateTimeOffset to)
    {
        BeforeSleptRead?.Invoke();
        lock (_gate)
        {
            return _slept.Aggregate(TimeSpan.Zero, (sum, s) => sum + s.Overlap(from, to));
        }
    }
}
