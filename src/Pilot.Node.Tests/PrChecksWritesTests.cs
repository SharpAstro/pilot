using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// <c>PrChecks</c> waits on GitHub off the command lock, so a flight row it read before an await is old by the time it writes. Storing that row
/// whole undid a review started meanwhile: the reviewer's verdict was then refused and a second review ran (#2215). Every write there changes
/// only its own part of the row as it is now.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class PrChecksWritesTests
{
    [Fact]
    public void PrChecksStoresNoWholeFlightRow()
    {
        var holding = Directory.GetFiles(Path.Combine(CardKindTests.Src.Value, "Pilot.Node", "Flights"), "PrChecks*.cs")
            .Where(file => File.ReadAllText(file).Contains("PutFlight(", StringComparison.Ordinal))
            .Select(Path.GetFileName);

        holding.ShouldBeEmpty(
            "PrChecks must write a flight with state.UpdateFlight, changing only its own part: the file waits on GitHub off the command lock, and a whole row read before an await undoes other writers (#2215)");
    }
}
