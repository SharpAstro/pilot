using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The audit log of the remote connections: what is in it, that nothing goes missing without a trace, and that it says so when it cannot be written.</summary>
public sealed class RemoteAuditTests : IDisposable
{
    private readonly string _folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "p2t", "ra-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly RemoteTime _time = new(new DateTimeOffset(2026, 12, 31, 14, 20, 0, TimeSpan.Zero));

    public void Dispose() => TestDirs.DeleteTree(_folder);

    private RemoteAudit New() => new(_folder, _time);

    private static RemoteAuditEntry Request(string what, string result = RemoteAuditResults.Allowed, string? why = null) => new()
    {
        No = 0, At = default, Kind = RemoteAuditKinds.Request, Device = "LE1", Key = "a1b2 c3d4", What = what, Sent = "GET /api/v1/sessions", Result = result, Why = why,
    };

    private static RemoteAuditEntry Change(string what) => new() { No = 0, At = default, Kind = RemoteAuditKinds.Change, What = what, Result = RemoteAuditResults.Changed };

    private string FileOf(string month) => Path.Combine(_folder, "audit", $"remote-{month}.jsonl");

    [Fact]
    public void EachEntryIsOnTheDiskWithItsNumberAndItsTimeAsSoonAsItIsWritten()
    {
        var audit = New();

        audit.Write(Request("Viewed the sessions")).ShouldBe(1);
        File.ReadAllLines(FileOf("2026-12")).ShouldHaveSingleItem().ShouldContain("Viewed the sessions");

        _time.Pass(TimeSpan.FromSeconds(1));
        audit.Write(Change("Remote connections switched off")).ShouldBe(2);

        audit.Read().Entries.Select(e => (e.No, e.What, e.At)).ShouldBe(
        [
            (2, "Remote connections switched off", _time.GetUtcNow()),
            (1, "Viewed the sessions", _time.GetUtcNow() - TimeSpan.FromSeconds(1)),
        ]);
        audit.Count.ShouldBe(2);
    }

    [Fact]
    public void EachMonthHasItsFileAndTheNumbersGoOnOverAllOfThem()
    {
        New().Write(Request("in December"));
        _time.Pass(TimeSpan.FromDays(1));

        // Another node, on the files of the one before.
        var next = New();
        next.Write(Request("in January")).ShouldBe(2);

        File.ReadAllLines(FileOf("2026-12")).Length.ShouldBe(1);
        File.ReadAllLines(FileOf("2027-01")).Length.ShouldBe(1);
        next.Read().Entries.Select(e => e.What).ShouldBe(["in January", "in December"]);
        next.Count.ShouldBe(2);
        New().Count.ShouldBe(2);
    }

    [Fact]
    public void WhatCameOfACommandIsInItsOwnEntry()
    {
        var audit = New();
        var no = audit.Write(Request("Answered a card: Which name? (blue)"));
        audit.Write(Request("Viewed the sessions"));
        audit.Write(Request("the same") with { Kind = RemoteAuditKinds.Result, Of = no, Result = RemoteAuditResults.Refused, Why = "the card is closed" });

        audit.Read().Entries.Select(e => (e.What, e.Result, e.Why)).ShouldBe(
        [
            ("Viewed the sessions", RemoteAuditResults.Allowed, null),
            ("Answered a card: Which name? (blue)", RemoteAuditResults.Refused, "the card is closed"),
        ]);
        audit.Count.ShouldBe(2);
        New().Count.ShouldBe(2);
        // The file has all three, each as it was written.
        File.ReadAllLines(FileOf("2026-12")).Length.ShouldBe(3);
        // It is found by how it ended.
        audit.Read(only: RemoteAuditResults.Refused).Entries.ShouldHaveSingleItem().What.ShouldStartWith("Answered a card");
    }

    [Fact]
    public void ItIsReadInParts()
    {
        var audit = New();
        for (var i = 1; i <= 5; i++)
        {
            audit.Write(Request($"request {i}"));
        }

        var first = audit.Read(most: 2);
        first.Entries.Select(e => e.What).ShouldBe(["request 5", "request 4"]);
        var second = audit.Read(first.Next, most: 2);
        second.Entries.Select(e => e.What).ShouldBe(["request 3", "request 2"]);
        var last = audit.Read(second.Next, most: 2);
        last.Entries.Select(e => e.What).ShouldBe(["request 1"]);
        last.Next.ShouldBeNull();
        audit.Read(most: 5).Next.ShouldBeNull();
    }

    [Theory]
    [InlineData("tablet", null, "Tried to connect")]
    [InlineData("NOT PAIRED", null, "Tried to connect")]
    [InlineData(null, "refused", "Tried to connect,Merge PIL12")]
    [InlineData(null, "change", "Remote connections switched on")]
    [InlineData("pil12", "refused", "Merge PIL12")]
    [InlineData("nothing like it", null, "")]
    public void ItIsSearched(string? search, string? only, string found)
    {
        var audit = New();
        audit.Write(Change("Remote connections switched on"));
        audit.Write(Request("Viewed the sessions"));
        audit.Write(Request("Merge PIL12", RemoteAuditResults.Failed));
        audit.Write(Request("Tried to connect", RemoteAuditResults.Refused, "it is not paired with DU1") with { Kind = RemoteAuditKinds.Connect, Device = "Kitchen tablet" });

        audit.Read(search: search, only: only).Entries.Select(e => e.What).ShouldBe(found.Split(',', StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    public void ALineThatSomebodyTookOutShows()
    {
        var audit = New();
        for (var i = 1; i <= 6; i++)
        {
            audit.Write(Request($"request {i}"));
        }
        audit.Read().Unreadable.ShouldBe(0);
        var lines = File.ReadAllLines(FileOf("2026-12"));

        // One from the middle, the first, and one that was made into something else.
        File.WriteAllLines(FileOf("2026-12"), [lines[1], lines[3], "{ no line of ours", lines[5]]);

        var read = New().Read();
        read.Entries.Select(e => e.What).ShouldBe(["request 6", "request 4", "request 2"]);
        read.Unreadable.ShouldBe(3);
    }

    [Fact]
    public void ALineThatWasCutShortSpoilsNoOther()
    {
        New().Write(Request("before"));
        File.AppendAllText(FileOf("2026-12"), """{"no":2,"at":"2026-12-31T""");

        var audit = New();
        audit.Write(Request("after"));

        var read = audit.Read();
        read.Entries.Select(e => e.What).ShouldBe(["after", "before"]);
        read.Unreadable.ShouldBe(1);
    }

    [Fact]
    public void ALineIsAsLongAsItHasToBe()
    {
        // Longer than what is read of the file at once, and with letters of several bytes.
        var audit = New();
        var words = string.Concat(Enumerable.Repeat("grüß dich ", 20_000));
        audit.Write(Request("first"));
        audit.Write(Request(words));
        audit.Write(Request("last"));

        audit.Read().Entries.Select(e => e.What).ShouldBe(["last", words, "first"]);
    }

    [Fact]
    public void ALogThatCannotBeWrittenSaysSoAndGoesOnWhereItWasOnceItCan()
    {
        var audit = New();
        audit.Write(Request("before"));
        using (File.Open(FileOf("2026-12"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Should.Throw<RemoteAuditException>(() => audit.Write(Request("lost"))).Message.ShouldStartWith("The audit log cannot be written: ");
            audit.Problem.ShouldNotBeNull();
        }

        audit.Write(Request("after")).ShouldBe(2);

        audit.Problem.ShouldBeNull();
        audit.Read().ShouldSatisfyAllConditions(r => r.Entries.Select(e => e.What).ShouldBe(["after", "before"]), r => r.Unreadable.ShouldBe(0));
    }

    [Fact]
    public void ALogThatWasNeverWrittenIsEmpty()
    {
        var audit = New();
        audit.Read().ShouldSatisfyAllConditions(r => r.Entries.ShouldBeEmpty(), r => r.Next.ShouldBeNull(), r => r.Unreadable.ShouldBe(0));
        audit.Count.ShouldBe(0);
        Directory.Exists(audit.Folder).ShouldBeFalse();
    }
}
