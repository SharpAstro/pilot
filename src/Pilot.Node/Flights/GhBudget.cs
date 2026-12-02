using System.Globalization;

namespace Pilot.Node.Flights;

/// <summary>
/// The node's view of GitHub's GraphQL budget (#1403): what GitHub last said is left and when it resets, and whether a call was refused.
/// Every gh call that spends GraphQL points (<c>gh pr</c>, <c>gh issue</c>, <c>gh api graphql</c>) asks it first: while GitHub refuses,
/// none is started until the reset (SE1, 2026-11-27: eleven refused calls in 75 s after the first "rate limit already exceeded"), and
/// while little is left the periodic readers stretch their pace (<see cref="Stretch"/>). Lock-free: one immutable snapshot, written whole.
/// </summary>
/// <remarks>
/// The budget is the account's, shared by the node, every session and the owner's own gh, so the node's own count (<see cref="GhCallCounter"/>)
/// can never say what is left: only GitHub's answer can, read from a search that asks <c>rateLimit</c> and from <c>gh api rate_limit</c>
/// (which costs nothing), each written here by <see cref="Observe"/>.
/// </remarks>
public sealed partial class GhBudget(TimeProvider time)
{
    /// <summary>Below this share of the limit left, the periodic readers go at half their pace (<see cref="LowFactor"/>).</summary>
    public const double LowShare = 0.30;

    /// <summary>Below this share of the limit left, the periodic readers go at a quarter of their pace (<see cref="VeryLowFactor"/>).</summary>
    public const double VeryLowShare = 0.10;

    /// <summary>How much slower a periodic reader goes while less than <see cref="LowShare"/> is left.</summary>
    public const int LowFactor = 2;

    /// <summary>How much slower a periodic reader goes while less than <see cref="VeryLowShare"/> is left, or the budget is exhausted (held).</summary>
    public const int VeryLowFactor = 4;

    /// <summary>The account's hourly GraphQL points, assumed until <c>gh api rate_limit</c> has said.</summary>
    public const int DefaultLimit = 5000;

    /// <summary>How long a refusal holds when GitHub's reset is not known (a secondary limit gives none).</summary>
    public static readonly TimeSpan UnknownReset = TimeSpan.FromMinutes(5);

    /// <summary>
    /// What GitHub last said: points left of the limit, when they come back, when it was read; and a refusal's end, with whether it was the
    /// secondary limit (a short pause that leaves the hourly points alone, so a read of points left neither ends nor lengthens it).
    /// </summary>
    /// <param name="FreedAt">When GitHub last said points were left after a refusal or a read of none, lifting the hold (#1550); null before any.</param>
    public sealed record Snapshot(int? Remaining, int? Limit, DateTimeOffset? ResetAt, DateTimeOffset? ReadAt, DateTimeOffset? RefusedUntil, bool Secondary = false, DateTimeOffset? FreedAt = null);

    private Snapshot _now = new(null, null, null, null, null);

    /// <summary>The latest snapshot.</summary>
    public Snapshot Current => Volatile.Read(ref _now);

    /// <summary>GitHub said <paramref name="remaining"/> of <paramref name="limit"/> points are left, back at <paramref name="resetAt"/>.</summary>
    public void Observe(int remaining, int? limit, DateTimeOffset? resetAt)
    {
        var at = time.GetUtcNow();
        Swap(s =>
        {
            var next = s with
            {
                Remaining = remaining,
                Limit = limit ?? s.Limit,
                ResetAt = resetAt ?? s.ResetAt,
                ReadAt = at,
                // A secondary hold is a pause of its own: points left say nothing of it. Of the hourly points, none left is a refusal to come and
                // some left ends one GitHub has lifted.
                RefusedUntil = s.Secondary && s.RefusedUntil is { } pause && pause > at ? pause
                    : remaining <= 0 ? resetAt ?? s.RefusedUntil ?? at + UnknownReset : null,
                Secondary = s.Secondary && s.RefusedUntil is { } still && still > at,
            };
            // Points left after a refusal, or after a read of none, and no hold now: GitHub let the node back in (#1550).
            var freed = remaining > 0 && next.RefusedUntil is null && (s.RefusedUntil is not null || s.Remaining is <= 0);
            return freed ? next with { FreedAt = at } : next;
        });
    }

    /// <summary>
    /// GitHub refused a call: nothing that spends points starts again until <paramref name="resetAt"/>, or the hourly reset GitHub last gave,
    /// or <see cref="UnknownReset"/> from now. A <paramref name="secondary"/> refusal holds <see cref="UnknownReset"/> from now, whatever the hour says, but never shortens a hold already in force (a call in flight when the points ran out can get the secondary answer).
    /// </summary>
    public void Refused(DateTimeOffset? resetAt, bool secondary = false)
    {
        var at = time.GetUtcNow();
        Swap(s => secondary
            ? s with { RefusedUntil = Later(s.RefusedUntil, at + UnknownReset), Secondary = true }
            : s with
            {
                Remaining = 0,
                RefusedUntil = resetAt is { } reset && reset > at ? reset : s.ResetAt is { } known && known > at ? known : at + UnknownReset,
                Secondary = false,
            });
    }

    private static DateTimeOffset Later(DateTimeOffset? a, DateTimeOffset b) => a is { } x && x > b ? x : b;

    /// <summary>Until when no call that spends points is started; null when calls may go.</summary>
    public DateTimeOffset? HeldUntil()
    {
        var until = Current.RefusedUntil;
        return until is { } held && held > time.GetUtcNow() ? held : null;
    }

    /// <summary>
    /// Whether GitHub has let the node back in since <paramref name="since"/>: no hold now, and points read left after a refusal (#1550). A step a
    /// refusal parked at a reset it captured then (the next hour's, when GraphQL's and core's windows differ) goes as soon as this is true.
    /// </summary>
    public bool FreedSince(DateTimeOffset since) => HeldUntil() is null && Current.FreedAt is { } freed && freed > since;

    /// <summary>Whether less than <see cref="LowShare"/> of the limit is left, by GitHub's last word within the hour.</summary>
    public bool Low => Factor > 1;

    /// <summary>
    /// How many times slower a periodic reader goes: 1 with enough left, <see cref="LowFactor"/> below <see cref="LowShare"/>, and
    /// <see cref="VeryLowFactor"/> below <see cref="VeryLowShare"/> or while a refusal holds (exhausted), by GitHub's last word within the hour.
    /// </summary>
    public int Factor
    {
        get
        {
            var s = Current;
            if (HeldUntil() is not null)
            {
                return VeryLowFactor;
            }
            if (s is not { Remaining: { } left, ReadAt: { } read }
                || time.GetUtcNow() - read >= TimeSpan.FromHours(1)
                || (s.ResetAt is { } reset && reset <= time.GetUtcNow()))
            {
                return 1;
            }
            var limit = s.Limit is > 0 and var l ? l : DefaultLimit;
            return left < limit * VeryLowShare ? VeryLowFactor : left < limit * LowShare ? LowFactor : 1;
        }
    }

    /// <summary>A periodic reader's wait: <paramref name="interval"/> times <see cref="Factor"/> (x2 below 30% left, x4 below 10% or exhausted).</summary>
    public TimeSpan Stretch(TimeSpan interval) => interval * Factor;

    /// <summary>Whether a gh call with <paramref name="args"/> spends GraphQL points (and so waits out a refusal).</summary>
    public static bool Spends(IReadOnlyList<string> args) =>
        args.Count > 0 && (args[0] is "pr" or "issue" or "repo" || args is ["api", "graphql", ..]);

    /// <summary>
    /// The answer to give instead of starting gh with <paramref name="args"/>, while a refusal holds; null when it may start.
    /// Said as GitHub says it, so the callers that already read a refusal (<c>rate limit</c>) read this one too.
    /// </summary>
    public string? Holds(IReadOnlyList<string> args) =>
        Spends(args) && HeldUntil() is { } until
            ? Current.Secondary
                ? string.Create(CultureInfo.InvariantCulture, $"GraphQL: secondary rate limit; pilot asks GitHub nothing more until {until.UtcDateTime:yyyy-MM-dd HH:mm}Z")
                : string.Create(CultureInfo.InvariantCulture, $"GraphQL: API rate limit already exceeded; pilot asks GitHub nothing more until {until.UtcDateTime:yyyy-MM-dd HH:mm}Z")
            : null;

    /// <summary>Reads what a finished gh call said: a refusal of the primary or secondary limit holds the calls that spend points.</summary>
    /// <returns>True when it was a refusal.</returns>
    public bool Saw(IReadOnlyList<string> args, int exit, string error)
    {
        if (exit == 0 || !Spends(args) || !IsRefusal(error))
        {
            return false;
        }
        Refused(null, secondary: error.Contains("secondary", StringComparison.OrdinalIgnoreCase));
        return true;
    }

    /// <summary>
    /// Whether a text is GitHub's rate limit, primary or secondary (REST, GraphQL, or the node's own held answer): the one reader every
    /// caller shares (GhCli.FailedAsync, MergeAnswers, LegCommander's backstop, <see cref="Saw"/>), so none misses a limit another sees (#1419).
    /// </summary>
    public static bool IsRefusal(string error) => error.Contains("rate limit", StringComparison.OrdinalIgnoreCase);

    /// <summary>The time a refusal's text says the node waits until (<see cref="Holds"/>'s "until 2026-12-02 06:26Z"), or null when it names none.</summary>
    public static DateTimeOffset? UntilIn(string text) =>
        UntilStamp().Match(text) is { Success: true } m
        && DateTimeOffset.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    [System.Text.RegularExpressions.GeneratedRegex(@"until (\d{4}-\d{2}-\d{2} \d{2}:\d{2})Z")]
    private static partial System.Text.RegularExpressions.Regex UntilStamp();

    /// <summary>A line for node.log and <c>pilot status</c>: what GitHub said is left; null when it has said nothing yet.</summary>
    public string? Line()
    {
        var s = Current;
        if (s.Remaining is not { } left)
        {
            return null;
        }
        var held = HeldUntil() is { } until ? string.Create(CultureInfo.InvariantCulture, $", refused until {until:HH:mm}Z") : "";
        var reset = s.ResetAt is { } r ? string.Create(CultureInfo.InvariantCulture, $", resets {r:HH:mm}Z") : "";
        var low = Low && held.Length == 0 ? (Factor >= VeryLowFactor ? ", low: polling at a quarter pace" : ", low: polling at half pace") : "";
        return string.Create(CultureInfo.InvariantCulture, $"GitHub says {left}{(s.Limit is { } l ? $"/{l}" : "")} GraphQL points left{reset}{held}{low}");
    }

    // The last word wins: two answers at once differ by a point or two, and the next read corrects either. No lock, no CAS loop.
    private void Swap(Func<Snapshot, Snapshot> change) => Volatile.Write(ref _now, change(Volatile.Read(ref _now)));
}
