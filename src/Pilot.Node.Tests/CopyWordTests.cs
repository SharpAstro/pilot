using Pilot.Commands;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A name from elsewhere in a line that a person copies into a shell.</summary>
public sealed class CopyWordTests
{
    [Theory]
    [InlineData("results.zip", "results.zip")]
    [InlineData("captures/home-1.png", "captures/home-1.png")]
    [InlineData("TestResults\\run_2.trx", "\"TestResults\\run_2.trx\"")]
    [InlineData("a,b.txt", "\"a,b.txt\"")]
    [InlineData("x=1.log", "\"x=1.log\"")]
    [InlineData("a\\\\b", null)]
    [InlineData("a home page.png", "\"a home page.png\"")]
    [InlineData("", null)]
    [InlineData("--out", null)]
    [InlineData("/s", null)]
    [InlineData("@file", null)]
    [InlineData(" x", null)]
    [InlineData("x ", null)]
    [InlineData("a b\\", null)]
    [InlineData("a;b", null)]
    [InlineData("a&b", null)]
    [InlineData("a|b", null)]
    [InlineData("$(a)", null)]
    [InlineData("`a`", null)]
    [InlineData("%a%", null)]
    [InlineData("a\"b", null)]
    [InlineData("a'b", null)]
    [InlineData("a\nb", null)]
    [InlineData("a!b", null)]
    [InlineData("a^b", null)]
    [InlineData("a>b", null)]
    [InlineData("\u00fcber.png", null)]
    public void ANameIsOneWordOrNotInTheLine(string name, string? word) => CopyWord.Of(name).ShouldBe(word);
}
