using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>Archive: ended sessions put away, kept so by the next poll, refused for a running one, and brought back.</summary>
public sealed class ArchiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly SessionTracker _tracker;

    public ArchiveTests() =>
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance);

    public void Dispose() => _profile.Dispose();

    // An ended session is listed only within the tracker's retention of its start.
    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private static CommandRequest Archive(string target, params string[] args) => new() { Verb = Verbs.Archive, Target = target, Args = args, Who = "tests" };

    private SessionRow Row(string id) => _state.Sessions().Single(r => r.Id == id);

    /// <summary>
    /// A node restarted with its stream watchtower's row stored as ended (the tracker takes it so when it is made), then the stream resumed it under
    /// that row and publishes it <paramref name="now"/>, as <c>Watchtower.Stream</c> does: the tracker's own copy of the row still says ended.
    /// </summary>
    private (NodeState State, SessionTracker Tracker) StreamWatchtowerRunningAgain(SessionState now)
    {
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var stored = new SessionRow
        {
            Id = "514a1a27", SessionId = "514a1a27-783e-4ec7-a4b9-0909f885007e", Name = "le1-watchtower", Kind = SessionKind.Background, Cwd = _profile.Folder,
            Role = SessionRole.Watchtower, ContextTokens = 51_012, ContextWindow = 200_000, SpendWeighted = 0, StartedAt = DateTimeOffset.UtcNow.AddDays(-3),
            State = SessionState.Ended, EndedBecause = SessionEndReasons.NodeStopped,
        };
        state.PutSession(stored);
        var tracker = new SessionTracker(state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance)
        {
            IsStreamSession = id => id == stored.SessionId,
        };
        state.PutSession(stored with { State = now, EndedBecause = null });
        return (state, tracker);
    }

    private async Task ListAsync()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, "se1-watchtower", "done", startedAt: Recent),
            AgentRows.Background(AgentRows.SessionB, "se1-watchtower", "done", startedAt: Recent),
            AgentRows.Background(AgentRows.SessionC, "worker", "working", pid: 4242, status: "busy"));
        await _tracker.PollAsync(Ct);
    }

    [Fact]
    public async Task AnEndedSessionIsArchivedAndStaysSoAcrossPolls()
    {
        await ListAsync();

        var result = _tracker.Archive(Archive(Verbs.SessionTarget("a1b2c3d4")));

        result.Ok.ShouldBeTrue(result.Error);
        result.Way.ShouldBe("1 session archived");
        Row("a1b2c3d4").Archived.ShouldBeTrue();
        await _tracker.PollAsync(Ct);
        Row("a1b2c3d4").Archived.ShouldBeTrue();
        Row("b2c3d4e5").Archived.ShouldBeFalse();
    }

    [Fact]
    public async Task ARunningSessionIsRefused()
    {
        await ListAsync();

        var refused = _tracker.Archive(Archive(Verbs.SessionTarget("c3d4e5f6")));

        refused.Error.ShouldBe("worker is working: only an ended session is archived");
        Row("c3d4e5f6").Archived.ShouldBeFalse();
    }

    [Fact]
    public async Task EveryEndedSessionIsArchivedAtOnceAndBroughtBackWithUndo()
    {
        await ListAsync();

        _tracker.Archive(Archive(Verbs.SessionsTarget)).Way.ShouldBe("2 sessions archived");
        _state.Sessions().Where(r => r.Archived).Select(r => r.Id).Order().ShouldBe(["a1b2c3d4", "b2c3d4e5"]);

        _tracker.Archive(Archive(Verbs.SessionsTarget, "undo")).Way.ShouldBe("2 sessions back");
        _state.Sessions().ShouldAllBe(r => !r.Archived);
    }

    /// <summary>
    /// The node's stream watchtower after a node restart (LE1, 2026-12-01 13:34): the tracker took its row from the store as it was left, ended
    /// "stopped with the node", and the stream resumed it under that row and publishes it live. Archive ended read the tracker's ended copy, put
    /// it over the live row, and the next look of the watchtower started a fresh one, its conversation lost and the old process left a stray.
    /// </summary>
    [Fact]
    public void ArchiveEndedLeavesAStreamWatchtowerThatRunsAgainUnderItsStoredRow()
    {
        var (state, tracker) = StreamWatchtowerRunningAgain(SessionState.Idle);

        tracker.Archive(Archive(Verbs.SessionsTarget)).Way.ShouldBe("0 sessions archived");
        var refused = tracker.Archive(Archive(Verbs.SessionTarget("514a1a27")));

        refused.Error.ShouldBe("le1-watchtower is idle: only an ended session is archived");
        var row = state.Sessions().Single(r => r.Id == "514a1a27");
        row.State.ShouldBe(SessionState.Idle);
        row.Archived.ShouldBeFalse();
    }

    /// <summary>The same stale copy must not be what an artifact is recorded on: the row it puts is the live one with the artifact added.</summary>
    [Fact]
    public void AnArtifactOnAStreamWatchtowerThatRunsAgainKeepsItLive()
    {
        var (state, tracker) = StreamWatchtowerRunningAgain(SessionState.Working);

        tracker.AddArtifact("514a1a27", new Artifact { Title = "a note", Location = "https://example.invalid/note", At = DateTimeOffset.UtcNow });

        var row = state.Sessions().Single(r => r.Id == "514a1a27");
        row.State.ShouldBe(SessionState.Working);
        row.Artifacts.ShouldNotBeNull().Select(a => a.Title).ShouldBe(["a note"]);
    }

    [Fact]
    public async Task AnArchivedSessionRunningAgainIsBackInTheLists()
    {
        await ListAsync();
        _tracker.Archive(Archive(Verbs.SessionTarget("a1b2c3d4")));

        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "se1-watchtower", "working", pid: 5151, status: "busy"));
        await _tracker.PollAsync(Ct);

        Row("a1b2c3d4").Archived.ShouldBeFalse();
    }
}
