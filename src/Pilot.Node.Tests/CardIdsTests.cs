using System.Text.RegularExpressions;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A card id has two shapes, c&lt;n&gt; and &lt;flight code&gt;c&lt;n&gt;, and <see cref="CardIds"/> is the one place that reads either.</summary>
public sealed class CardIdsTests
{
    [Theory]
    [InlineData("c1", null, 1)]
    [InlineData("c12854", null, 12854)]
    [InlineData("PIL1410c3", "PIL1410", 3)]
    [InlineData("TIA1611ac2", "TIA1611a", 2)]
    [InlineData("TIA1611cc1", "TIA1611c", 1)]
    [InlineData("TIA1611c3", "TIA1611", 3)]
    [InlineData("pil1410c3", "pil1410", 3)]
    public void BothShapesAreAccepted(string id, string? flight, int number)
    {
        CardIds.IsCardId(id).ShouldBeTrue();
        CardIds.TryParse(id, out var f, out var n).ShouldBeTrue();
        f.ShouldBe(flight);
        n.ShouldBe(number);
    }

    [Theory]
    [InlineData("PIL1410")]
    [InlineData("c")]
    [InlineData("cx1")]
    [InlineData("c-1")]
    [InlineData("1410c3")]
    [InlineData("PIL1410c")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" c1")]
    [InlineData("c1 ")]
    [InlineData("xc1")]
    [InlineData("c99999999999")]
    [InlineData("c1\n")]
    public void ANonIdIsRejected(string text)
    {
        CardIds.IsCardId(text).ShouldBeFalse();
        CardIds.TryParse(text, out var flight, out var number).ShouldBeFalse();
        flight.ShouldBeNull();
        number.ShouldBe(0);
    }

    [Fact]
    public void NullIsNotAnId() => CardIds.IsCardId(null).ShouldBeFalse();

    [Fact]
    public void TheHelpersWriteWhatTryParseReads()
    {
        CardIds.NodeWide(7).ShouldBe("c7");
        CardIds.ForFlight("PIL1410", 3).ShouldBe("PIL1410c3");
        CardIds.TryParse(CardIds.ForFlight("TIA1611c", 1), out var flight, out var number).ShouldBeTrue();
        flight.ShouldBe("TIA1611c");
        number.ShouldBe(1);
    }

    [Theory]
    [InlineData("see c12 now", "c12")]
    [InlineData("see PIL1410c3 now", "PIL1410c3")]
    [InlineData("(TIA1611cc1)", "TIA1611cc1")]
    public void TheWordPatternFindsAnIdAsAWholeWord(string text, string expected) =>
        Regex.Match(text, CardIds.WordPattern).Value.ShouldBe(expected);

    [Theory]
    [InlineData("abc12")]
    [InlineData("c12x")]
    [InlineData("1c12")]
    public void TheWordPatternFindsNothingInsideALongerWord(string text) =>
        Regex.IsMatch(text, CardIds.WordPattern).ShouldBeFalse();

    [Fact]
    public void WithinOneShapeCardsCompareByCountAndAcrossShapesNeverDo()
    {
        CardIds.CompareWithinShape("c2", "c10").ShouldBeLessThan(0);
        CardIds.CompareWithinShape("PIL1410c3", "PIL1410c2").ShouldBeGreaterThan(0);
        CardIds.CompareWithinShape("PIL1410c3", "c34273").ShouldBe(0);
        CardIds.CompareWithinShape("PIL1410c3", "PIL1411c9").ShouldBe(0);
    }

    [Theory]
    [InlineData("see c12.", "c12")]
    [InlineData("PIL1410c3's", "PIL1410c3")]
    [InlineData("(TIA1611cc3)", "TIA1611cc3")]
    public void FreeTextFindsAnIdWithoutItsPunctuation(string text, string id) =>
        CardIds.FreeText().Match(text).Value.ShouldBe(id);

    [Theory]
    [InlineData("deadbeef1c3")]
    [InlineData("abc12")]
    [InlineData("pil1410c3")]
    [InlineData("_c12")]
    [InlineData("c12x")]
    public void FreeTextTakesNoLowerCaseHashOrEmbeddedId(string text) =>
        CardIds.FreeText().IsMatch(text).ShouldBeFalse();
}
