using System.Text.RegularExpressions;

namespace Pilot.Node.Sessions;

/// <summary>
/// The one price table (#955): the list input price in dollars per million tokens by model, which turns weighted tokens
/// (<see cref="MessageUsage.WeightedTwentieths"/>, whose ratios already carry the price of cache writes, cache reads and output against input)
/// into the dollars a card quotes. Taken from the claude-api skill's "Current Models" table, cached by it on 2026-11-03; a price changed
/// since shows here only when this table is. A model the table does not know has no price, so a card then quotes tokens and no dollars.
/// </summary>
public static partial class ModelPrices
{
    /// <summary>When the prices below were read (the date the claude-api skill's table says it was cached).</summary>
    public const string PricedOn = "2026-11-03";

    // Input dollars per million tokens, by exact model id. Output is 5 times it on every model of the table, which the weighting carries.
    private static readonly Dictionary<string, decimal> ById = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude-fable-5-2"] = 8.00m,
        ["claude-mythos-5-2"] = 8.00m,
        ["claude-fable-5-1"] = 10.00m,
        ["claude-mythos-5-1"] = 10.00m,
        ["claude-fable-5"] = 10.00m,
        ["claude-opus-5-5"] = 4.00m,
        ["claude-opus-5"] = 5.00m,
        ["claude-opus-4-8"] = 5.00m,
        ["claude-opus-4-7"] = 5.00m,
        ["claude-opus-4-6"] = 5.00m,
        ["claude-sonnet-5-5"] = 2.00m,
        ["claude-sonnet-5"] = 2.00m,
        ["claude-sonnet-4-6"] = 3.00m,
        ["claude-haiku-5-5"] = 0.10m,
        ["claude-haiku-4-5"] = 1.00m,
    };

    // Claude Code's aliases name the current model of the family: what a leg or a role says when it says "opus".
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["opus"] = "claude-opus-5-5",
        ["sonnet"] = "claude-sonnet-5-5",
        ["haiku"] = "claude-haiku-5-5",
        ["fable"] = "claude-fable-5-2",
    };

    [GeneratedRegex(@"(\[[^\]]*\])$|-\d{8}$")]
    private static partial Regex Suffix();

    /// <summary>The list input price per million tokens of <paramref name="model"/> (an alias or a full id, with an optional <c>[1m]</c> or date suffix); null for a model the table does not know.</summary>
    public static decimal? PerMillionInput(string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return null;
        }
        var id = model.Trim();
        // A suffix is taken off once from the end, twice at most: "claude-opus-5-5-20260401[1m]".
        for (var i = 0; i < 2; i++)
        {
            id = Suffix().Replace(id, "");
        }
        if (Aliases.TryGetValue(id, out var current))
        {
            id = current;
        }
        return ById.TryGetValue(id, out var price) ? price : null;
    }

    /// <summary>The dollars <paramref name="weightedTwentieths"/> cost on <paramref name="model"/>; null for a model with no price.</summary>
    public static decimal? Dollars(long weightedTwentieths, string? model) =>
        PerMillionInput(model) is { } price ? weightedTwentieths / 20m / 1_000_000m * price : null;
}
