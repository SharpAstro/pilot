using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

public sealed class IssuesOffTests
{
    private const string Disabled = "gh could not list the issues: the 'SharpAstro/tianwen' repository has disabled issues";
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero));

    [Fact]
    public void ARepoIsOffOnceNotedAndUntilForHasPassed()
    {
        var off = new IssuesOff(_time);
        off.IsOff("SharpAstro/tianwen").ShouldBeFalse();

        off.Noted("SharpAstro/tianwen", Disabled).ShouldBeTrue();
        off.IsOff("SharpAstro/tianwen").ShouldBeTrue();

        _time.Advance(off.For - TimeSpan.FromMinutes(1));
        off.IsOff("SharpAstro/tianwen").ShouldBeTrue();

        _time.Advance(TimeSpan.FromMinutes(2));
        off.IsOff("SharpAstro/tianwen").ShouldBeFalse();
    }

    [Fact]
    public void ANameDifferingOnlyInCaseIsTheSameRepo()
    {
        var off = new IssuesOff(_time);
        off.Noted("DrawboardLtd/SdlVulkanRenderer", Disabled);

        off.IsOff("drawboardltd/sdlvulkanrenderer").ShouldBeTrue();
    }

    [Fact]
    public void AnotherRepoAndAnotherFailureAreNotMarked()
    {
        var off = new IssuesOff(_time);
        off.Noted("SharpAstro/tianwen", Disabled);

        off.IsOff("SharpAstro/pilot").ShouldBeFalse();
        off.Noted("SharpAstro/pilot", "offline").ShouldBeFalse();
        off.IsOff("SharpAstro/pilot").ShouldBeFalse();
    }
}
