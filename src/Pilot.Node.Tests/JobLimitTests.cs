using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Node;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The job limits (PIL986): max-jobs and jobs-per-repo take a number, auto or auto:&lt;n&gt;, one parse and one spelling.</summary>
public sealed class JobLimitTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2jl-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            TestDirs.DeleteTree(_root);
        }
    }

    [Fact]
    public async Task ANodeStartedOnSavedAutoSettingsRunsItsJobsByTheFit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(ct, maxJobs: new JobLimit(4, true), saved: new NodeSettings { JobsPerRepo = new JobLimit(3, true) });

        var jobs = node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        (jobs.MaxRunning, jobs.AutoJobs, jobs.JobsPerRepo, jobs.AutoJobsPerRepo).ShouldBe((4, true, 3, true));
    }

    [Fact]
    public async Task ANodeStartedOnNumbersKeepsTheAutoSwitchesOff()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var node = await NodeHarness.StartAsync(ct, maxJobs: new JobLimit(2), saved: new NodeSettings { JobsPerRepo = new JobLimit(1) });

        var jobs = node.App.Services.GetRequiredService<Pilot.Node.Flights.JobRunner>();
        (jobs.MaxRunning, jobs.AutoJobs, jobs.JobsPerRepo, jobs.AutoJobsPerRepo).ShouldBe((2, false, 1, false));
    }

    [Theory]
    [InlineData("auto", 8, true)]
    [InlineData("auto:4", 4, true)]
    [InlineData("5", 5, false)]
    public void TheCommandLineTakesAutoForMaxJobs(string text, int count, bool auto)
    {
        var parsed = NodeCommandLine.Build(Stream.Null, TextWriter.Null, TextWriter.Null, "pilot-node").Parse(["--max-jobs", text]);

        parsed.Errors.ShouldBeEmpty();
        parsed.GetValue<JobLimit>("--max-jobs").ShouldBe(new JobLimit(count, auto));
    }

    [Fact]
    public void TheCommandLineRefusesAWrongMaxJobsNamingTheForms()
    {
        var parsed = NodeCommandLine.Build(Stream.Null, TextWriter.Null, TextWriter.Null, "pilot-node").Parse(["--max-jobs", "many"]);

        parsed.Errors.Select(e => e.Message).ShouldContain(m => m.Contains("auto:<n>"));
    }

    [Theory]
    [InlineData("3", 3, false)]
    [InlineData("64", 64, false)]
    [InlineData("auto", 8, true)]
    [InlineData("AUTO", 8, true)]
    [InlineData("auto:4", 4, true)]
    [InlineData("auto:64", 64, true)]
    public void MaxJobsTakesANumberAutoOrAutoWithACeiling(string text, int count, bool auto) =>
        JobLimit.Parse(text, 1, 64, JobLimit.MaxJobsAutoCeiling).ShouldBe(new JobLimit(count, auto));

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    [InlineData("-1")]
    [InlineData("lots")]
    [InlineData("")]
    [InlineData("auto:")]
    [InlineData("auto:0")]
    [InlineData("auto:65")]
    [InlineData("auto4")]
    public void MaxJobsRefusesAnythingElse(string text) => JobLimit.Parse(text, 1, 64, JobLimit.MaxJobsAutoCeiling).ShouldBeNull();

    [Theory]
    [InlineData("0", 0, false)]
    [InlineData("16", 16, false)]
    [InlineData("auto", 3, true)]
    [InlineData("auto:2", 2, true)]
    public void JobsPerRepoTakesZeroToSixteenAutoOrAutoWithACeiling(string text, int count, bool auto) =>
        JobLimit.Parse(text, 0, 16, JobLimit.JobsPerRepoAutoCeiling).ShouldBe(new JobLimit(count, auto));

    [Theory]
    [InlineData("17")]
    [InlineData("auto:0")]
    [InlineData("auto:17")]
    public void JobsPerRepoRefusesWhatIsOutOfRange(string text) => JobLimit.Parse(text, 0, 16, JobLimit.JobsPerRepoAutoCeiling).ShouldBeNull();

    [Theory]
    [InlineData("auto")]
    [InlineData("auto:4")]
    [InlineData("5")]
    public void TheTextFormReadsBackAsItWasWritten(string text) =>
        JobLimit.Parse(text, 1, 64, JobLimit.MaxJobsAutoCeiling).ShouldNotBeNull().Text(JobLimit.MaxJobsAutoCeiling).ShouldBe(text);

    [Fact]
    public void TheFileKeepsANumberAsANumberAndAutoAsAString()
    {
        var file = Path.Combine(_root, NodeSettings.FileName);
        new NodeSettings { MaxJobs = new JobLimit(4, true), JobsPerRepo = new JobLimit(3, true) }.Write(file);

        var root = JsonNode.Parse(File.ReadAllText(file)).ShouldBeOfType<JsonObject>();
        (root["max-jobs"]?.GetValue<string>(), root["jobs-per-repo"]?.GetValue<string>()).ShouldBe(("auto:4", "auto"));
        var read = NodeSettings.Read(file);
        (read.MaxJobs, read.JobsPerRepo).ShouldBe(((JobLimit?)new JobLimit(4, true), (JobLimit?)new JobLimit(3, true)));

        new NodeSettings { MaxJobs = 3, JobsPerRepo = 0 }.Write(file);
        root = JsonNode.Parse(File.ReadAllText(file)).ShouldBeOfType<JsonObject>();
        (root["max-jobs"]?.GetValueKind(), root["jobs-per-repo"]?.GetValueKind()).ShouldBe((System.Text.Json.JsonValueKind.Number, System.Text.Json.JsonValueKind.Number));
        read = NodeSettings.Read(file);
        (read.MaxJobs, read.JobsPerRepo).ShouldBe(((JobLimit?)new JobLimit(3), (JobLimit?)new JobLimit(0)));
    }

    [Fact]
    public void ASetRefusesAWrongValueNamingTheFormsItTakes()
    {
        NodeSettings.With(new NodeSettings(), "max-jobs", ["many"]).Error.ShouldBe("max-jobs takes a number, 1 to 64, auto, or auto:<n> for a ceiling of n, 1 to 64");
        NodeSettings.With(new NodeSettings(), "jobs-per-repo", ["17"]).Error.ShouldBe("jobs-per-repo takes the most jobs of one repo the node runs at once, 0 to 16 (0 for no limit), auto, or auto:<n> for a ceiling of n, 1 to 16");
        NodeSettings.With(new NodeSettings(), "max-jobs", ["auto:4"]).Settings.ShouldNotBeNull().MaxJobs.ShouldBe(new JobLimit(4, true));
    }
}
