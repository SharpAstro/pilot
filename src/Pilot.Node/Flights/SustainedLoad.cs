namespace Pilot.Node.Flights;

/// <summary>
/// How long a load has been over its limit in every sample seen (pilot #2136). The first sample over begins the span; a sample at or
/// under the limit, or no reading, ends it, and so does a time with no samples (<see cref="LongestGap"/>). The span runs between sample
/// times, so one sample read again never counts as lasting.
/// </summary>
internal sealed class SustainedLoad
{
    /// <summary>
    /// The longest time between two samples that still reads as one load: three of the sampler's idle intervals
    /// (<see cref="MachineSampler.IdleInterval"/>), so a late sample or one that failed ends nothing.
    /// </summary>
    internal static readonly TimeSpan LongestGap = TimeSpan.FromSeconds(45);

    private DateTimeOffset? _since;
    private DateTimeOffset _newest;

    /// <summary>The span from the first sample over the limit to the last one; zero when the load is not over it.</summary>
    public TimeSpan Lasted { get; private set; }

    /// <summary>Takes the sample of <paramref name="sampledAt"/> and returns <see cref="Lasted"/>.</summary>
    public TimeSpan Add(DateTimeOffset sampledAt, double? percent, double limit)
    {
        EndIfStale(sampledAt);
        if (sampledAt < _newest)
        {
            // The clock was set back: no span can be measured across that.
            Clear();
        }
        _newest = sampledAt;
        if (percent is not { } load || load <= limit)
        {
            Clear();
            return Lasted;
        }
        _since ??= sampledAt;
        var span = sampledAt - _since.Value;
        Lasted = span;
        return Lasted;
    }

    /// <summary>
    /// Ends the span when the last sample is more than <see cref="LongestGap"/> before <paramref name="now"/>: the machine slept or the
    /// sampler stopped, and nothing says what the load was meanwhile.
    /// </summary>
    public void EndIfStale(DateTimeOffset now)
    {
        if (now - _newest > LongestGap)
        {
            Clear();
        }
    }

    public void Clear()
    {
        _since = null;
        Lasted = TimeSpan.Zero;
    }
}
