using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// Whether a job fits the machine beside the jobs that run (PIL986): a pure judgement of numbers, with no clock, state or process in it.
/// <see cref="JobRunner"/> gathers the inputs. The need of a kind comes from its past runs (<see cref="JobMemory.Estimate"/>), the claims
/// are what the running jobs have yet to take, and the margin keeps some of the machine free for work outside pilot.
/// </summary>
public static class JobFit
{
    /// <summary>
    /// The cores left free for work outside pilot (an editor, a browser, a person's own build): a job that would take them is held.
    /// Without a margin a fit to the last core leaves the machine unusable for the person at it.
    /// </summary>
    public const double MarginCores = 2;

    /// <summary>
    /// The memory left free for work outside pilot: the free memory <see cref="AdmissionGate"/> needs to start a session (1.5 GB), so a job
    /// never takes what the next session start waits for.
    /// </summary>
    public const long MarginBytes = 1536L * 1024 * 1024;

    /// <summary>What a job needs to start: its memory, its cores (null when no history says), and whether its own kind's runs say so.</summary>
    /// <param name="Bytes">The memory it needs.</param>
    /// <param name="Cores">The cores it uses; null for a kind with no history, which is judged on memory alone.</param>
    /// <param name="HasHistory">Whether the need rests on runs of its own kind; false for the floor.</param>
    public sealed record Need(long Bytes, double? Cores, bool HasHistory);

    /// <summary>What a running job has yet to take of the machine: the memory it claims beyond what it holds now, and the cores it uses.</summary>
    public sealed record Claim(long Bytes, double Cores);

    /// <summary>The answer: it fits, or what is short and in which words.</summary>
    /// <param name="Fits">Whether the job fits.</param>
    /// <param name="Why">What is short, in words; null when it fits.</param>
    /// <param name="MemoryShort">Whether memory is short.</param>
    /// <param name="OutsideCores">The cores used by work outside pilot, when <paramref name="Why"/> names them as part of the shortfall; else null.</param>
    public sealed record Verdict(bool Fits, string? Why, bool MemoryShort = false, double? OutsideCores = null)
    {
        public static readonly Verdict Yes = new(true, null);
    }

    /// <summary>
    /// The share of the machine's CPU (percent) outside pilot that holds back a job at <paramref name="priority"/> (pilot #2156): load at
    /// a strictly lower priority class gives way to it and is not counted, load at the same or a higher one is counted whole. So at
    /// normal neither idle nor below-normal load counts (Windows runs a ready thread of a higher base priority first), at below normal
    /// idle load is left out, and at idle everything counts. Null when the row does not say what is outside pilot.
    /// </summary>
    public static double? OutsidePercent(MachineRow machine, JobPriority priority)
    {
        if (machine.OutsideCpuPercent is not { } outside)
        {
            return null;
        }
        var lower = priority switch
        {
            JobPriority.Normal => (machine.OutsideIdleCpuPercent ?? 0) + (machine.OutsideBelowNormalCpuPercent ?? 0),
            JobPriority.BelowNormal => machine.OutsideIdleCpuPercent ?? 0,
            _ => 0,
        };
        return Math.Max(0, outside - lower);
    }

    /// <summary>
    /// The cores a running job is booked at (PIL2114). What it used lately (<see cref="JobCpuMeter.CoresRecent"/>) once that is measured,
    /// also when it is above the history. Until then the higher of its kind's history and its average so far, and with no history the average.
    /// </summary>
    /// <param name="recent">The cores it used lately; null while not measured well enough.</param>
    /// <param name="history">The cores its kind's past runs say; null for a kind with no history and for a kept job.</param>
    /// <param name="average">Its average cores so far; null before two readings.</param>
    public static double BookedCores(double? recent, double? history, double? average) => recent ?? Math.Max(history ?? 0, average ?? 0);

    /// <summary>
    /// Judges <paramref name="need"/> against the machine. A null <paramref name="freeMemory"/> or <paramref name="machineCores"/> (not read)
    /// is not guessed: that resource holds nothing back.
    /// </summary>
    /// <param name="need">What the job needs.</param>
    /// <param name="claims">What each running job still takes.</param>
    /// <param name="freeMemory">The machine's free memory now, in bytes; null when it cannot be read.</param>
    /// <param name="machineCores">The machine's logical cores; null before the first machine sample.</param>
    /// <param name="outsideCores">The cores used by work outside pilot.</param>
    public static Verdict Judge(Need need, IReadOnlyList<Claim> claims, long? freeMemory, int? machineCores, double outsideCores)
    {
        var claimedBytes = claims.Sum(c => c.Bytes);
        var claimedCores = claims.Sum(c => c.Cores);
        var memoryLeft = freeMemory is { } free ? free - claimedBytes - MarginBytes : (long?)null;
        var coresLeft = machineCores is { } cores ? Math.Max(0, cores - MarginCores - outsideCores - claimedCores) : (double?)null;
        var memoryShort = memoryLeft is { } m && need.Bytes > m;
        var coresShort = need.Cores is { } wanted && coresLeft is { } c && wanted > c;
        if (!memoryShort && !coresShort)
        {
            return Verdict.Yes;
        }
        var parts = new List<string> { Wants(need) };
        if (coresShort && coresLeft is { } left)
        {
            parts.Add($"{Cores(left)} free");
        }
        if (memoryShort && memoryLeft is { } room)
        {
            parts.Add($"{Gigabytes(Math.Max(0, room))} free");
        }
        var why = string.Join(", ", parts);
        // Outside load is named when it is the cause: the cores would be there without it.
        double? named = null;
        if (coresShort && need.Cores is { } wantedCores && machineCores is { } all && outsideCores > 0
            && wantedCores <= Math.Max(0, all - MarginCores - claimedCores))
        {
            why += $" (work outside pilot uses ~{Cores(outsideCores)})";
            named = outsideCores;
        }
        return new Verdict(false, why, memoryShort, named);
    }

    /// <summary>
    /// Which running jobs hold a job that does not fit, as indexes into <paramref name="claims"/> (PIL2120). Short of memory: every one,
    /// since the free memory is judged as a whole. Short of cores only: each without whose claim the cores would be there, with the margin,
    /// the load outside pilot and every other claim kept. So jobs which hold it only together, none of them alone enough, are no holders:
    /// cancelling one would not start it. None for a job that fits.
    /// </summary>
    public static IReadOnlyList<int> Holders(Need need, IReadOnlyList<Claim> claims, long? freeMemory, int? machineCores, double outsideCores)
    {
        var verdict = Judge(need, claims, freeMemory, machineCores, outsideCores);
        if (verdict.Fits)
        {
            return [];
        }
        var all = Enumerable.Range(0, claims.Count);
        // A null free memory holds nothing back, so this judges the cores alone.
        return verdict.MemoryShort
            ? [.. all]
            : [.. all.Where(i => Judge(need, [.. claims.Where((_, other) => other != i)], null, machineCores, outsideCores).Fits)];
    }

    /// <summary>What a job wants, in words: <c>needs ~3.5 GB and ~6 cores</c>, or for a kind with no CPU history that it needs the floor.</summary>
    public static string Wants(Need need) => need.HasHistory
        ? $"needs ~{Gigabytes(need.Bytes)}{(need.Cores is { } cores ? $" and ~{Cores(cores)}" : "")}"
        : $"no CPU history yet, needs the floor of ~{Gigabytes(need.Bytes)}";

    private static string Gigabytes(long bytes) => $"{bytes / (double)(1L << 30):0.0} GB";

    /// <summary>A number of cores in words: <c>1 core</c>, <c>12.6 cores</c>.</summary>
    internal static string Cores(double cores) => cores == 1
        ? "1 core"
        : $"{Math.Round(cores, 1).ToString("0.#", CultureInfo.InvariantCulture)} cores";
}
