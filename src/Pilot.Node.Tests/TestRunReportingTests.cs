using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #964: PIL801's whole-suite run printed nothing for 22 minutes and could not be told from a hang. A dotnet test job gets a line per test
/// and a hang timeout that names the stuck test, and an allowed whole suite leaves the Slow tests to CI. Pure: command text only.
/// </summary>
public sealed class TestRunReportingTests
{
    private const string Both = TestRunReporting.Progress + " " + TestRunReporting.HangGuard;

    [Fact]
    public void AFilteredRunGetsALinePerTestAndAHangTimeout() =>
        TestRunReporting.With("dotnet test Pilot.Node.Tests -c Release --no-build --filter FullyQualifiedName~Foo", platform: false, wholeSuite: false)
            .ShouldBe($"dotnet test Pilot.Node.Tests -c Release --no-build --filter FullyQualifiedName~Foo {Both}");

    [Fact]
    public void AnAllowedWholeSuiteLeavesTheSlowTestsOutAndAFilteredOneKeepsItsFilter()
    {
        TestRunReporting.With("cd src && dotnet test Pilot.Node.Tests -c Release --no-build", platform: false, wholeSuite: true)
            .ShouldBe($"cd src && dotnet test Pilot.Node.Tests -c Release --no-build {TestRunReporting.NoSlow} {Both}");
        TestRunReporting.With("dotnet test X --filter Category=Slow", platform: false, wholeSuite: true)
            .ShouldBe($"dotnet test X --filter Category=Slow {Both}");
    }

    [Fact]
    public void WhatTheRunAlreadySaysIsKept()
    {
        TestRunReporting.With("dotnet test X --filter A --logger trx", platform: false, wholeSuite: false)
            .ShouldBe($"dotnet test X --filter A --logger trx {TestRunReporting.HangGuard}");
        TestRunReporting.With("dotnet test X --filter A --blame-hang-timeout 2m", platform: false, wholeSuite: false)
            .ShouldBe($"dotnet test X --filter A --blame-hang-timeout 2m {TestRunReporting.Progress}");
        TestRunReporting.With("dotnet test X --filter A -l 'console;verbosity=detailed' --blame-hang-timeout 2m", platform: false, wholeSuite: false)
            .ShouldBe("dotnet test X --filter A -l 'console;verbosity=detailed' --blame-hang-timeout 2m");
    }

    [Fact]
    public void RunSettingsAfterADoubleDashStayLast() =>
        TestRunReporting.With("dotnet test X --filter A -- RunConfiguration.MaxCpuCount=1", platform: false, wholeSuite: false)
            .ShouldBe($"dotnet test X --filter A {Both} -- RunConfiguration.MaxCpuCount=1");

    [Fact]
    public void ATestingPlatformRunAndOtherCommandsAreLeftAlone()
    {
        TestRunReporting.With("dotnet test --project X --filter-class Foo", platform: false, wholeSuite: false).ShouldBe("dotnet test --project X --filter-class Foo");
        TestRunReporting.With("dotnet test X --filter A", platform: true, wholeSuite: false).ShouldBe("dotnet test X --filter A");
        TestRunReporting.With("dotnet build Pilot.slnx -c Release", platform: false, wholeSuite: false).ShouldBe("dotnet build Pilot.slnx -c Release");
    }

    [Fact]
    public void EachTestSegmentOfALineIsGivenItsOwn() =>
        TestRunReporting.With("dotnet build X && dotnet test A --filter B && dotnet test C --filter D", platform: false, wholeSuite: false)
            .ShouldBe($"dotnet build X && dotnet test A --filter B {Both} && dotnet test C --filter D {Both}");
}
