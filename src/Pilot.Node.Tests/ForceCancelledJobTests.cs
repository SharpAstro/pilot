using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A job GitHub force-cancelled while a step still ran (pilot #1986) is read from <c>gh run view --json jobs</c> as a CI fault; a job a
/// newer push cancelled (every step completed) is none.
/// </summary>
public sealed class ForceCancelledJobTests
{
    // The shape of run 50323875896: the slow step still in_progress and the steps after it pending when the job was cancelled.
    private const string Forced = """
        {"url":"https://github.com/SharpAstro/pilot/actions/runs/50323875896","workflowName":"v2 (.NET)","jobs":[
          {"name":"build (ubuntu-latest)","conclusion":"success","startedAt":"2026-12-20T10:00:00Z","completedAt":"2026-12-20T10:08:00Z","steps":[{"name":"Test","status":"completed","conclusion":"success"}]},
          {"name":"slow (windows-latest, m-to-z)","conclusion":"cancelled","startedAt":"2026-12-20T10:00:00Z","completedAt":"2026-12-20T10:30:00Z","steps":[
            {"name":"Set up job","status":"completed","conclusion":"success"},
            {"name":"Test (slow)","status":"in_progress","conclusion":""},
            {"name":"What is still running","status":"pending","conclusion":""},
            {"name":"Upload the hang dump","status":"pending","conclusion":""}]}]}
        """;

    // Cancelled by a newer push: every step completed, cancelled or skipped.
    private const string Superseded = """
        {"url":"u","workflowName":"v2 (.NET)","jobs":[
          {"name":"slow (windows-latest, m-to-z)","conclusion":"cancelled","startedAt":"2026-12-20T10:00:00Z","completedAt":"2026-12-20T10:05:00Z","steps":[
            {"name":"Test (slow)","status":"completed","conclusion":"cancelled"},
            {"name":"Upload the hang dump","status":"completed","conclusion":"skipped"}]}]}
        """;

    [Fact]
    public void ACancelledJobWithAStepLeftRunningIsAForceCancelWithItsStepAndTimes()
    {
        var job = GhCli.ParseForceCancelled(Forced).ShouldHaveSingleItem();

        job.Name.ShouldBe("slow (windows-latest, m-to-z)");
        job.Step.ShouldBe("Test (slow)");
        job.Started.ShouldBe(DateTimeOffset.Parse("2026-12-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        job.Cancelled.ShouldBe(DateTimeOffset.Parse("2026-12-20T10:30:00Z", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void ARunCancelledByANewerPushHasNoForceCancelledJob()
    {
        GhCli.ParseForceCancelled(Superseded).ShouldBeEmpty();
    }

    [Fact]
    public void NoJsonAndNoJobsAreNone()
    {
        GhCli.ParseForceCancelled("not json").ShouldBeEmpty();
        GhCli.ParseForceCancelled("{}").ShouldBeEmpty();
    }
}
