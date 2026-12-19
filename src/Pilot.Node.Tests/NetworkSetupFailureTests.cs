using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

public sealed class NetworkSetupFailureTests
{
    private static string Fixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", "failed-run-log-checkout-network.log"));

    private static string Unknown(string log) =>
        string.Join('\n', log.Split('\n').Select(l => l.Split('\t') is { Length: >= 3 } p ? $"{p[0]}\tUNKNOWN STEP\t{string.Join('\t', p[2..])}" : l));

    private static string GateOnly() =>
        string.Join('\n', Fixture().Split('\n').Where(l => l.StartsWith("gate\t", StringComparison.Ordinal)));

    private static string Line(string job, string step, string text) => $"{job}\t{step}\t2026-12-18T20:03:00.0000000Z {text}";

    [Fact]
    public void TheRecordedLogReadsAsACheckoutNetworkFailure()
    {
        var v = NetworkSetupFailure.Read(Fixture()).ShouldNotBeNull();
        v.Job.ShouldBe("changes");
        v.Step.ShouldContain("actions/checkout@v7");
        v.Line.ShouldContain("Could not connect to server");
        v.Line.ShouldNotContain("##[error]");
    }

    [Fact]
    public void UnknownStepColumnsReadTheSameFromTheGroupLines()
    {
        var v = NetworkSetupFailure.Read(Unknown(Fixture())).ShouldNotBeNull();
        v.Job.ShouldBe("changes");
        v.Step.ShouldContain("actions/checkout@v7");
        v.Line.ShouldContain("Could not connect to server");
    }

    [Fact]
    public void NamedFailedJobsAreHeldToTheLog()
    {
        NetworkSetupFailure.Read(Fixture(), ["changes", "gate"]).ShouldNotBeNull();
        NetworkSetupFailure.Read(Fixture(), ["changes", "gate", "build (ubuntu-latest)"]).ShouldBeNull();
    }

    [Fact]
    public void TheGateAloneIsNoVerdict() => NetworkSetupFailure.Read(GateOnly()).ShouldBeNull();

    [Fact]
    public void AFailedTestInTheLogGivesNone()
    {
        var log = Fixture() + "\n" + string.Join('\n',
            Line("build (ubuntu-latest)", "Run dotnet test", "  Failed Ns.Class.Method [10 ms]"),
            Line("build (ubuntu-latest)", "Run dotnet test", "  Error Message:"),
            Line("build (ubuntu-latest)", "Run dotnet test", "   Assert.True() Failure"));
        NetworkSetupFailure.Read(log).ShouldBeNull();
    }

    [Fact]
    public void ACompilerErrorInTheLogGivesNone()
    {
        var log = Fixture() + "\n" + Line("build (ubuntu-latest)", "Run dotnet build", "Foo.cs(1,1): error CS1002: ; expected");
        NetworkSetupFailure.Read(log).ShouldBeNull();
    }

    [Fact]
    public void ANetworkLineInARepoStepAfterACheckoutThatPassedGivesNone()
    {
        var log = string.Join('\n',
            Line("build", "Run actions/checkout@v7", "Syncing repository: SharpAstro/pilot"),
            Line("build", "Run dotnet test", "##[group]Run dotnet test"),
            Line("build", "Run dotnet test", "##[error]fatal: Could not connect to server"),
            Line("build", "Run dotnet test", "##[error]Process completed with exit code 1."));
        NetworkSetupFailure.Read(log).ShouldBeNull();
    }

    [Fact]
    public void AnEmptyOrNullLogGivesNone()
    {
        NetworkSetupFailure.Read(null).ShouldBeNull();
        NetworkSetupFailure.Read("").ShouldBeNull();
    }
}
