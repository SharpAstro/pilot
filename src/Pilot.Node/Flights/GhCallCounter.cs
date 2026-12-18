using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Hosting;

namespace Pilot.Node.Flights;

/// <summary>
/// Counts every gh call the node makes by kind and caller, per 15-minute window of the node's clock, so the GitHub budget's
/// spenders can be read off (#1293). Lock-free: a <see cref="ConcurrentDictionary{TKey, TValue}"/> per window of cells that
/// only <see cref="Interlocked"/> touches.
/// </summary>
/// <remarks>
/// The kind is the gh subcommand pair (<c>pr view</c>, <c>pr checks</c>, <c>issue view</c>); <c>api graphql</c> is told apart from
/// a REST <c>api</c> call (<c>api rest</c>). How a call is priced:
/// <list type="bullet">
/// <item>A GraphQL query of the node's own that asks <c>rateLimit { cost }</c> reports that cost (<see cref="RecordCost"/>): known points.</item>
/// <item><c>gh pr</c> and <c>gh issue</c> run GraphQL behind gh, so each call counts 1 point, marked estimated, as does a
/// <c>gh api graphql</c> call whose cost nobody reported.</item>
/// <item>REST <c>gh api</c> calls are REST calls (the core budget), counted as calls and under REST, never as points.</item>
/// </list>
/// The caller is passed in by the call site (a member name), never read from a stack trace.
/// </remarks>
public sealed class GhCallCounter(TimeProvider time)
{
    /// <summary>The length of a window.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private const int KeptWindows = 8;
    private const int TopKinds = 5;
    private const int TopCallers = 3;

    private sealed class Cell
    {
        public long Calls, Known, Estimated, Rest, Refused;
    }

    /// <summary>One kind of call in a window, with its callers (most calls first).</summary>
    public sealed record KindTotals(string Kind, long Calls, long Points, long Rest, (string Caller, long Calls)[] Callers);

    /// <summary>A closed window: its start, totals and kinds, most points first, then most calls.</summary>
    public sealed record Summary(DateTimeOffset Start, long Calls, long KnownPoints, long EstimatedPoints, long RestCalls, KindTotals[] Kinds, long Refused = 0)
    {
        public long Points => KnownPoints + EstimatedPoints;

        /// <summary>The line of node.log for this window.</summary>
        public string LogLine() => string.Create(CultureInfo.InvariantCulture,
            $"gh calls {Start:yyyy-MM-dd HH:mm}Z (15 min): {Calls} calls, {Points} GraphQL points ({KnownPoints} known, {EstimatedPoints} estimated), {RestCalls} REST{(Refused > 0 ? $", {Refused} refused while GitHub held" : "")}{TopPart()}");

        /// <summary>The short line of <c>pilot status</c>.</summary>
        public string StatusLine() => string.Create(CultureInfo.InvariantCulture, $"gh, last 15 min: {Calls} calls, ~{Points} points{TopPart()}");

        // A window where every kind was only refused has no top list, and no separator before it.
        private string TopPart() => Top() is { Length: > 0 } top ? $"; {top}" : "";

        // A kind or caller that was only refused made no call and is left out: its count would read as every call of the kind.
        private string Top() => string.Join(", ", Kinds.Where(k => k.Calls > 0).Take(TopKinds).Select(k =>
            $"{k.Kind} x{k.Calls} ({string.Join(", ", k.Callers.Where(c => c.Calls > 0).Take(TopCallers).Select(c => c.Calls == k.Calls ? c.Caller : $"{c.Caller} x{c.Calls}"))})"));
    }

    private readonly ConcurrentDictionary<long, ConcurrentDictionary<(string Kind, string Caller), Cell>> _windows = new();
    private long _logged = long.MinValue;

    private static long Index(DateTimeOffset at) => at.UtcTicks / Window.Ticks;

    /// <summary>The gh subcommand pair of <paramref name="args"/>; <c>api graphql</c> and <c>api rest</c> for gh api.</summary>
    public static string KindOf(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return "gh";
        }
        if (args[0] == "api")
        {
            return args.Count > 1 && args[1] == "graphql" ? "api graphql" : "api rest";
        }
        return args.Count > 1 && !args[1].StartsWith('-') ? $"{args[0]} {args[1]}" : args[0];
    }

    /// <summary>
    /// The counter's now: a call site takes it before a gh call whose cost it will report, so <see cref="RecordCost"/> finds the call's window.
    /// It is taken just before <c>NodeTraffic.StartAsync</c>, which counts the call first and only then waits for a process slot, so the
    /// two instants are a few microseconds apart and both come before any slot wait. A window edge that falls between them finds no call in
    /// the window taken, and the cost stays in the next one. A gap of that size and a point or two, left as it is.
    /// </summary>
    public DateTimeOffset Now => time.GetUtcNow();

    private Cell CellOf(string kind, string caller, DateTimeOffset? at = null)
    {
        var window = Index(at ?? time.GetUtcNow());
        var cells = _windows.GetOrAdd(window, static _ => new());
        foreach (var old in _windows.Keys.Where(k => k <= window - KeptWindows))
        {
            _windows.TryRemove(old, out _);
        }
        return cells.GetOrAdd((kind, caller), static _ => new Cell());
    }

    private static readonly AsyncLocal<string?> Outer = new();

    /// <summary>
    /// Names the part of the node a run of gh calls is made for (#1403: a loop of <c>GhCli.ReadPriorityShapeAsync</c> could not be traced
    /// to who asked). Every call counted inside the returned scope is counted as <c>&lt;outer&gt; &gt; &lt;caller&gt;</c>; an inner scope
    /// replaces an outer one while it lasts. Flows across awaits.
    /// </summary>
    public static IDisposable Scope(string outer)
    {
        var before = Outer.Value;
        Outer.Value = outer;
        return new Restore(before);
    }

    private sealed class Restore(string? before) : IDisposable
    {
        public void Dispose() => Outer.Value = before;
    }

    /// <summary>The caller a call is counted under: <paramref name="caller"/>, behind the scope's outer name when there is one.</summary>
    public static string CallerOf(string? caller) => Outer.Value is { } outer ? $"{outer} > {caller ?? "unknown"}" : caller ?? "unknown";

    /// <summary>Counts one gh call whose arguments are <paramref name="args"/>, made by <paramref name="caller"/>.</summary>
    public void Record(IReadOnlyList<string> args, string? caller) => Record(KindOf(args), caller);

    public void Record(string kind, string? caller)
    {
        var cell = CellOf(kind, CallerOf(caller));
        Interlocked.Increment(ref cell.Calls);
        if (kind == "api rest")
        {
            Interlocked.Increment(ref cell.Rest);
        }
        else if (kind == "api graphql" || kind.StartsWith("pr ", StringComparison.Ordinal) || kind.StartsWith("issue ", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref cell.Estimated);
        }
    }

    /// <summary>
    /// A gh call was refused by the node's own hold (<see cref="GhBudget.Holds"/>) and never started: counted apart from the calls, so the
    /// window line says how many the hold kept from GitHub (#1403). Not a call, not a point.
    /// </summary>
    public void RecordRefused(IReadOnlyList<string> args, string? caller) => Interlocked.Increment(ref CellOf(KindOf(args), CallerOf(caller)).Refused);

    /// <summary>
    /// A call reported its real cost (<c>rateLimit { cost }</c>): the known points replace the 1 point estimated when it was counted.
    /// <paramref name="countedAt"/> is when the call was started and counted (<see cref="Now"/> before it), so a call that ends past a
    /// window's edge puts its points on the window that holds its call, never on one where it has no call.
    /// </summary>
    public void RecordCost(string kind, string caller, int cost, DateTimeOffset countedAt)
    {
        var cell = CellOf(kind, CallerOf(caller), countedAt);
        Interlocked.Add(ref cell.Known, cost);
        if (Interlocked.Decrement(ref cell.Estimated) < 0)
        {
            Interlocked.Increment(ref cell.Estimated);
        }
    }

    /// <summary>The totals of the window starting at <paramref name="start"/>; null when nothing was counted in it.</summary>
    public Summary? Of(DateTimeOffset start)
    {
        if (!_windows.TryGetValue(Index(start), out var cells))
        {
            return null;
        }
        var rows = cells.Select(c => (c.Key.Kind, c.Key.Caller, Calls: Interlocked.Read(ref c.Value.Calls), Known: Interlocked.Read(ref c.Value.Known), Est: Interlocked.Read(ref c.Value.Estimated), RestCalls: Interlocked.Read(ref c.Value.Rest), Refused: Interlocked.Read(ref c.Value.Refused))).ToArray();
        if (rows.Length == 0)
        {
            return null;
        }
        var kinds = rows.GroupBy(r => r.Kind).Select(g => new KindTotals(g.Key, g.Sum(r => r.Calls), g.Sum(r => r.Known + r.Est), g.Sum(r => r.RestCalls),
                [.. g.OrderByDescending(r => r.Calls).ThenBy(r => r.Caller, StringComparer.Ordinal).Select(r => (r.Caller, r.Calls))]))
            .OrderByDescending(k => k.Points).ThenByDescending(k => k.Calls).ThenBy(k => k.Kind, StringComparer.Ordinal).ToArray();
        return new Summary(start, rows.Sum(r => r.Calls), rows.Sum(r => r.Known), rows.Sum(r => r.Est), rows.Sum(r => r.RestCalls), kinds, rows.Sum(r => r.Refused));
    }

    private DateTimeOffset LastClosedStart() => new((Index(time.GetUtcNow()) - 1) * Window.Ticks, TimeSpan.Zero);

    /// <summary>The last closed window, as <c>pilot status</c> shows it; null when it counted nothing.</summary>
    public Summary? Last() => Of(LastClosedStart());

    /// <summary>
    /// Writes one line for the last closed window when it has not been written yet and counted something; true when it wrote.
    /// Called every window by <see cref="GhCallLog"/>.
    /// </summary>
    public bool Roll(Action<string> write, string? github = null)
    {
        var closed = Index(time.GetUtcNow()) - 1;
        long seen;
        do
        {
            seen = Interlocked.Read(ref _logged);
            if (seen >= closed)
            {
                return false;
            }
        }
        while (Interlocked.CompareExchange(ref _logged, closed, seen) != seen);
        if (Last() is not { } summary)
        {
            return false;
        }
        write(github is null ? summary.LogLine() : $"{summary.LogLine()}; {github}");
        return true;
    }
}

/// <summary>
/// How <see cref="GhCallLog"/> asks GitHub what is left of the budget, when one is registered: a test node registers one that never starts gh,
/// and a node registers none and reads with <see cref="GhCli.ReadBudgetAsync(CancellationToken)"/> (the GraphQL probe, <see cref="GhBudget.ProbeArgs"/>). A test node read GitHub's budget with
/// real gh at each quarter-hour edge: one whose test ran across an edge started gh outside Category=Slow, and the process-start guard failed
/// pilot #1575's merge group.
/// </summary>
public sealed record GhBudgetReader(Func<CancellationToken, Task<bool>> Read);

/// <summary>Writes the gh call counter's line to node.log (<paramref name="write"/>) once per 15-minute window, a second past its edge.</summary>
/// <remarks>
/// Beside it, what GitHub itself says is left (#1403): <paramref name="readBudget"/> (the GraphQL probe: 1 point when answered, 4 reads an hour at the quarter edges plus one per refusal, which costs none; true when
/// GitHub answered) writes into <paramref name="budget"/> just past each edge, before the window rolls, so the window's line carries GitHub's
/// remaining and, when no reset fell inside the window, the points GitHub counted spent by every spender (the enforced bucket of the whole account: every node, session and the owner's gh) against the node's own. The difference
/// is what sessions, workers and the owner's own gh spent.
/// </remarks>
public sealed class GhCallLog(GhCallCounter counter, Action<string> write, TimeProvider time, Func<CancellationToken, Task<bool>>? readBudget = null, GhBudget? budget = null) : BackgroundService
{
    // GitHub's reading at the previous edge: the window's start, for the spent figure. Only the one loop touches it.
    private GhBudget.Snapshot? _atLastEdge;

    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            var next = new DateTimeOffset((time.GetUtcNow().UtcTicks / GhCallCounter.Window.Ticks + 1) * GhCallCounter.Window.Ticks, TimeSpan.Zero);
            try
            {
                await Task.Delay(next - time.GetUtcNow() + TimeSpan.FromSeconds(1), time, stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            await RollOnceAsync(stopping);
        }
    }

    /// <summary>One window edge: read GitHub's budget (a failure is said in the line and never blocks the roll), then write the closed window's line.</summary>
    internal async Task RollOnceAsync(CancellationToken stopping)
    {
        string? github = null;
        var spent = 0L;
        if (readBudget is not null && budget is not null)
        {
            var read = false;
            try
            {
                read = await readBudget(stopping);
            }
            catch (Exception) when (!stopping.IsCancellationRequested)
            {
                // GitHub's word is a check on the count, never a reason to stop counting (a gh that timed out included: a fault here
                // would stop the host).
            }
            (github, spent) = Describe(read);
        }
        if (!counter.Roll(write, github) && github is not null && spent > 0)
        {
            // The node counted nothing in the window but GitHub did: that is the difference this line exists to show.
            write(string.Create(CultureInfo.InvariantCulture, $"gh calls (15 min): 0 calls; {github}"));
        }
    }

    private (string Text, long Spent) Describe(bool read)
    {
        if (!read || budget?.Current is not { Remaining: { } left } now)
        {
            // The last edge is kept: the next read can still tell what the span spent, unless a reset came between.
            return ("GitHub: could not be read", 0);
        }
        var limit = now.Limit is { } l ? $"/{l}" : "";
        var reset = now.ResetAt is { } r ? string.Create(CultureInfo.InvariantCulture, $", reset {r:HH:mm}Z") : "";
        var text = string.Create(CultureInfo.InvariantCulture, $"GitHub: {left}{limit} left{reset}");
        var before = _atLastEdge;
        _atLastEdge = now;
        if (before?.Remaining is not { } was)
        {
            return (text, 0);
        }
        if (before.ResetAt != now.ResetAt || left > was)
        {
            return ($"{text}; a GitHub reset fell inside the window", 0);
        }
        var nodePoints = counter.Last()?.Points ?? 0;
        return (string.Create(CultureInfo.InvariantCulture, $"{text}; GitHub counted {was - left} spent, node {nodePoints}"), was - left);
    }
}
