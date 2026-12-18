using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>PIL1981: a blocked report survives a node restart, in <c>session-reports.json</c>; nothing else is restored.</summary>
public sealed class ReportBookFileTests : IDisposable
{
    private const string Id = "11111111-2222-4333-8444-555555555555";
    private static readonly DateTimeOffset T = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    private readonly string _data = Path.Combine(Path.GetTempPath(), "pilot-reports-" + Guid.NewGuid().ToString("N")[..8]);

    private string File_ => ReportBook.FileIn(_data);

    public void Dispose()
    {
        if (Directory.Exists(_data))
        {
            TestDirs.DeleteTree(_data);
        }
    }

    [Fact]
    public void ABlockedReportIsReadBackByANewBookOnTheSameFile()
    {
        new ReportBook(File_).Accept(Id, ReportBook.Blocked, "needs the VPN", 7, T).ShouldBeTrue();

        var read = new ReportBook(File_).Of(Id).ShouldNotBeNull();

        read.ShouldBe(new SessionReport(ReportBook.Blocked, "needs the VPN", 7, T));
        Path.GetFileName(File_).ShouldBe("session-reports.json");
    }

    [Theory]
    [InlineData(ReportBook.Idle)]
    [InlineData(ReportBook.Working)]
    public void IdleAndWorkingReportsAreNotRestored(string state)
    {
        var book = new ReportBook(File_);
        book.Accept(Id, ReportBook.Blocked, "x", 1, T);
        book.Accept("other", state, null, 1, T);

        var again = new ReportBook(File_);

        again.Of("other").ShouldBeNull();
        again.Of(Id).ShouldNotBeNull();
    }

    [Fact]
    public void AReportReplacedByAnIdleOneIsGoneFromTheFile()
    {
        var book = new ReportBook(File_);
        book.Accept(Id, ReportBook.Blocked, "x", 1, T);
        book.Accept(Id, ReportBook.Idle, null, 2, T.AddMinutes(1));

        new ReportBook(File_).Of(Id).ShouldBeNull();
    }

    [Fact]
    public void AReportDroppedByAPromptOrForgottenIsGoneFromTheFile()
    {
        var book = new ReportBook(File_);
        book.Accept(Id, ReportBook.Blocked, "x", 1, T);
        book.Accept("other", ReportBook.Blocked, "y", 1, T);

        book.Heard(Id, new HookState("UserPromptSubmit", T.AddMinutes(1), Pilot.Contracts.SessionState.Working, null, null));
        book.Forget("other");

        var again = new ReportBook(File_);
        again.Of(Id).ShouldBeNull();
        again.Of("other").ShouldBeNull();
    }

    [Fact]
    public void AHookThatChangesNothingWritesNothing()
    {
        var book = new ReportBook(File_);
        book.Accept(Id, ReportBook.Blocked, "x", 1, T);
        var written = System.IO.File.GetLastWriteTimeUtc(File_);
        System.IO.File.SetLastWriteTimeUtc(File_, written.AddDays(-1));
        var stamp = System.IO.File.GetLastWriteTimeUtc(File_);

        book.Heard(Id, new HookState("PreToolUse", T.AddMinutes(1), Pilot.Contracts.SessionState.Working, null, null));
        book.Heard("nobody", new HookState("UserPromptSubmit", T.AddMinutes(1), Pilot.Contracts.SessionState.Working, null, null));
        book.Forget("nobody");

        System.IO.File.GetLastWriteTimeUtc(File_).ShouldBe(stamp);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json {")]
    [InlineData("{\"a\":1}")]
    [InlineData("[{\"session\":\"s\"}]")]
    public void AMissingOrBrokenFileIsAnEmptyBook(string? content)
    {
        if (content is not null)
        {
            Directory.CreateDirectory(_data);
            System.IO.File.WriteAllText(File_, content);
        }

        var book = new ReportBook(File_);

        book.Of("s").ShouldBeNull();
        book.Accept("s", ReportBook.Blocked, "x", 1, T).ShouldBeTrue();
        new ReportBook(File_).Of("s").ShouldNotBeNull();
    }

    [Fact]
    public void OnlyTheNewestBlockedReportsAreKept()
    {
        var book = new ReportBook(File_);
        for (var i = 0; i < 250; i++)
        {
            book.Accept("s" + i, ReportBook.Blocked, "x", 1, T.AddMinutes(i));
        }

        var again = new ReportBook(File_);

        again.Of("s0").ShouldBeNull();
        again.Of("s249").ShouldNotBeNull();
    }

    [Fact]
    public void ABookWithNoFileStaysInMemory()
    {
        var book = new ReportBook();
        book.Accept(Id, ReportBook.Blocked, "x", 1, T).ShouldBeTrue();
        book.Of(Id).ShouldNotBeNull();
        Directory.Exists(_data).ShouldBeFalse();
    }

    [Fact]
    public void WhenAWaitEndedIsReadBackFromTheFileBesideTheBlockedReports()
    {
        var book = new ReportBook(File_);
        book.Accept(Id, ReportBook.Blocked, "x", 1, T);
        book.Accept("other", ReportBook.Blocked, "y", 1, T);
        book.Worked(Id, T.AddMinutes(2));
        book.Accept("other", ReportBook.Idle, null, 2, T.AddMinutes(3));

        var again = new ReportBook(File_);

        again.Of(Id).ShouldBeNull();
        again.WaitEndedAt(Id).ShouldBe(T.AddMinutes(2));
        again.WaitEndedAt("other").ShouldBe(T.AddMinutes(3));
        again.WaitEndedAt("nobody").ShouldBeNull();
    }

    [Fact]
    public void AnEndWithNoBlockedReportHeldIsKeptInMemoryAndWritesNothing()
    {
        var book = new ReportBook(File_);
        book.Accept("other", ReportBook.Blocked, "y", 1, T);
        System.IO.File.SetLastWriteTimeUtc(File_, System.IO.File.GetLastWriteTimeUtc(File_).AddDays(-1));
        var stamp = System.IO.File.GetLastWriteTimeUtc(File_);

        book.Worked(Id, T.AddMinutes(1));
        book.Answered(Id, T.AddMinutes(2));

        book.WaitEndedAt(Id).ShouldBe(T.AddMinutes(2));
        System.IO.File.GetLastWriteTimeUtc(File_).ShouldBe(stamp);
        new ReportBook(File_).WaitEndedAt(Id).ShouldBeNull();
    }

    [Fact]
    public void ALaterEndOfASessionWhoseEndIsFiledIsWrittenToo()
    {
        var book = new ReportBook(File_);
        book.Accept(Id, ReportBook.Blocked, "x", 1, T);
        book.Worked(Id, T.AddMinutes(1));

        book.Answered(Id, T.AddMinutes(5));

        new ReportBook(File_).WaitEndedAt(Id).ShouldBe(T.AddMinutes(5));
    }
}
