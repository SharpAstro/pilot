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
        var log = JobLogs.Tail(Log("Restore complete\nBuild succeeded\n")).ShouldNotBeNull();

        log.Lines.ShouldBe(["Restore complete", "Build succeeded"]);
        log.Clipped.ShouldBeFalse();
        log.Length.ShouldBe(33);
    }

    [Fact]
    public void ALongLogSendsItsLastLinesAndSaysItIsClipped()
    {
        var log = JobLogs.Tail(Log(string.Concat(Enumerable.Range(1, 500).Select(i => $"line {i}\n"))), lineLimit: 3).ShouldNotBeNull();

        log.Lines.ShouldBe(["line 498", "line 499", "line 500"]);
        log.Clipped.ShouldBeTrue();
    }

    [Fact]
    public void ReadFromTheMiddleTheFirstPartLineGoes()
    {
        // 20 bytes from the end of "aaaaaaaaaa\nbbbbbbbbbb\ncccccccccc\n" starts inside b's line: only c's whole line is sent.
        var log = JobLogs.Tail(Log("aaaaaaaaaa\nbbbbbbbbbb\ncccccccccc\n"), byteLimit: 20).ShouldNotBeNull();

        log.Lines.ShouldBe(["cccccccccc"]);
        log.Clipped.ShouldBeTrue();
    }

    [Fact]
    public void ALogStillBeingWrittenIsRead()
    {
        var path = Path.Combine(_root, "j2.log");
        using var writer = new StreamWriter(path, append: false) { AutoFlush = true };
        writer.WriteLine("Running 1200 tests");

        JobLogs.Tail(path).ShouldNotBeNull().Lines.ShouldBe(["Running 1200 tests"]);
    }

    [Fact]
    public void AJobWithNoLogYetHasNone() => JobLogs.Tail(Path.Combine(_root, "none.log")).ShouldBeNull();

    [Fact]
    public void TheWholeLogIsReadNotItsEnd()
    {
        var log = JobLogs.Read(Log(string.Concat(Enumerable.Range(1, 500).Select(i => $"line {i}\n")))).ShouldNotBeNull();

        log.Lines.Length.ShouldBe(500);
        log.Lines[0].ShouldBe("line 1");
        log.Clipped.ShouldBeFalse();
        log.Note.ShouldBeNull();
    }

    [Fact]
    public void GrepKeepsMatchesWithTheirLineNumbers()
    {
        var log = JobLogs.Read(Log("a\nFailed X\nb\nFailed Y\n"), new System.Text.RegularExpressions.Regex("Failed")).ShouldNotBeNull();

        log.Lines.ShouldBe(["2: Failed X", "4: Failed Y"]);
    }

    [Fact]
    public void ContextAddsLinesAroundEachMatchAndSplitsGroups()
    {
        var log = JobLogs.Read(Log("1\n2\nhit\n4\n5\n6\n7\nhit\n9\n"), new System.Text.RegularExpressions.Regex("hit"), context: 1).ShouldNotBeNull();

        log.Lines.ShouldBe(["2- 2", "3: hit", "4- 4", "--", "7- 7", "8: hit", "9- 9"]);
    }

    [Fact]
    public void ContextOfNeighbouringMatchesIsNotRepeated()
    {
        var log = JobLogs.Read(Log("hit\nhit\nx\n"), new System.Text.RegularExpressions.Regex("hit"), context: 1).ShouldNotBeNull();

        log.Lines.ShouldBe(["1: hit", "2: hit", "3- x"]);
    }

    [Fact]
    public void ACapClipsAndSaysHowToNarrow()
    {
        var log = JobLogs.Read(Log("a\nb\nc\nd\n"), lineCap: 2).ShouldNotBeNull();

        log.Lines.ShouldBe(["a", "b"]);
        log.Clipped.ShouldBeTrue();
        log.Note.ShouldBe("showing the first 2 of 4 lines; narrow it with --grep <regex> and -C <n>");
    }

    [Fact]
    public void AClippedGrepCountsMatchingLines()
    {
        var log = JobLogs.Read(Log("hit 1\nx\nhit 2\nhit 3\n"), new System.Text.RegularExpressions.Regex("hit"), lineCap: 2).ShouldNotBeNull();

        log.Lines.ShouldBe(["1: hit 1", "3: hit 2"]);
        log.Note.ShouldBe("showing the first 2 of 3 matching lines; narrow it with a tighter --grep <regex>");
    }

    [Fact]
    public void AClippedGrepWithContextNamesLinesAndMatchesApartAndLeavesNoTrailingSeparator()
    {
        // Groups: lines 1-2, then 5-6, then 9-10; three shown lines leave only the first group whole and no lone "--".
        var log = JobLogs.Read(Log("hit\na\nb\nc\nhit\nd\ne\nf\nhit\ng\n"), new System.Text.RegularExpressions.Regex("hit"), context: 1, lineCap: 3).ShouldNotBeNull();

        log.Lines.ShouldBe(["1: hit", "2- a"]);
        log.Note.ShouldBe("showing 2 lines: the first 1 of 3 matches, each with up to 1 lines of context; narrow it with a tighter --grep <regex> or a smaller -C <n>");
    }

    [Fact]
    public void ALineLongerThanTheByteCapIsCutAndMarkedNotLeftOut()
    {
        var log = JobLogs.Read(Log(new string('x', 500) + "\nshort\n"), byteCap: 100).ShouldNotBeNull();

        var first = log.Lines.ShouldHaveSingleItem();
        first.ShouldStartWith("xxxx");
        first.ShouldEndWith("[cut: longer than 100 bytes]");
        (System.Text.Encoding.UTF8.GetByteCount(first) + 1).ShouldBeLessThanOrEqualTo(100);
        log.Clipped.ShouldBeTrue();
        log.Note.ShouldNotBeNull().ShouldContain("line 1 is longer than 100 bytes and is cut at that size");
    }

    [Fact]
    public void ALogFarOverTheCapIsStreamedNotReadWholeAndItsTotalIsCounted()
    {
        // 100,000 lines of 100 bytes: 10 MB on disk, 20 MB as one string; the read keeps only its first 5000 lines.
        var line = new string('y', 99) + "\n";
        var path = Path.Combine(_root, "big.log");
        using (var writer = new StreamWriter(path))
        {
            for (var i = 0; i < 100_000; i++)
            {
                writer.Write(line);
            }
        }

        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        var log = JobLogs.Read(path).ShouldNotBeNull();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;

        log.Lines.Length.ShouldBe(JobLogs.WholeLineCap);
        log.Note.ShouldBe($"showing the first {JobLogs.WholeLineCap} of 100000 lines; narrow it with --grep <regex> and -C <n>");
        // The kept lines are about 1 MB as strings; reading the file whole would be over 20 MB.
        allocated.ShouldBeLessThan(4L * 1024 * 1024);
    }

    [Fact]
    public void AByteCapClips()
    {
        var log = JobLogs.Read(Log("aaaaaaaaaa\nbbbbbbbbbb\n"), byteCap: 15).ShouldNotBeNull();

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
            (await node.Client.GetJobLogWholeAsync(id, null, 0, Ct)).Response.ShouldNotBeNull().Lines.ShouldBe(["one", "Failed two", "three"]);
        }
        (await node.Client.GetJobLogWholeAsync("j10", "Failed", 1, Ct)).Response.ShouldNotBeNull().Lines.ShouldBe(["1- one", "2: Failed two", "3- three"]);
        var missing = await node.Client.GetJobLogWholeAsync("j99", null, 0, Ct);
        var bad = await node.Client.GetJobLogWholeAsync("j8", "(", 0, Ct);

        missing.Success.ShouldBeFalse();
        missing.Error.ShouldBe("There is no job j99");
        bad.Success.ShouldBeFalse();
        bad.Error.ShouldNotBeNull().ShouldContain("not a regular expression");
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
        found.Response.ShouldNotBeNull().Lines.ShouldBe(["Passed!  - Failed: 0, Passed: 1200"]);
        missing.Success.ShouldBeFalse();
        missing.Error.ShouldBe("There is no job j99");
    }
}
