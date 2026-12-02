using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #937: the one rule by which the job runner, the job tree and the sweeps tell a process from a later one that took its pid. Two starts
/// are one process when both are known and within the tolerance; an unknown start on either side never matches, so a process the node
/// cannot read (a protected one such as wininit) is never taken for one it knew.
/// </summary>
public sealed class ProcessIdentityTests
{
    private static readonly DateTimeOffset Then = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TwoKnownStartsWithinTheToleranceAreOneProcessAndFurtherApartAreTwo()
    {
        ProcessIdentity.SameStart(Then.AddMilliseconds(15), Then).ShouldBeTrue();
        ProcessIdentity.SameStart(Then - ProcessIdentity.Tolerance, Then).ShouldBeTrue();
        ProcessIdentity.SameStart(Then + ProcessIdentity.Tolerance + TimeSpan.FromMilliseconds(1), Then).ShouldBeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void AnUnknownStartOnEitherSideNeverMatches(bool actualKnown, bool expectedKnown)
    {
        ProcessIdentity.SameStart(actualKnown ? Then : null, expectedKnown ? Then : null).ShouldBeFalse();
        new ProcessIdentity(4, expectedKnown ? Then : null).Matches(actualKnown ? Then : null).ShouldBeFalse();
    }

    [Fact]
    public void AnIdentityMatchesTheProcessThatStartedWhenItSaysAndNoOther()
    {
        var known = new ProcessIdentity(4242, Then);

        known.Matches(Then.AddMilliseconds(500)).ShouldBeTrue();
        known.Matches(Then.AddMinutes(3)).ShouldBeFalse("a later process that took pid 4242");
    }
}
