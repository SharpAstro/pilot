using System.Collections.Concurrent;
using System.Text.Json;

namespace Pilot.Node.Flights;

/// <summary>
/// How much of a repo's PRs the node reviews by itself, from the org's custom repository property <see cref="RepoReviewModes.PropertyName"/>:
/// <see cref="Off"/> reviews nothing, <see cref="Flights"/> (the default) only the PRs of the node's own flights, <see cref="OpenPrs"/>
/// every open PR head.
/// </summary>
public enum RepoReviewMode
{
    Off,
    Flights,
    OpenPrs,
}

/// <summary>The words of the property and the pure reader of GitHub's answer.</summary>
public static class RepoReviewModes
{
    public const string PropertyName = "pilot-review";

    public const string OffWord = "off";

    public const string FlightsWord = "flights";

    public const string OpenPrsWord = "open-prs";

    /// <summary>
    /// The mode in <c>gh api repos/&lt;owner&gt;/&lt;name&gt;/properties/values</c>'s answer, <c>[{property_name, value}]</c>: only the exact words count;
    /// an unset property, a null or unknown value, an empty list, no answer or anything that is no such list reads as <see cref="RepoReviewMode.Flights"/>.
    /// </summary>
    public static RepoReviewMode Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return RepoReviewMode.Flights;
        }
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return RepoReviewMode.Flights;
            }
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("property_name", out var name) && name.ValueKind == JsonValueKind.String
                    && item.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.String)
                {
                    values[name.GetString() ?? ""] = value.GetString() ?? "";
                }
            }
            return ModeOf(values);
        }
        catch (JsonException)
        {
            return RepoReviewMode.Flights;
        }
    }

    /// <summary>The mode of a repo's properties (name to value); null, or no such property, or any word but the three, is <see cref="RepoReviewMode.Flights"/>.</summary>
    public static RepoReviewMode ModeOf(IReadOnlyDictionary<string, string>? properties) =>
        properties is not null && properties.TryGetValue(PropertyName, out var word)
            ? word switch { OffWord => RepoReviewMode.Off, OpenPrsWord => RepoReviewMode.OpenPrs, _ => RepoReviewMode.Flights }
            : RepoReviewMode.Flights;
}

/// <summary>
/// What each repo's <see cref="RepoReviewMode"/> read last: kept <see cref="KnownFor"/>; a failed or null read counts as
/// <see cref="RepoReviewMode.Flights"/> and is asked again after <see cref="UnknownFor"/>. In memory, on a <see cref="TimeProvider"/>.
/// </summary>
public sealed class RepoReviewModeCache(IGitHub github, TimeProvider time)
{
    public static readonly TimeSpan KnownFor = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (RepoReviewMode Mode, bool Known, DateTimeOffset At)> _read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The mode of <paramref name="repo"/> (<c>owner/name</c>); a rate limit is not swallowed, it is GitHub saying wait.</summary>
    public async Task<RepoReviewMode> ModeAsync(string repo, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_read.TryGetValue(repo, out var read) && now - read.At < (read.Known ? KnownFor : UnknownFor))
        {
            return read.Mode;
        }
        IReadOnlyDictionary<string, string>? properties;
        try
        {
            properties = await github.RepoPropertiesAsync(repo, cancellationToken);
        }
        catch (FlightException ex) when (ex is not RateLimitedException)
        {
            properties = null;
        }
        var mode = RepoReviewModes.ModeOf(properties);
        _read[repo] = (mode, properties is not null, now);
        return mode;
    }
}
