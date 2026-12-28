using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// What the node keeps per session goes when the session ends (pilot #2038): 500 sessions start, have their transcript read and make an MCP
/// call, then end, and the transcript book holds no more than its cap and no ended session's reader, and McpHttp no ended session's server.
/// In memory against a fake agent listing and a temp profile; no process.
/// </summary>
public sealed class SessionHoldersBoundTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const int Sessions = 500;
    private const int Batch = 25;

    private readonly TempProfile _profile = new();
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("pilot-holders-");
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FakeClaudeAgents _agents = new();
    private readonly TranscriptBook _book;
    private readonly McpHttp _http;
    private readonly ShellLines _lines = new(TimeProvider.System);
    private readonly SessionTracker _tracker;

    public SessionHoldersBoundTests()
    {
        _book = new TranscriptBook(_profile.Profile);
        _http = new McpHttp(new NodeOptions(Path.Combine(_folder.FullName, "node.sock"), _folder.FullName, McpPort: NodeWire.DefaultMcpPort), _state, NullLogger<McpHttp>.Instance);
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance)
        {
            // The node's own wiring (NodeApp.SessionGoneOf), so the test fails if production drops one of its calls.
            SessionGone = NodeApp.SessionGoneOf(_book, _http, _lines),
        };
    }

    public void Dispose()
    {
        _profile.Dispose();
        _folder.Delete(recursive: true);
    }

    private static string IdOf(int i) => $"{i + 0x10000000:x8}-0000-4000-8000-000000000000";

    private static string NameOf(int i) => $"se1-hold-{i}";

    private void WriteTranscript(int i) =>
        _profile.Append(_profile.TranscriptPath(IdOf(i)),
            "{\"type\":\"user\",\"timestamp\":\"2026-10-20T09:00:00Z\",\"message\":{\"role\":\"user\",\"content\":\"hello " + i + "\"}}",
            "{\"type\":\"assistant\",\"timestamp\":\"2026-10-20T09:00:01Z\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"hi " + i + "\"}]}}");

    [Fact]
    public async Task FiveHundredSessionsLeaveNoReaderAndNoServerBehindOnceEnded()
    {
        for (var start = 0; start < Sessions; start += Batch)
        {
            var ids = Enumerable.Range(start, Batch).ToList();
            _agents.Json = AgentRows.List([.. ids.Select(i => AgentRows.Background(IdOf(i), NameOf(i), "working", pid: 9000 + i, status: "busy"))]);
            foreach (var i in ids)
            {
                WriteTranscript(i);
            }
            await _tracker.PollAsync(Ct);
            foreach (var i in ids)
            {
                _book.Read(IdOf(i), -1)?.Total.ShouldBe(2);
                _http.SessionFor(NameOf(i)).ShouldNotBeNull();
                _lines.Add(IdOf(i), "git status");
            }
            _book.ReaderCount.ShouldBeLessThanOrEqualTo(TranscriptBook.MaxReaders);

            // They end: nothing is listed any more.
            _agents.Json = "[]";
            await _tracker.PollAsync(Ct);
            foreach (var i in ids)
            {
                _book.Holds(IdOf(i)).ShouldBeFalse();
                _http.HoldsServerOf(IdOf(i)).ShouldBeFalse();
                _lines.Of(IdOf(i)).Lines.ShouldBeEmpty();
            }
        }

        _book.ReaderCount.ShouldBe(0);
        _http.ServerCount.ShouldBe(0);
    }

    [Fact]
    public async Task AReadAndACallAfterTheDropAnswerAsBefore()
    {
        WriteTranscript(1);
        _agents.Json = AgentRows.List(AgentRows.Background(IdOf(1), NameOf(1), "working", pid: 9001, status: "busy"));
        await _tracker.PollAsync(Ct);
        var before = _book.Read(IdOf(1), -1);
        before.ShouldNotBeNull();
        _http.SessionFor(NameOf(1));

        _agents.Json = "[]";
        await _tracker.PollAsync(Ct);
        _book.Holds(IdOf(1)).ShouldBeFalse();
        _http.HoldsServerOf(IdOf(1)).ShouldBeFalse();

        var after = _book.Read(IdOf(1), -1);
        after.ShouldNotBeNull();
        after.Entries.Select(e => (e.Index, e.Kind, e.Text)).ShouldBe(before.Entries.Select(e => (e.Index, e.Kind, e.Text)));
        // The ended row still answers a call, with a server made again.
        _http.SessionFor(NameOf(1)).ShouldNotBeNull();
    }

    [Fact]
    public void TheBookKeepsAtMostItsCapOfReadersAndDropsTheLeastRecentlyRead()
    {
        for (var i = 0; i < TranscriptBook.MaxReaders + 10; i++)
        {
            WriteTranscript(i);
            _book.Read(IdOf(i), -1).ShouldNotBeNull();
        }

        _book.ReaderCount.ShouldBe(TranscriptBook.MaxReaders);
        _book.Holds(IdOf(0)).ShouldBeFalse();
        _book.Holds(IdOf(TranscriptBook.MaxReaders + 9)).ShouldBeTrue();
        // A dropped reader is made again by the next read.
        _book.Read(IdOf(0), -1).ShouldNotBeNull().Total.ShouldBe(2);
    }
}
