using System.Collections.Concurrent;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>The words of the org's custom repository property that gives every flight of a repo its needs (#255).</summary>
public static class RepoNeeds
{
    /// <summary>The property: a comma-separated list of needs, as <c>gpu,data/star-removal</c>.</summary>
    public const string PropertyName = "pilot-needs";

    /// <summary>
    /// The needs of a repo's properties (name to value); none when null or without the property. A need that does not parse is left out and said in
    /// <paramref name="warnings"/>.
    /// </summary>
    public static IReadOnlyList<NodeLabels.Need> Of(IReadOnlyDictionary<string, string>? properties, ICollection<string> warnings)
    {
        var needs = new List<NodeLabels.Need>();
        if (properties is null || !properties.TryGetValue(PropertyName, out var value))
        {
            return needs;
        }
        foreach (var word in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (NodeLabels.TryParseNeed(word, out var need, out var error))
            {
                needs.Add(need);
            }
            else
            {
                warnings.Add($"the repo property {PropertyName} has a need that is left out: {error}");
            }
        }
        return needs;
    }
}

/// <summary>
/// What each repo's <see cref="RepoNeeds.PropertyName"/> read last, kept like <see cref="RepoReviewModeCache"/> keeps a review mode: <see cref="KnownFor"/>
/// when GitHub answered, <see cref="UnknownFor"/> when it did not (no needs then). A rate limit is not swallowed. In memory, on a <see cref="TimeProvider"/>.
/// </summary>
public sealed class RepoNeedsCache(IGitHub github, TimeProvider time)
{
    public static readonly TimeSpan KnownFor = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan UnknownFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (IReadOnlyList<NodeLabels.Need> Needs, bool Known, DateTimeOffset At)> _read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The needs of <paramref name="repo"/> (<c>owner/name</c>). <paramref name="warnings"/> gets what a person should read: a failed read (no needs then),
    /// and a need that does not parse, said once per read, not per create.
    /// </summary>
    public async Task<IReadOnlyList<NodeLabels.Need>> NeedsAsync(string repo, ICollection<string> warnings, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (_read.TryGetValue(repo, out var read) && now - read.At < (read.Known ? KnownFor : UnknownFor))
        {
            return read.Needs;
        }
        IReadOnlyDictionary<string, string>? properties;
        var known = true;
        try
        {
            properties = await github.RepoPropertiesAsync(repo, cancellationToken);
        }
        catch (FlightException ex) when (ex is not RateLimitedException)
        {
            properties = null;
            known = false;
            warnings.Add($"the repo property {RepoNeeds.PropertyName} of {repo} could not be read, so the flight is made with no needs from it: {ex.Message}");
        }
        var needs = RepoNeeds.Of(properties, warnings);
        _read[repo] = (needs, known, now);
        return needs;
    }
}
