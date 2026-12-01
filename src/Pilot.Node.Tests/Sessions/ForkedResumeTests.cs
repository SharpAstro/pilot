using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// #1355: on SE1 a forked compaction resume (<c>--session-id aa79e66e --fork-session --resume de01c934</c>) was listed before the
/// resume finished, by the name of the session it forked from, and given a row of its own. Once the resume gave the copy to its
/// row (da69e46a), that row went "its process went (no longer listed)" the minute it started, though its process ran for 33 h,
/// and <c>pilot session end aa79e66e</c> was refused as ended already.
/// </summary>
public sealed class ForkedResumeTests : IDisposable
{
    private const string Name = "se1-fix-tianwen-2480";

    private readonly TempProfile _profile = new();
    private readonly NodeState _state;
    private readonly FakeClaudeAgents _agents = new();
    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-11-23T10:55:00Z", System.Globalization.CultureInfo.InvariantCulture));
    private readonly SessionTracker _tracker;

    public ForkedResumeTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);
    }

    public void Dispose() => _profile.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task PollAsync() => _tracker.PollAsync(Ct);

    [Fact]
    public async Task AForkedResumesCopyListedBeforeTheResumeFinishedIsOneLiveRowCarryingItsProcess()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, Name, "running", pid: 4242, status: "idle"));
        await PollAsync();
        var row = _state.Sessions().Single();

        using (_tracker.BeginResume(row))
        {
            // The copy is listed while the resume runs, by the name of the session it was forked from, which someone renamed.
            _agents.Json = AgentRows.List(
                AgentRows.Background(AgentRows.SessionA, Name, "stopped"),
                AgentRows.Background(AgentRows.SessionC, "workbench-planetary-tests", "running", pid: 34212, status: "idle"));
            await PollAsync();
            _tracker.CompleteResume(row.Id, AgentRows.SessionC);
        }
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, Name, "stopped"),
            AgentRows.Background(AgentRows.SessionC, Name, "running", pid: 34212, status: "idle"));
        await PollAsync();
        _time.Advance(TimeSpan.FromMinutes(1));
        await PollAsync();

        var live = _state.Sessions().Where(s => s.SessionId == AgentRows.SessionC).ShouldHaveSingleItem();
        live.Id.ShouldBe(row.Id);
        live.State.ShouldNotBe(SessionState.Ended);
        _tracker.LivePids().ShouldContain((row.Id, 34212));
        _state.Sessions().ShouldNotContain(s => s.EndedBecause == "its process went (no longer listed)");

        // pilot session end by the id claude agents lists it under finds that row, not an ended one.
        SessionNames.Find(_state.Sessions(), AgentRows.SessionC[..8]).ShouldNotBeNull().Id.ShouldBe(row.Id);
    }

    [Fact]
    public async Task AfterARestartARowLeftForTheCopyIsDroppedNotEndedSinceItsSessionIsTheResumedRows()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, Name, "running", pid: 4242, status: "idle"));
        await PollAsync();
        var row = _state.Sessions().Single();

        // The store a node left when it went down after the resume, with the copy's own row still in it: the resumed row holds the
        // copy's session, and the copy has a row of its own.
        _state.PutSession(row with { SessionId = AgentRows.SessionC, EarlierSessionIds = [AgentRows.SessionA] });
        _state.PutSession(row with { Id = AgentRows.SessionC[..8], SessionId = AgentRows.SessionC, Name = "workbench-planetary-tests" });
        var restarted = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, Name, "stopped"),
            AgentRows.Background(AgentRows.SessionC, Name, "running", pid: 34212, status: "idle"));

        await restarted.PollAsync(Ct);

        var only = _state.Sessions().ShouldHaveSingleItem();
        (only.Id, only.SessionId).ShouldBe((row.Id, AgentRows.SessionC));
        restarted.LivePids().ShouldContain((row.Id, 34212));
    }
}
