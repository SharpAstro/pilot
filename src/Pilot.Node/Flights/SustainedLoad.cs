namespace Pilot.Node.Flights;

/// <summary>
/// How long a load has been over its limit in every sample seen (pilot #2136). The first sample over begins the span; a sample at or
/// under the limit, or no reading, ends it. The span runs between sample times, so one sample read again, however old, never counts as
/// lasting.
/// </summary>
internal sealed class SustainedLoad
{
    private DateTimeOffset? _since;

    /// <summary>The span from the first sample over the limit to the last one; zero when the load is not over it.</summary>
    public TimeSpan Lasted { get; private set; }

    /// <summary>Takes the sample of <paramref name="sampledAt"/> and returns <see cref="Lasted"/>.</summary>
    public TimeSpan Add(DateTimeOffset sampledAt, double? percent, double limit)
    {
        if (percent is not { } load || load <= limit)
        {
            Clear();
            return Lasted;
        }
        _since ??= sampledAt;
        var span = sampledAt - _since.Value;
        // An older sample than the last one says nothing new.
        if (span > Lasted)
        {
            Lasted = span;
        }
        return Lasted;
    }

    public void Clear()
    {
        _since = null;
        Lasted = TimeSpan.Zero;
    }
}
