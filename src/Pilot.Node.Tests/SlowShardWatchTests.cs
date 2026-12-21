using System.Text.RegularExpressions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The slow job's Test step runs under build/slow_watch.py (pilot #1986): a sampler that leaves evidence off the VM and a watchdog that
/// fails the step before the job's own limit, so the diagnostic steps run. No timeout is raised. File reads only.
/// </summary>
[Trait("Category", InvariantTraitTests.Invariant)]
public sealed class SlowShardWatchTests
{
    private static string[] Workflow()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, ".github", "workflows", "dotnet.yml");
            if (File.Exists(file) && File.Exists(Path.Combine(dir.FullName, "src", "Pilot.slnx")))
            {
                return File.ReadAllLines(file);
            }
        }
        throw new InvalidOperationException("no repo root holding src/Pilot.slnx and .github/workflows/dotnet.yml above the test's directory");
    }

    /// <summary>The lines of the slow job (from "  slow:" to the next two-space-indented key).</summary>
    private static List<string> SlowJob()
    {
        var lines = Workflow();
        var start = Array.FindIndex(lines, l => l.TrimEnd() == "  slow:");
        start.ShouldBeGreaterThanOrEqualTo(0, "no slow job in dotnet.yml");
        var job = new List<string>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            if (Regex.IsMatch(lines[i], @"^  \S") && !lines[i].StartsWith("  #", StringComparison.Ordinal))
            {
                break;
            }
            job.Add(lines[i]);
        }
        return job;
    }

    /// <summary>A step's lines, from its "- name:" line to the next step.</summary>
    private static List<string> Step(List<string> job, string name)
    {
        var start = job.FindIndex(l => l.TrimStart().StartsWith($"- name: {name}", StringComparison.Ordinal));
        start.ShouldBeGreaterThanOrEqualTo(0, $"no step '{name}' in the slow job");
        var step = new List<string> { job[start] };
        for (var i = start + 1; i < job.Count && !job[i].TrimStart().StartsWith("- name:", StringComparison.Ordinal) && !Regex.IsMatch(job[i], @"^    - "); i++)
        {
            step.Add(job[i]);
        }
        return step;
    }

    private static int Minutes(IEnumerable<string> lines, string what) =>
        lines.Select(l => Regex.Match(l, @"^\s*timeout-minutes:\s*(\d+)")).FirstOrDefault(m => m.Success) is { } m
            ? int.Parse(m.Groups[1].Value)
            : throw new InvalidOperationException($"no timeout-minutes for {what}");

    [Fact]
    public void TheTestStepRunsThroughTheWatchWithItsDeadline()
    {
        var step = Step(SlowJob(), "Test (slow)");
        var command = string.Join("\n", step.Where(l => !l.TrimStart().StartsWith('#')));
        command.ShouldContain("build/slow_watch.py");
        Regex.IsMatch(command, @"python\s+\.\./build/slow_watch\.py[^\n]*--\s+dotnet test").ShouldBeTrue("dotnet test runs after the watch's `--`");
        command.ShouldContain("-p:SharpAstroCodecsVersion=$CODECS");
        command.ShouldContain("[ $? -eq 8 ]");
        command.ShouldContain("TestResults/watch/samples.txt");
    }

    [Fact]
    public void TheWatchDeadlineIsBelowTheStepLimitWhichIsBelowTheJobLimitAndNoneIsRaised()
    {
        var job = SlowJob();
        var step = Step(job, "Test (slow)");
        var deadline = Regex.Match(string.Join("\n", step), @"--deadline\s+(\d+)");
        deadline.Success.ShouldBeTrue("the watch is given a --deadline in seconds");
        var deadlineMinutes = int.Parse(deadline.Groups[1].Value) / 60.0;
        var stepMinutes = Minutes(step, "the Test (slow) step");
        var jobMinutes = Minutes(job.TakeWhile(l => !l.TrimStart().StartsWith("steps:", StringComparison.Ordinal)), "the slow job");

        deadlineMinutes.ShouldBe(15);
        stepMinutes.ShouldBe(20, "ask 3 of #1986: the step's limit is not raised");
        jobMinutes.ShouldBe(25, "ask 3 of #1986: the job's limit is not raised");
        deadlineMinutes.ShouldBeLessThan(stepMinutes);
        stepMinutes.ShouldBeLessThan(jobMinutes);
    }

    [Fact]
    public void TheDiagnosticStepsRunOnFailureAndCancel()
    {
        var job = SlowJob();
        foreach (var name in new[] { "What is still running", "Upload the hang dump" })
        {
            string.Join("\n", Step(job, name)).ShouldContain("if: failure() || cancelled()", customMessage: name);
        }
    }

    [Fact]
    public void TheStillRunningStepDumpsTheTestAssemblysRunner()
    {
        // The hung tests' stacks are in the runner (Pilot.Node.Tests under testhost), not in testhost (#1986 round 3).
        var hosts = Step(SlowJob(), "What is still running").Single(l => l.TrimStart().StartsWith("$hosts =", StringComparison.Ordinal));
        hosts.ShouldContain(@"^Pilot\.Node\.Test");
        hosts.ShouldContain("^testhost");
    }

    [Fact]
    public void TheUploadTakesTheSamplesFile()
    {
        string.Join("\n", Step(SlowJob(), "Upload the hang dump")).ShouldContain("TestResults/watch/samples.txt");
    }

    [Fact]
    public void TheJobMayWriteChecksAndTheStepGetsATokenAndThePrHead()
    {
        var job = SlowJob();
        var text = string.Join("\n", job);
        Regex.IsMatch(text, @"permissions:\s*\n\s+contents: read\s*\n\s+checks: write").ShouldBeTrue("the job grants contents: read and checks: write");
        var step = string.Join("\n", Step(job, "Test (slow)"));
        step.ShouldContain("GH_TOKEN: ${{ github.token }}");
        step.ShouldContain("PR_HEAD_SHA: ${{ github.event.pull_request.head.sha }}");
    }
}
