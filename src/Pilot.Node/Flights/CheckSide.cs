using System.Globalization;

namespace Pilot.Node.Flights;

/// <summary>
/// PIL987: which side a leg's check runs on, as one pure function with no clock, state or process in it. With max-jobs auto a check goes to CI when
/// that is the better side: it would run long here (its past passes of the same command took <see cref="LongPass"/> or more) or would wait here
/// (a hold, or too little free memory or cores), CI covers it, and CI has room for the run. Everything else runs here, as it always did; a fixed
/// max-jobs never leaves the machine. The choice is made once per check and says why in <see cref="Choice.Words"/>.
/// </summary>
public static class CheckSide
{
    /// <summary>A check whose slowest past pass took this long or more is long: CI runs it beside the machine instead of through it.</summary>
    public static readonly TimeSpan LongPass = TimeSpan.FromMinutes(10);

    /// <summary>The side a check runs on.</summary>
    public enum Side { Here, Ci }

    /// <summary>The side and the words that say why, for a status line and the leg's report: <c>on CI: CI has 9 of 16 free</c>, <c>here: CI full, run here</c>.</summary>
    public sealed record Choice(Side Side, string Words)
    {
        public bool OnCi => Side == Side.Ci;
    }

    /// <summary>What the choice rests on. Each member is read by the caller once; none is read again.</summary>
    /// <param name="Auto">max-jobs is auto; with a fixed number nothing leaves the machine.</param>
    /// <param name="Slowest">The running time of the slowest of the command's past passes (<see cref="CheckLimit.Slowest"/>); null with no history, which is not long.</param>
    /// <param name="WaitsHere">Why the check would wait here if it were queued now (a hold, memory, cores, slots), asked of the job runner without queueing it; null when it would start at once.</param>
    /// <param name="NotCovered">Why CI cannot run this check (<see cref="CiCovers"/>), or why it may not be sent (the owner's hold, the loop guard, a private repo); null when it can.</param>
    public sealed record Inputs(bool Auto, TimeSpan? Slowest, string? WaitsHere, string? NotCovered);

    /// <summary>Whether this check is long here: it has history and its slowest pass reached <see cref="LongPass"/>.</summary>
    public static bool IsLong(TimeSpan? slowest) => slowest is { } s && s >= LongPass;

    /// <summary>
    /// Whether the node should ask for a reservation for this check: it is worth sending (long or waiting) and nothing else forbids it. The caller asks
    /// the keeper only when this is true and passes the answer to <see cref="Decide"/>.
    /// </summary>
    public static bool WantsCi(Inputs inputs) => inputs.Auto && inputs.NotCovered is null && (IsLong(inputs.Slowest) || inputs.WaitsHere is not null);

    /// <summary>
    /// The side. <paramref name="reservation"/> is the keeper's answer when <see cref="WantsCi"/> was true and it was asked; null when it was not asked.
    /// </summary>
    public static Choice Decide(Inputs inputs, CiCapacity.Verdict? reservation)
    {
        if (!inputs.Auto)
        {
            return new Choice(Side.Here, "here: max-jobs is a fixed number, so checks run on this machine");
        }
        if (inputs.NotCovered is { } not)
        {
            return new Choice(Side.Here, $"here: {not}");
        }
        var long_ = IsLong(inputs.Slowest);
        if (!long_ && inputs.WaitsHere is null)
        {
            return new Choice(Side.Here, inputs.Slowest is { } s
                ? $"here: its slowest pass took {Minutes(s)}, under {Minutes(LongPass)}, and it starts at once"
                : "here: it has no passes yet, so it is not long, and it starts at once");
        }
        var reason = long_ ? $"its slowest pass took {Minutes(inputs.Slowest ?? TimeSpan.Zero)}" : $"it would wait here ({inputs.WaitsHere})";
        return reservation switch
        {
            { Fits: true } given => new Choice(Side.Ci, $"on CI: {given.Words} ({reason})"),
            { } refused => new Choice(Side.Here, $"here: {refused.Words}, run here ({reason})"),
            null => new Choice(Side.Here, $"here: CI was not asked for room, run here ({reason})"),
        };
    }

    private static string Minutes(TimeSpan span) => string.Create(CultureInfo.InvariantCulture, $"{Math.Round(span.TotalMinutes):0} min");
}
