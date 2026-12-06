using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A job's log, its end, as the Background tasks page reads it: by the reader alone, and through the node's route.</summary>
public sealed class JobLogTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2l-" + Guid.NewGuid().ToString("N")[..8]);

    public JobLogTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            TestDirs.DeleteTree(_root);
        }
        catch (IOException)
        {
        }
    }

    private string Log(string text)
    {
        var path = Path.Combine(_root, "j1.log");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void AShortLogIsSentWhole()
    {
        var log = JobLogs.Tail(Log("Restore complete\nBuild succeeded\n"))!;

        log.Lines.ShouldBe(["Restore complete", "Build succeeded"]);
        log.Clipped.ShouldBeFalse();
        log.Length.ShouldBe(33);
    }

    [Fact]
    public void ALongLogSendsItsLastLinesAndSaysItIsClipped()
    {
        var log = JobLogs.Tail(Log(string.Concat(Enumerable.Range(1, 500).Select(i => $"line {i}\n"))), lineLimit: 3)!;

        log.Lines.ShouldBe(["line 498", "line 499", "line 500"]);
        log.Clipped.ShouldBeTrue();
    }

    [Fact]
    public void ReadFromTheMiddleTheFirstPartLineGoes()
    {
        // 20 bytes from the end of "aaaaaaaaaa\nbbbbbbbbbb\ncccccccccc\n" starts inside b's line: only c's whole line is sent.
        var log = JobLogs.Tail(Log("aaaaaaaaaa\nbbbbbbbbbb\ncccccccccc\n"), byteLimit: 20)!;

        log.Lines.ShouldBe(["cccccccccc"]);
        log.Clipped.ShouldBeTrue();
    }

    [Fact]
    public void ALogStillBeingWrittenIsRead()
    {
        var path = Path.Combine(_root, "j2.log");
        using var writer = new StreamWriter(path, append: false) { AutoFlush = true };
        writer.WriteLine("Running 1200 tests");

        JobLogs.Tail(path)!.Lines.ShouldBe(["Running 1200 tests"]);
    }

    [Fact]
    public void AJobWithNoLogYetHasNone() => JobLogs.Tail(Path.Combine(_root, "none.log")).ShouldBeNull();

    [Fact]
    public void TheWholeLogIsReadNotItsEnd()
    {
        var log = JobLogs.Read(Log(string.Concat(Enumerable.Range(1, 500).Select(i => $"line {i}\n"))))!;

        log.Lines.Length.ShouldBe(500);
        log.Lines[0].ShouldBe("line 1");
        log.Clipped.ShouldBeFalse();
        log.Note.ShouldBeNull();
    }

    [Fact]
    public void GrepKeepsMatchesWithTheirLineNumbers()
    {
        var log = JobLogs.Read(Log("a\nFailed X\nb\nFailed Y\n"), new System.Text.RegularExpressions.Regex("Failed"))!;

        log.Lines.ShouldBe(["2: Failed X", "4: Failed Y"]);
    }

    [Fact]
    public void ContextAddsLinesAroundEachMatchAndSplitsGroups()
    {
        var log = JobLogs.Read(Log("1\n2\nhit\n4\n5\n6\n7\nhit\n9\n"), new System.Text.RegularExpressions.Regex("hit"), context: 1)!;

        log.Lines.ShouldBe(["2- 2", "3: hit", "4- 4", "--", "7- 7", "8: hit", "9- 9"]);
    }

    [Fact]
    public void ContextOfNeighbouringMatchesIsNotRepeated()
    {
        var log = JobLogs.Read(Log("hit\nhit\nx\n"), new System.Text.RegularExpressions.Regex("hit"), context: 1)!;

        log.Lines.ShouldBe(["1: hit", "2: hit", "3- x"]);
    }

    [Fact]
    public void ACapClipsAndSaysHowToNarrow()
    {
        var log = JobLogs.Read(Log("a\nb\nc\nd\n"), lineCap: 2)!;

        log.Lines.ShouldBe(["a", "b"]);
        log.Clipped.ShouldBeTrue();
        log.Note!.ShouldContain("--grep");
    }

    [Fact]
    public void AByteCapClips()
    {
        var log = JobLogs.Read(Log("aaaaaaaaaa\nbbbbbbbbbb\n"), byteCap: 15)!;

        log.Lines.ShouldBe(["aaaaaaaaaa"]);
        log.Clipped.ShouldBeTrue();
    }

    [Fact]
    public void AMissingFileReadsAsNone() => JobLogs.Read(Path.Combine(_root, "none.log")).ShouldBeNull();

    [Fact]
    public async Task TheWholeLogRouteServesRunningEndedAndOldJobsAndRefusesUnknownJobsAndBadRegexes()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var path = Path.Combine(_root, "j8.log");
        File.WriteAllText(path, "one\nFailed two\nthree\n");
        foreach (var (id, state, ended) in new[] { ("j8", JobState.Running, (DateTimeOffset?)null), ("j9", JobState.Succeeded, DateTimeOffset.UtcNow), ("j10", JobState.Succeeded, DateTimeOffset.UtcNow.AddDays(-30)) })
        {
            node.State.PutJob(new JobRow
            {
                Id = id, Command = "dotnet test", Cwd = _root, State = state, LogPath = path, Timeout = TimeSpan.FromHours(1),
                StartedAt = DateTimeOffset.UtcNow.AddDays(-31), EndedAt = ended,
            });
        }

        foreach (var id in new[] { "j8", "j9", "j10" })
        {
            (await node.Client.GetJobLogWholeAsync(id, null, 0, Ct)).Response!.Lines.ShouldBe(["one", "Failed two", "three"]);
        }
        (await node.Client.GetJobLogWholeAsync("j10", "Failed", 1, Ct)).Response!.Lines.ShouldBe(["1- one", "2: Failed two", "3- three"]);
        var missing = await node.Client.GetJobLogWholeAsync("j99", null, 0, Ct);
        var bad = await node.Client.GetJobLogWholeAsync("j8", "(", 0, Ct);

        missing.Success.ShouldBeFalse();
        missing.Error.ShouldBe("There is no job j99");
        bad.Success.ShouldBeFalse();
        bad.Error!.ShouldContain("not a regular expression");
    }

    [Fact]
    public async Task TheRouteSendsAJobsLogAndSaysWhenThereIsNoSuchJob()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var path = Path.Combine(_root, "j7.log");
        File.WriteAllText(path, "Passed!  - Failed: 0, Passed: 1200\n");
        node.State.PutJob(new JobRow
        {
            Id = "j7", Command = "dotnet test", Cwd = _root, State = JobState.Succeeded, LogPath = path, Timeout = TimeSpan.FromHours(1),
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-9), EndedAt = DateTimeOffset.UtcNow, ExitCode = 0,
        });

        var found = await node.Client.GetJobLogAsync("j7", Ct);
        var missing = await node.Client.GetJobLogAsync("j99", Ct);

        found.Success.ShouldBeTrue();
        found.Response!.Lines.ShouldBe(["Passed!  - Failed: 0, Passed: 1200"]);
        missing.Success.ShouldBeFalse();
        missing.Error.ShouldBe("There is no job j99");
    }
}
