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

    [Theory]
    [InlineData("Set up job", "Failed to download action 'https://api.github.com/repos/actions/checkout/zipball/abc'. Error: The remote server returned an error: (503) Server Unavailable. github.com")]
    [InlineData("Run actions/setup-dotnet@v5", "##[error]Error: connect ETIMEDOUT 140.82.112.3:443")]
    [InlineData("Run actions/cache@v5", "##[error]getaddrinfo EAI_AGAIN pipelines.actions.githubusercontent.com")]
    public void EachSetupStepKindGivesAVerdict(string step, string text)
    {
        var v = NetworkSetupFailure.Read(Line("build", step, text)).ShouldNotBeNull();
        v.Job.ShouldBe("build");
        v.Step.ShouldBe(step);
    }

    [Theory]
    [InlineData("fatal: Could not connect to server")]
    [InlineData("Failed to connect to github.com port 443")]
    [InlineData("Could not resolve host: github.com")]
    [InlineData("Connection timed out")]
    [InlineData("Connection reset by peer")]
    [InlineData("error: RPC failed; curl 56 OpenSSL SSL_read")]
    [InlineData("fatal: early EOF")]
    [InlineData("fatal: fetch-pack: unexpected disconnect while reading sideband packet")]
    [InlineData("fatal: fetch-pack: invalid index-pack output")]
    [InlineData("fatal: bad pack header")]
    [InlineData("Error: ECONNRESET")]
    [InlineData("Error: socket hang up")]
    [InlineData("Unable to connect to server")]
    [InlineData("fatal: unable to access 'https://github.com/x/y/': The requested URL returned error: 502")]
    [InlineData("github.com answered 503")]
    [InlineData("HTTP/2 504")]
    public void EachNetworkLineFormGivesAVerdictInCheckout(string text) =>
        NetworkSetupFailure.Read(Line("build", "Run actions/checkout@v7", text)).ShouldNotBeNull();

    [Theory]
    [InlineData("Run actions/checkout@v7", "Server answered 500 for the widget")]
    [InlineData("Run actions/checkout@v7", "Everything is fine")]
    [InlineData("Run dotnet test", "fatal: Could not connect to server")]
    public void NearMissesGiveNone(string step, string text) =>
        NetworkSetupFailure.Read(Line("build", step, text)).ShouldBeNull();

    [Fact]
    public void ASignatureInAStepAfterARepoStepGivesNone() =>
        NetworkSetupFailure.Read(string.Join('\n',
            Line("build", "Run dotnet build", "Building"),
            Line("build", "Run actions/cache@v5", "##[error]Error: ECONNRESET"))).ShouldBeNull();
}
