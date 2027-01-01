using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>A node's watchtower in words, the same for the Fleet page and <c>pilot nodes</c>.</summary>
public static class WatchtowerWords
{
    /// <summary>The mark a node whose watchtower keeps ending wears.</summary>
    public const string ChurningMark = "⚠ watchtower churning";

    /// <summary>
    /// <c>watchtower idle · 3a1b2c3d · 2 h · 41k/200k · 3 started in 24 h</c>; null when the node keeps none.
    /// A churning one adds its typical lifetime after its last reply and why the last one ended.
    /// </summary>
    public static string? Line(WatchtowerHealth? health, DateTimeOffset now)
    {
        if (health is null)
        {
            return null;
        }
        var parts = new List<string>();
        if (health.Down is { } down)
        {
            // The id, age and context of one that has ended say nothing about what comes.
            parts.Add(Down(down, now));
        }
        else
        {
            parts.Add(health.State is { } state ? $"watchtower {state.ToString().ToLowerInvariant()}" : "no watchtower now");
            if (health.Id is { Length: > 0 } id)
            {
                parts.Add(id.Length > 8 ? id[..8] : id);
            }
            if (health.StartedAt is { } started)
            {
                parts.Add(Age(now - started));
            }
            if (health.ContextWindow > 0)
            {
                parts.Add($"{health.ContextTokens / 1000}k/{health.ContextWindow / 1000}k");
            }
        }
        parts.Add($"{health.StartsLast24h} started in 24 h");
        if (health.Churning)
        {
            if (health.TypicalLifetimeAfterReply is { } lifetime)
            {
                parts.Add($"typically ends {Age(lifetime)} after its last reply");
            }
            if (health.Down is null && health.LastEndedBecause is { Length: > 0 } because)
            {
                parts.Add($"last ended: {because}");
            }
        }
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// A watchtower that does not run, in one sentence with no full stop: <c>the watchtower has not been running since 12:47 (pilot was updated
    /// or restarted); the node starts it at 15:00</c>. It says that one is starting only while one is (#2301).
    /// </summary>
    public static string Down(WatchtowerDown down, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        var since = down.Since is { } at ? $" since {LocalMoment.Of(at, now, zone)}" : "";
        var why = down.EndedBecause is { Length: > 0 } because ? $" ({Because(because)})" : "";
        if (down.Starting == true)
        {
            return $"the watchtower is starting; it was not running{since}{why}";
        }
        var stands = down.Since is null ? "is not running" : "has not been running";
        return $"the watchtower {stands}{since}{why}{(Next(down, now, zone) is { } next ? "; " + next : "")}{ByMessage(down)}";
    }

    /// <summary><see cref="Down"/> as a sentence of its own, as the chat and the Tasks panel show it: a capital and a full stop.</summary>
    public static string Sentence(WatchtowerDown down, DateTimeOffset now, TimeZoneInfo? zone = null)
    {
        var said = Down(down, now, zone);
        return $"{char.ToUpperInvariant(said[0])}{said[1..]}.";
    }

    /// <summary>The summary of the Handled line a held start raises: when the node starts it, whatever holds it.</summary>
    public static string Held(WatchtowerDown down, DateTimeOffset now, TimeZoneInfo? zone = null) =>
        $"The watchtower waits to start{(Next(down, now, zone) is { } next ? "; " + next : "")}{ByMessage(down)}.";

    private static string ByMessage(WatchtowerDown down) => down.MessageStarts == true ? "; " + MessageStarts : "";

    /// <summary>What a watchtower that a message starts is said to do besides what it waits for.</summary>
    public const string MessageStarts = "a message from the person starts it at once";

    private static string? Next(WatchtowerDown down, DateTimeOffset now, TimeZoneInfo? zone) =>
        down.NextLook == true ? "the node starts it at its next look"
        : down.StartsAt is { } at ? $"the node starts it at {LocalMoment.Of(at, now, zone)}{(down.AtLatest == true ? " at the latest" : "")}"
        : down.WaitsFor;

    private static string Because(string endedBecause) =>
        endedBecause.StartsWith(SessionEndReasons.NodeStopped, StringComparison.Ordinal) ? "pilot was updated or restarted" : endedBecause;

    /// <summary>The line a node that did not answer gets.</summary>
    public const string NotReached = "—";

    public static string Age(TimeSpan span) =>
        span < TimeSpan.Zero ? "0 s"
        : span.TotalSeconds < 90 ? $"{(int)span.TotalSeconds} s"
        : span.TotalMinutes < 90 ? $"{(int)span.TotalMinutes} min"
        : span.TotalHours < 48 ? $"{(int)span.TotalHours} h"
        : $"{(int)span.TotalDays} d";
}
