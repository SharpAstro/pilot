using System.Globalization;
using Pilot.Contracts;

namespace Pilot.Ui;

/// <summary>
/// The words and numbers of the watchtower chat's meter (PIL1859), from the session row of the node's page: the context used of its window, where the
/// idle watchtower is compacted and what it has spent, in <see cref="SessionLine"/>'s own formatters so the chat and the Sessions page say it alike.
/// </summary>
internal static class ChatMeter
{
    /// <summary>The share of the window used, 0 to 1; 0 where the window is not known.</summary>
    public static float Fraction(SessionRow row) => row.ContextWindow > 0 ? Math.Clamp((float)row.ContextTokens / row.ContextWindow, 0f, 1f) : 0f;

    /// <summary>Whether the context is at or past the share the node compacts at: the meter then says near full and takes the warning colour.</summary>
    public static bool Near(SessionRow row, double? compactShare) => compactShare is { } share && row.ContextWindow > 0 && Fraction(row) * 100d >= share;

    /// <summary>
    /// "context 118k of 200k (59%) · compacts at 60% when idle · spend 4.2M over 2 d"; at or past the share, "context 184k of 200k (92%) · near full,
    /// compacts at 60% when idle · spend ...". With no share the compact part is left out, and with no start the spend has no span.
    /// </summary>
    public static string Words(SessionRow row, double? compactShare, DateTimeOffset now)
    {
        var parts = new List<string> { $"context {SessionLine.Tokens(row.ContextTokens)} of {SessionLine.Tokens(row.ContextWindow)} ({SessionLine.Percent(Fraction(row))})" };
        if (compactShare is { } share)
        {
            var at = $"compacts at {share.ToString("0.#", CultureInfo.InvariantCulture)}% when idle";
            parts.Add(Near(row, compactShare) ? $"near full, {at}" : at);
        }
        var spend = $"spend {SessionLine.Tokens(row.SpendWeighted)}";
        parts.Add(row.StartedAt > DateTimeOffset.UnixEpoch ? $"{spend} over {SessionLine.Span(now - row.StartedAt)}" : spend);
        return string.Join(" · ", parts);
    }

    /// <summary>The words as the leaves that wrap: one each, but the span the spend is over ("over 2 d") whole, so its unit is never left on a line of its own.</summary>
    public static string[] Pieces(string words)
    {
        var over = words.LastIndexOf(" over ", StringComparison.Ordinal);
        var before = (over < 0 ? words : words[..over]).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return over < 0 ? before : [.. before, words[(over + 1)..]];
    }

    /// <summary>
    /// The words on hover: <paramref name="words"/> and the node's other rule, that a watchtower left idle is compacted under its share too once it holds
    /// more than a given context. Just the words where the page does not say that rule (an older node).
    /// </summary>
    public static string Whole(string words, int? idleMinutes, long? above) =>
        idleMinutes is { } minutes && above is { } tokens
            ? $"{words}. Also compacted once idle for {minutes} min with more than {SessionLine.Tokens(tokens)} of context."
            : words;

    /// <summary>The bar of a terminal's meter line: ten cells, filled in proportion.</summary>
    public static string CellBar(SessionRow row)
    {
        var filled = (int)Math.Round(Fraction(row) * 10f, MidpointRounding.AwayFromZero);
        return "[" + new string('#', filled) + new string('-', 10 - filled) + "]";
    }
}
