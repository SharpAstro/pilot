using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The one price table (#955): list input dollars per million tokens by model, which turns weighted tokens into the dollars a card quotes.</summary>
public sealed class ModelPricesTests
{
    [Theory]
    [InlineData("claude-fable-5-2", 8.00)]
    [InlineData("claude-fable-5-1", 10.00)]
    [InlineData("claude-opus-5-5", 4.00)]
    [InlineData("claude-opus-5", 5.00)]
    [InlineData("claude-opus-4-8", 5.00)]
    [InlineData("claude-sonnet-5-5", 2.00)]
    [InlineData("claude-sonnet-4-6", 3.00)]
    [InlineData("claude-haiku-5-5", 0.10)]
    [InlineData("claude-haiku-4-5", 1.00)]
    public void AFullIdHasItsListInputPrice(string model, double price) =>
        ModelPrices.PerMillionInput(model).ShouldBe((decimal)price);

    [Theory]
    [InlineData("opus", 4.00)]
    [InlineData("sonnet", 2.00)]
    [InlineData("haiku", 0.10)]
    [InlineData("fable", 8.00)]
    [InlineData("OPUS", 4.00)]
    public void AnAliasIsTheCurrentModelOfItsFamily(string alias, double price) =>
        ModelPrices.PerMillionInput(alias).ShouldBe((decimal)price);

    [Theory]
    [InlineData("claude-opus-5-5[1m]")]
    [InlineData("claude-opus-5-5-20261101")]
    [InlineData("claude-opus-5-5-20261101[1m]")]
    public void AContextOrDateSuffixIsLeftOut(string model) =>
        ModelPrices.PerMillionInput(model).ShouldBe(4.00m);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("gpt-5")]
    [InlineData("claude-opus-3")]
    public void AModelTheTableDoesNotKnowHasNoPrice(string? model)
    {
        ModelPrices.PerMillionInput(model).ShouldBeNull();
        ModelPrices.Dollars(1_000_000, model).ShouldBeNull();
    }

    [Fact]
    public void DollarsAreTheWeightedTokensTimesThePrice()
    {
        // 100k output tokens weigh 5 times as much as input: 500k weighted tokens, so $2.00 at Opus 5.5's $4 per million.
        var usage = new MessageUsage(Input: 0, CacheCreation: 0, CacheRead: 0, Output: 100_000);
        ModelPrices.Dollars(usage.WeightedTwentieths, "claude-opus-5-5").ShouldBe(2.00m);
        ModelPrices.Dollars(usage.WeightedTwentieths, "sonnet").ShouldBe(1.00m);
        // A million input tokens is the price itself; cache reads weigh a tenth, cache writes a quarter more.
        ModelPrices.Dollars(new MessageUsage(1_000_000, 0, 0, 0).WeightedTwentieths, "claude-opus-5-5").ShouldBe(4.00m);
        ModelPrices.Dollars(new MessageUsage(0, 0, 1_000_000, 0).WeightedTwentieths, "claude-opus-5-5").ShouldBe(0.40m);
        ModelPrices.Dollars(new MessageUsage(0, 1_000_000, 0, 0).WeightedTwentieths, "claude-opus-5-5").ShouldBe(5.00m);
    }

    [Fact]
    public void TheTableSaysWhenItsPricesWereRead() => ModelPrices.PricedOn.ShouldBe("2026-11-03");
}
