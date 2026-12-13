using System.Text;
using System.Text.Json;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// The background tasks a worker's transcript shows started and not ended (#1834), over JSONL lines shaped as Claude Code writes them. In
/// memory except for one small temp file for the incremental reads; no process, no wall-clock wait.
/// </summary>
public sealed class BackgroundTasksTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "p2bt-" + Guid.NewGuid().ToString("N")[..8]);

    public BackgroundTasksTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static string Stamp(DateTimeOffset at) => at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");

    private static string BashStart(string id, DateTimeOffset at, bool sidechain = false) =>
        $$"""{"type":"user","isSidechain":{{(sidechain ? "true" : "false")}},"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_1","content":"Command running in background with ID: {{id}}."}]},"toolUseResult":{"stdout":"","backgroundTaskId":"{{id}}"},"timestamp":"{{Stamp(at)}}"}""";

    private static string MonitorStart(string id, long timeoutMs, DateTimeOffset at) =>
        $$"""{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"toolu_2","content":"Monitor started"}]},"toolUseResult":{"taskId":"{{id}}","timeoutMs":{{timeoutMs}},"persistent":false},"timestamp":"{{Stamp(at)}}"}""";

    private static string Notification(string id, string? status, DateTimeOffset at) =>
        $$"""{"type":"user","isSidechain":false,"origin":{"kind":"task-notification"},"message":{"role":"user","content":"<task-notification>\n<task-id>{{id}}</task-id>\n{{(status is null ? "" : "<status>" + status + "</status>\\n")}}<summary>x</summary>\n</task-notification>"},"timestamp":"{{Stamp(at)}}"}""";

    private static string QueuedNotification(string id, string status, DateTimeOffset at) =>
        $$"""{"type":"attachment","attachment":{"type":"queued_command","prompt":"<task-notification>\n<task-id>{{id}}</task-id>\n<status>{{status}}</status>\n</task-notification>"},"timestamp":"{{Stamp(at)}}"}""";

    private static string StopCall(string call, string tool, string key, string id) =>
        $$$"""{"type":"assistant","isSidechain":false,"message":{"id":"m_{{{call}}}","role":"assistant","content":[{"type":"tool_use","id":"{{{call}}}","name":"{{{tool}}}","input":{"{{{key}}}":"{{{id}}}"}}]},"timestamp":"{{{Stamp(T0)}}}"}""";

    private static string StopResult(string call, bool error)
    {
        var flag = error ? ",\"is_error\":true" : "";
        return $$$"""{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"{{{call}}}","content":"ok"{{{flag}}} }]},"timestamp":"{{{Stamp(T0)}}}"}""";
    }

    private static IReadOnlyList<BackgroundTask> Read(DateTimeOffset now, params string[] lines)
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, string.Join("\n", lines) + "\n");
            return new BackgroundTasks(path).Running(now);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ABackgroundBashStartIsRunning()
    {
        var task = Read(T0.AddSeconds(5), BashStart("bymoazd0i", T0)).ShouldHaveSingleItem();
        task.Id.ShouldBe("bymoazd0i");
        task.Tool.ShouldBe("Bash");
        task.StartedAt.ShouldBe(T0);
    }

    [Fact]
    public void ACompletedNotificationAsAUserLineEndsIt() =>
        Read(T0.AddSeconds(50), BashStart("bymoazd0i", T0), Notification("bymoazd0i", "completed", T0.AddSeconds(40))).ShouldBeEmpty();

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("killed")]
    [InlineData("stopped")]
    public void AQueuedCommandAttachmentNotificationEndsItWhateverItsStatus(string status) =>
        Read(T0.AddSeconds(50), BashStart("bymoazd0i", T0), QueuedNotification("bymoazd0i", status, T0.AddSeconds(40))).ShouldBeEmpty();

    [Fact]
    public void ANotificationOfAnotherTaskEndsNothing() =>
        Read(T0.AddSeconds(50), BashStart("bymoazd0i", T0), Notification("other", "completed", T0.AddSeconds(40))).ShouldHaveSingleItem();

    [Fact]
    public void AMonitorStaysRunningThroughAnEventNotificationWithNoStatus()
    {
        var running = Read(T0.AddMinutes(1), MonitorStart("bk1", 600_000, T0), Notification("bk1", null, T0.AddSeconds(30)));
        running.ShouldHaveSingleItem().Tool.ShouldBe("Monitor");
    }

    [Fact]
    public void ATaskUpdateResultIsNoRunningTask() =>
        Read(T0.AddMinutes(1), $$$"""{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t9","content":"Updated"}]},"toolUseResult":{"success":true,"taskId":"8","updatedFields":["status"],"statusChange":{"from":"pending","to":"in_progress"}},"timestamp":"{{{Stamp(T0)}}}"}""").ShouldBeEmpty();

    [Fact]
    public void AMonitorEndsOnItsStatusNotification() =>
        Read(T0.AddMinutes(1), MonitorStart("bk1", 600_000, T0), Notification("bk1", "completed", T0.AddSeconds(30))).ShouldBeEmpty();

    [Theory]
    [InlineData("TaskStop", "task_id")]
    [InlineData("KillShell", "shell_id")]
    public void AStopCallWhoseResultIsNoErrorEndsIt(string tool, string key) =>
        Read(T0.AddSeconds(5), BashStart("bymoazd0i", T0), StopCall("c1", tool, key, "bymoazd0i"), StopResult("c1", error: false)).ShouldBeEmpty();

    [Fact]
    public void AStopCallWhoseResultIsAnErrorEndsNothing() =>
        Read(T0.AddSeconds(5), BashStart("bymoazd0i", T0), StopCall("c1", "TaskStop", "task_id", "bymoazd0i"), StopResult("c1", error: true)).ShouldHaveSingleItem();

    [Fact]
    public void ASubagentsStartIsIgnored() =>
        Read(T0.AddSeconds(5), BashStart("bymoazd0i", T0, sidechain: true)).ShouldBeEmpty();

    [Fact]
    public void AToolResultThatMerelyMentionsANotificationIsNoEnd() =>
        Read(T0.AddSeconds(5), BashStart("bymoazd0i", T0),
            """{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t","content":"<task-notification><task-id>bymoazd0i</task-id><status>completed</status></task-notification>"}]}}""").ShouldHaveSingleItem();

    [Fact]
    public void PastTheBoundItNoLongerCounts()
    {
        Read(T0 + BackgroundTasks.Bound, BashStart("bymoazd0i", T0)).ShouldHaveSingleItem();
        Read(T0 + BackgroundTasks.Bound + TimeSpan.FromSeconds(1), BashStart("bymoazd0i", T0)).ShouldBeEmpty();
    }

    [Fact]
    public void AMonitorsOwnShorterTimeoutIsItsBound()
    {
        Read(T0.AddSeconds(60), MonitorStart("bk1", 60_000, T0)).ShouldHaveSingleItem();
        Read(T0.AddSeconds(61), MonitorStart("bk1", 60_000, T0)).ShouldBeEmpty();
    }

    [Fact]
    public void AMonitorsLongerTimeoutDoesNotLiftTheBound() =>
        Read(T0 + BackgroundTasks.Bound + TimeSpan.FromSeconds(1), MonitorStart("bk1", 3_600_000, T0)).ShouldBeEmpty();

    [Fact]
    public void AShrunkFileStartsOver()
    {
        var path = Path.Combine(_folder, "t.jsonl");
        File.WriteAllText(path, BashStart("first", T0) + "\n" + BashStart("second", T0) + "\n");
        var reader = new BackgroundTasks(path);
        reader.Running(T0).Count.ShouldBe(2);

        File.WriteAllText(path, BashStart("third", T0) + "\n");
        reader.Running(T0).ShouldHaveSingleItem().Id.ShouldBe("third");
    }

    [Fact]
    public void ACutShortLastLineIsReadOnceWhole()
    {
        var path = Path.Combine(_folder, "t.jsonl");
        var line = BashStart("bymoazd0i", T0);
        var half = line.Length / 2;
        File.WriteAllText(path, line[..half]);
        var reader = new BackgroundTasks(path);
        reader.Running(T0).ShouldBeEmpty();

        File.AppendAllText(path, line[half..] + "\n");
        reader.Running(T0).ShouldHaveSingleItem();
        reader.Running(T0).ShouldHaveSingleItem();
    }

    [Fact]
    public void LaterAppendsAreReadFromWhereItStopped()
    {
        var path = Path.Combine(_folder, "t.jsonl");
        File.WriteAllText(path, BashStart("bymoazd0i", T0) + "\n");
        var reader = new BackgroundTasks(path);
        reader.Running(T0).ShouldHaveSingleItem();

        File.AppendAllText(path, Notification("bymoazd0i", "completed", T0.AddSeconds(40)) + "\n");
        reader.Running(T0.AddSeconds(41)).ShouldBeEmpty();
    }

    [Fact]
    public void AMissingTranscriptHasNoTasks() =>
        new BackgroundTasks(Path.Combine(_folder, "none.jsonl")).Running(T0).ShouldBeEmpty();
}
