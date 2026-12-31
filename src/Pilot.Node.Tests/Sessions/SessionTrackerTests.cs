using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>The tracker end to end without a process: a fixture listing, fixture transcripts, and the deltas the node makes.</summary>
public sealed class SessionTrackerTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-10-18T10:00:00Z");

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly ManualTime _time = new ManualTime(Start);
    private readonly NodeState _state;
    private readonly CollectingSink _sink = new CollectingSink();
    private readonly SessionTracker _tracker;

    public SessionTrackerTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _state.Subscribe(since: null, stream: null, _sink).ShouldNotBeNull();
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);
    }

    public void Dispose() => _profile.Dispose();

    private IReadOnlyList<NodeEvent> Deltas => [.. _sink.Events.Where(e => e is not SnapshotEvent)];

    private async Task<IReadOnlyList<NodeEvent>> PollAsync()
    {
        var before = Deltas.Count;
        await _tracker.PollAsync(Ct);
        return [.. Deltas.Skip(before)];
    }

    [Fact]
    public async Task EverySessionTheListingNamesGetsOneRowAndNothingMoreWhileNothingChanges()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Interactive(AgentRows.SessionA, 4242, "tianwen-lib-3a"),
            AgentRows.Background(AgentRows.SessionB, "PIL5 node", "working", pid: 4343, status: "busy"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 10, cacheRead: 5_000, output: 100));

        var first = await PollAsync();

        first.ShouldAllBe(e => e is SessionAddedEvent);
        first.Count.ShouldBe(2);
        _state.Sessions().Select(s => s.Id).Order().ShouldBe(["a1b2c3d4", "b2c3d4e5"]);
        var seq = _state.Seq;

        // The same listing, the same transcripts, polled again and again: no delta.
        (await PollAsync()).ShouldBeEmpty();
        (await PollAsync()).ShouldBeEmpty();
        _state.Seq.ShouldBe(seq);
    }

    [Fact]
    public async Task ATurnAddedToATranscriptMakesExactlyOneChangedDelta()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "tianwen-lib-3a"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 10, output: 100));
        await PollAsync();

        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m2", input: 20, cacheRead: 30_000, output: 200, at: "2026-10-18T09:30:00.000Z"));
        var delta = (await PollAsync()).ShouldHaveSingleItem().ShouldBeOfType<SessionChangedEvent>();

        delta.Session.Id.ShouldBe("a1b2c3d4");
        delta.Session.ContextTokens.ShouldBe(30_020);
        delta.Session.SpendWeighted.ShouldBe(510 + 20 + 3_000 + 1_000);
        (await PollAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task AStatusChangeMakesExactlyOneChangedDelta()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "idle"));
        await PollAsync();

        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "waiting"));
        var delta = (await PollAsync()).ShouldHaveSingleItem().ShouldBeOfType<SessionChangedEvent>();

        delta.Session.State.ShouldBe(SessionState.Waiting);
    }

    [Fact]
    public async Task ASessionThatLeavesTheListingStaysAsEndedThenGoesAfterTheRetention()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "busy"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 10, output: 100));
        await PollAsync();

        _agents.Json = "[]";
        var ended = (await PollAsync()).ShouldHaveSingleItem().ShouldBeOfType<SessionChangedEvent>();
        ended.Session.State.ShouldBe(SessionState.Ended);
        ended.Session.SpendWeighted.ShouldBe(510);

        _time.Advance(TimeSpan.FromHours(23));
        (await PollAsync()).ShouldBeEmpty();
        _state.Sessions().ShouldHaveSingleItem();

        _time.Advance(TimeSpan.FromHours(2));
        var removed = (await PollAsync()).ShouldHaveSingleItem().ShouldBeOfType<SessionRemovedEvent>();
        removed.Id.ShouldBe("a1b2c3d4");
        _state.Sessions().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionThatAgesOutTakesItsKeptImageCopiesWithIt()
    {
        var attachments = new Attachments(Path.Combine(_profile.Folder, "data"));
        var tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance) { Attachments = attachments };
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "busy"));
        await tracker.PollAsync(Ct);
        var shot = Path.Combine(_profile.Folder, "shot.png");
        File.WriteAllBytes(shot, [0x89, 0x50, 0x4E, 0x47]);
        var kept = attachments.Keep("a1b2c3d4", new Artifact { Title = "shot", Location = shot, At = Start }, null);
        var copy = attachments.PathOf("a1b2c3d4", kept.Attachment.ShouldNotBeNull(), "png");
        File.Exists(copy).ShouldBeTrue();

        _agents.Json = "[]";
        await tracker.PollAsync(Ct);
        File.Exists(copy).ShouldBeTrue();
        _time.Advance(TimeSpan.FromHours(25));
        await tracker.PollAsync(Ct);

        _state.Sessions().ShouldBeEmpty();
        Directory.Exists(Path.GetDirectoryName(copy)).ShouldBeFalse();
    }

    [Fact]
    public async Task EveryWayARowEndsSaysWhyAndWorkingAgainClearsIt()
    {
        // Its process went: no longer listed.
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "busy"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 10, output: 100));
        await PollAsync();
        _state.Sessions().Single().EndedBecause.ShouldBeNull();

        _agents.Json = "[]";
        await PollAsync();
        _state.Sessions().Single().EndedBecause.ShouldBe("its process went (no longer listed)");

        // Listed live again: cleared.
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "busy"));
        await PollAsync();
        _state.Sessions().Single().EndedBecause.ShouldBeNull();
    }

    [Fact]
    public async Task ABackgroundJobListedDoneOrFailedWithNoProcessSaysWhich()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, "recent job", "done"),
            AgentRows.Background(AgentRows.SessionB, "recent failure", "failed"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 1));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m2", input: 1));

        await PollAsync();

        _state.Sessions().Single(s => s.Name == "recent job").EndedBecause.ShouldBe("Claude Code lists it as done with no process");
        _state.Sessions().Single(s => s.Name == "recent failure").EndedBecause.ShouldBe("Claude Code lists it as failed with no process");
    }

    [Fact]
    public async Task AResumedRowIsLiveAndSaysNothingOfItsEnd()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "busy"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 10, output: 100));
        await PollAsync();
        _agents.Json = "[]";
        await PollAsync();
        _state.Sessions().Single().EndedBecause.ShouldNotBeNull();

        _tracker.CompleteResume("a1b2c3d4", AgentRows.SessionB);

        var row = _state.Sessions().Single();
        row.State.ShouldBe(SessionState.Working);
        row.EndedBecause.ShouldBeNull();
    }

    /// <summary>
    /// pilot #1996: a slow resume took the short-lived job it printed for the session's new id, while the session ran on under its own. Once
    /// the job is gone and the old id is listed with a process, the row follows its process back, and keeps the other id as an earlier one.
    /// </summary>
    [Fact]
    public async Task ARowAResumeMovedToAJobsIdFollowsItsProcessBackToTheIdItRunsUnder()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "de1-con154-edge-mix", "working", pid: 4242, status: "busy"));
        await PollAsync();
        _tracker.CompleteResume("a1b2c3d4", AgentRows.SessionB);
        _state.Sessions().Single().SessionId.ShouldBe(AgentRows.SessionB);

        // The printed job is listed, short-lived, beside the session's own process: nothing moves yet.
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, "de1-con154-edge-mix", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionB, "de1-con154-edge-mix", "working", pid: 4444, status: "busy"));
        await PollAsync();
        _state.Sessions().Single().SessionId.ShouldBe(AgentRows.SessionB);

        // The job ended with no turn; the session runs on under its own id.
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, "de1-con154-edge-mix", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionB, "de1-con154-edge-mix", "done"));
        await PollAsync();
        await PollAsync();

        var row = _state.Sessions().ShouldHaveSingleItem();
        row.Id.ShouldBe("a1b2c3d4");
        row.SessionId.ShouldBe(AgentRows.SessionA, "the row follows the id its process runs under");
        row.EarlierSessionIds.ShouldNotBeNull().ShouldContain(AgentRows.SessionB);
        row.EarlierSessionIds.ShouldNotContain(AgentRows.SessionA);
        row.State.ShouldNotBe(SessionState.Ended, "its process did not go");
        row.EndedBecause.ShouldBeNull();
    }

    /// <summary>A real forked resume leaves the old id with no process: the row stays on the copy's id (pilot #1996's take-back is not a fork's undo).</summary>
    [Fact]
    public async Task AForkedResumeWhoseOldIdHasNoProcessKeepsTheCopysId()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "de1-w", "working", pid: 4242, status: "busy"));
        await PollAsync();
        _tracker.CompleteResume("a1b2c3d4", AgentRows.SessionB);

        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, "de1-w", "done"),
            AgentRows.Background(AgentRows.SessionB, "de1-w", "working", pid: 4444, status: "busy"));
        await PollAsync();
        await PollAsync();

        var row = _state.Sessions().ShouldHaveSingleItem();
        row.SessionId.ShouldBe(AgentRows.SessionB);
        row.State.ShouldNotBe(SessionState.Ended);
    }

    [Fact]
    public async Task ARenameNoteTheWatchtowerPutsOnTheRowSurvivesTheNextPoll()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "my-own-name", "working", pid: 4242, status: "busy"));
        await PollAsync();
        var row = _state.Sessions().Single();
        _state.PutSession(row with { EndedBecause = "renamed to my-own-name" });

        (await PollAsync()).ShouldBeEmpty();

        _state.Sessions().Single().EndedBecause.ShouldBe("renamed to my-own-name");
    }

    [Fact]
    public async Task ABackgroundSessionListedUnderANewIdIsNotedAsResumedAsIt()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "du1-job", "working", pid: 4242, status: "busy"));
        await PollAsync();

        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "du1-job", "working", pid: 4343, status: "busy"));
        await PollAsync();
        await PollAsync();

        var old = _state.Sessions().Single(s => s.Id == "a1b2c3d4");
        old.State.ShouldBe(SessionState.Ended);
        old.EndedBecause.ShouldBe("resumed as b2c3d4e5");
        _state.Sessions().Single(s => s.Id == "b2c3d4e5").State.ShouldNotBe(SessionState.Ended);
    }

    [Fact]
    public async Task AFreshWatchtowerUnderTheSameNameDoesNotRewriteWhyTheOldOneEnded()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "du1-watchtower", "running", pid: 4242, status: "idle"));
        await PollAsync();
        _agents.Json = "[]";
        await PollAsync();
        var cause = _state.Sessions().Single().EndedBecause;
        cause.ShouldBe("its process went (no longer listed)");

        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "du1-watchtower", "running", pid: 4343, status: "idle"));
        await PollAsync();
        await PollAsync();

        _state.Sessions().Single(s => s.Id == "a1b2c3d4").EndedBecause.ShouldBe(cause);
    }

    [Fact]
    public async Task ASessionEndHookThenALaterEmptyListingKeepsTheHooksReason()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x", status: "busy"));
        await PollAsync();
        _tracker.Hooks.Apply(HookBookTests.HookOf("SessionEnd", ",\"reason\":\"logout\""), Start);

        _agents.Json = "[]";
        await PollAsync();

        _state.Sessions().Single().EndedBecause.ShouldBe("session ended (logout)");
    }

    [Fact]
    public async Task EndedAndFailedBackgroundRowsListWhileRecentAndNotOnceTheirTranscriptIsOlderThanTheRetention()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionA, "recent job", "done"),
            AgentRows.Background(AgentRows.SessionB, "recent failure", "failed"),
            AgentRows.Background(AgentRows.SessionC, "old job", "done"));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionA), Lines.Assistant("m1", input: 1));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m2", input: 1));
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionC), Lines.Assistant("m3", input: 1));
        File.SetLastWriteTimeUtc(_profile.TranscriptPath(AgentRows.SessionA), (Start - TimeSpan.FromHours(2)).UtcDateTime);
        File.SetLastWriteTimeUtc(_profile.TranscriptPath(AgentRows.SessionB), (Start - TimeSpan.FromHours(20)).UtcDateTime);
        File.SetLastWriteTimeUtc(_profile.TranscriptPath(AgentRows.SessionC), (Start - TimeSpan.FromDays(3)).UtcDateTime);

        await PollAsync();

        _state.Sessions().OrderBy(s => s.Name, StringComparer.Ordinal).Select(s => (s.Name, s.State))
            .ShouldBe([("recent failure", SessionState.Failed), ("recent job", SessionState.Ended)]);
    }

    [Fact]
    public async Task ARowPutByAnotherWriterAfterTheTrackerWasMadeIsNotTheTrackersToEnd()
    {
        // The tracker exists, its first poll has not run yet, and something else puts a row (a test, later a command).
        // Whether the poll comes before or after the put is a race on a real node, so the outcome must not depend on it.
        var other = SessionRowBuilder.Build(
            new ClaudeAgentRow(null, AgentRows.SessionB, 1, "C:\\work", "interactive", "other", "busy", null, Start, null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc);
        _state.PutSession(other);
        _agents.Json = "[]";

        (await PollAsync()).ShouldBeEmpty();

        _state.Sessions().ShouldHaveSingleItem().ShouldBe(other);
    }

    [Fact]
    public async Task AListingThatFailsOrIsNotJsonLeavesEverySessionAsItWas()
    {
        _agents.Json = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "x"));
        await PollAsync();
        var seq = _state.Seq;

        _agents.Failure = new IOException("claude is not on PATH");
        (await PollAsync()).ShouldBeEmpty();
        _agents.Failure = null;
        _agents.Json = "claude: please log in";
        (await PollAsync()).ShouldBeEmpty();

        _state.Seq.ShouldBe(seq);
        _state.Sessions().ShouldHaveSingleItem().State.ShouldBe(SessionState.Idle);
    }

    [Fact]
    public async Task ARowRestoredFromTheJournalThatIsNoLongerListedEnds()
    {
        var journal = new InMemoryJournal();
        var before = new NodeState(journal, _time);
        before.PutSession(SessionRowBuilder.Build(
            new ClaudeAgentRow(null, AgentRows.SessionA, 1, "C:\\work", "interactive", "x", "busy", null, Start, null), TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc));
        var restored = new NodeState(journal, _time);
        var tracker = new SessionTracker(restored, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);

        await tracker.PollAsync(Ct);

        restored.Sessions().ShouldHaveSingleItem().State.ShouldBe(SessionState.Ended);
    }

    [Fact]
    public async Task TheRelaysThrowawaySessionIsNoRow()
    {
        var relay = Path.Combine(_profile.Folder, "relay");
        var hidden = _profile.Options() with { HiddenFolders = [relay] };
        var tracker = new SessionTracker(_state, _agents, hidden, () => false, TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<SessionTracker>.Instance);
        _agents.Json = AgentRows.List(
            AgentRows.Interactive(AgentRows.SessionA, 4242, "pil5-say-int"),
            AgentRows.Background(AgentRows.SessionB, "controller", "working", pid: 4343, status: "busy", cwd: (relay + Path.DirectorySeparatorChar).Replace("\\", "\\\\", StringComparison.Ordinal)));

        await tracker.PollAsync(TestContext.Current.CancellationToken);

        _state.Sessions().ShouldHaveSingleItem().Name.ShouldBe("pil5-say-int");
    }

    [Fact]
    public async Task ARowTakesItsRoleFlightAndLegFromItsName()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "PIL5 node", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionA, "du1-watchtower", "running", pid: 4242, status: "idle"));

        await PollAsync();

        var worker = _state.Sessions().Single(s => s.Id == "b2c3d4e5");
        (worker.Role, worker.Flight, worker.Leg, worker.Budget).ShouldBe((SessionRole.Worker, "PIL5", "node", null as long?));
        _state.Sessions().Single(s => s.Id == "a1b2c3d4").Role.ShouldBe(SessionRole.Watchtower);
    }

    [Fact]
    public async Task ARenamedSessionTheNodeStartedKeepsItsRoleFlightAndLegAndItsPrefix()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "du1-pil283-brief", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionA, "du1-watchtower", "running", pid: 4242, status: "idle"));
        await PollAsync();

        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil269-stale-worktree-duplicate", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionA, "pil269-stale-worktree-duplicate-2", "running", pid: 4242, status: "idle"));
        await PollAsync();

        var worker = _state.Sessions().Single(s => s.Id == "b2c3d4e5");
        (worker.Role, worker.Flight, worker.Leg, worker.Name).ShouldBe((SessionRole.Worker, "PIL283", "brief", "du1-pil269-stale-worktree-duplicate"));
        var tower = _state.Sessions().Single(s => s.Id == "a1b2c3d4");
        (tower.Role, tower.Name).ShouldBe((SessionRole.Watchtower, "du1-pil269-stale-worktree-duplicate-2"));
    }

    [Fact]
    public async Task ARenamedSessionIsResumedUnderItsOwnNameAndKeepsItsRoleFlightAndLegAfterwards()
    {
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "du1-pil283-brief", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionA, "du1-watchtower", "running", pid: 4242, status: "idle"));
        await PollAsync();
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil269-stale", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionA, "pil269-stale-2", "running", pid: 4242, status: "idle"));
        await PollAsync();

        // A say to an idle one resumes it: under the name Claude Code lists it by, not the one its row shows.
        var tower = _state.Sessions().Single(s => s.Id == "a1b2c3d4");
        tower.Name.ShouldBe("du1-pil269-stale-2");
        _tracker.ListedName(tower).ShouldBe("pil269-stale-2");
        const string resumedId = "a1b2c3d4-0000-4000-8000-0000000000ff";
        using (_tracker.BeginResume(tower))
        {
            _tracker.CompleteResume(tower.Id, resumedId);
        }
        _agents.Json = AgentRows.List(
            AgentRows.Background(AgentRows.SessionB, "pil269-stale", "working", pid: 4343, status: "busy"),
            AgentRows.Background(resumedId, _tracker.ListedName(tower).ShouldNotBeNull(), "working", pid: 4244, status: "busy"));
        await PollAsync();

        var rows = _state.Sessions();
        rows.Count().ShouldBe(2);
        var after = rows.Single(s => s.Id == "a1b2c3d4");
        (after.Role, after.Name).ShouldBe((SessionRole.Watchtower, "du1-pil269-stale-2"));
        var worker = rows.Single(s => s.Id == "b2c3d4e5");
        (worker.Role, worker.Flight, worker.Leg).ShouldBe((SessionRole.Worker, "PIL283", "brief"));
    }

    [Fact]
    public async Task ARenamedSessionTheNodeNeverStartedStaysAdHoc()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, "someones-job", "working", pid: 4343, status: "busy"));
        await PollAsync();

        var row = _state.Sessions().Single();
        (row.Role, row.Name).ShouldBe((SessionRole.AdHoc, "someones-job"));
    }

    /// <summary>pilot #2218: Windows hands an ended process's id out again, so a session that has no process must not keep one.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASessionThatIsOverHasNoProcessAnyMore(bool stopped)
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "x", "working", pid: 4242, status: "busy"));
        await PollAsync();
        _tracker.LivePids().ShouldBe([("a1b2c3d4", 4242)]);

        if (stopped)
        {
            _tracker.MarkStopped("a1b2c3d4", "stopped by the test");
        }
        else
        {
            _agents.Json = "[]";
            await PollAsync();
        }

        _tracker.LivePids().ShouldBeEmpty();
        _tracker.PidOf("a1b2c3d4").ShouldBeNull();
    }

    [Fact]
    public async Task ASessionThatIsHeldByAResumeKeepsItsProcess()
    {
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "x", "working", pid: 4242, status: "busy"));
        await PollAsync();

        using (_tracker.BeginResume(_state.Sessions().Single()))
        {
            _tracker.MarkStopped("a1b2c3d4", "stopped to be resumed");
            _agents.Json = "[]";
            await PollAsync();

            _tracker.LivePids().ShouldBe([("a1b2c3d4", 4242)]);
        }
    }

    /// <summary>A look sees only that some process has the id, so it says nothing newer about whose it is.</summary>
    [Fact]
    public async Task ALookKeepsWhenTheSessionWasListedAndOneThatLeftTheListingIsListedAgain()
    {
        var tracker = new SessionTracker(_state, _agents, _profile.Options() with { IsAlive = _ => true }, () => false, _time, NullLogger<SessionTracker>.Instance);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionA, "x", "working", pid: 4242, status: "busy"));
        _profile.WriteSessionRecord(4242, """{"status":"busy"}""");
        await tracker.PollAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(5));

        (await tracker.LookAsync("a1b2c3d4", Ct)).ShouldBeTrue();
        tracker.ListedPids().ShouldBe([("a1b2c3d4", 4242, Start)]);

        _agents.Json = "[]";
        await tracker.PollAsync(Ct);
        (await tracker.LookAsync("a1b2c3d4", Ct)).ShouldBeFalse();
        tracker.ListedPids().ShouldBeEmpty();
    }

    private static string Escaped(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);

    [Fact]
    public async Task AListingOfOneShotsInTheSummaryAndDoingFoldersMakesNoRow()
    {
        var data = Path.Combine(Path.GetTempPath(), "pilot-hidden-" + Guid.NewGuid().ToString("N"));
        var tracker = new SessionTracker(_state, _agents, _profile.Options() with { HiddenFolders = [.. NodeFolders.Hidden(data)] }, () => false, _time, NullLogger<SessionTracker>.Instance);
        _agents.Json = AgentRows.List(
            AgentRows.Background("a0000001-0000-4000-8000-000000000000", "summary", "working", pid: 7001, status: "busy", cwd: Escaped(NodeFolders.Summary(data))),
            AgentRows.Background("a0000002-0000-4000-8000-000000000000", "doing", "working", pid: 7002, status: "busy", cwd: Escaped(NodeFolders.Doing(data))),
            AgentRows.Background("a0000003-0000-4000-8000-000000000000", "idea", "working", pid: 7003, status: "busy", cwd: Escaped(NodeFolders.OneShot(data))),
            AgentRows.Background("a0000005-0000-4000-8000-000000000000", "script", "working", pid: 7005, status: "busy", cwd: Escaped(NodeFolders.ScriptReview(data))),
            AgentRows.Background("a0000004-0000-4000-8000-000000000000", "se1-real", "working", pid: 7004, status: "busy"));

        await tracker.PollAsync(Ct);

        _state.Sessions().Select(r => r.Name).ShouldBe(["se1-real"]);
    }

    private static SessionRow Stored(int number, DateTimeOffset started, DateTimeOffset? ended = null, DateTimeOffset? answered = null, string? flight = null) => new()
    {
        Id = $"{number:x8}", SessionId = $"{number:x8}-0000-4000-8000-000000000000", Name = $"s{number}", Kind = SessionKind.Background, Cwd = "/work", Role = SessionRole.Worker, Flight = flight,
        ContextTokens = 0, ContextWindow = 1, State = SessionState.Ended, SpendWeighted = 0, StartedAt = started, EndedAt = ended, LastResponseAt = answered,
    };

    private async Task<string[]> LeftAfterARestartAsync(int polls = 1, string listing = "[]")
    {
        var restarted = new SessionTracker(_state, _agents, _profile.Options(), () => false, _time, NullLogger<SessionTracker>.Instance);
        _agents.Json = listing;
        for (var i = 0; i < polls; i++)
        {
            await restarted.PollAsync(Ct);
        }
        return [.. _state.Sessions().Select(r => r.Name).Order(StringComparer.Ordinal)];
    }

    /// <summary>An ended row's age is counted from its end, its last answer or its start, never from the node's own start: a node restarted more often than the retention kept every row.</summary>
    [Fact]
    public async Task AnEndedRowOlderThanTheRetentionGoesAtTheFirstPollAfterARestart()
    {
        var old = Start - SessionTrackerOptions.DefaultEndedRetention - TimeSpan.FromHours(1);
        var recent = Start - TimeSpan.FromHours(1);
        _state.PutSession(Stored(1, old - TimeSpan.FromDays(1), ended: old));
        _state.PutSession(Stored(2, old - TimeSpan.FromDays(1), answered: old));
        _state.PutSession(Stored(3, old));
        _state.PutSession(Stored(4, old, ended: recent));
        _state.PutSession(Stored(5, old, answered: recent));
        _state.PutSession(Stored(6, recent));

        (await LeftAfterARestartAsync()).ShouldBe(["s4", "s5", "s6"]);
    }

    [Theory]
    [InlineData(FlightState.Flying, true)]
    [InlineData(FlightState.Landed, false)]
    public async Task AnOldEndedRowStaysOnlyWhileItsFlightIsInTheAir(FlightState state, bool stays)
    {
        _state.PutFlight(new FlightRow
        {
            Code = "PIL5", Repo = "pilot", RepoPath = "/r/pilot", Issue = 5, Branch = "flight/pil5", Worktree = "/r/pilot/pil5", Base = "origin/main", State = state, CreatedAt = Start,
        });
        _state.PutSession(Stored(1, Start - TimeSpan.FromDays(5), flight: "pil5"));

        (await LeftAfterARestartAsync()).Length.ShouldBe(stays ? 1 : 0);
    }

    [Theory]
    [InlineData("fixer job")]
    [InlineData("fixer name")]
    [InlineData("open job")]
    [InlineData("untold job")]
    [InlineData("designer")]
    public async Task AnOldEndedRowStaysWhileSomethingWaitsOnIt(string waiter)
    {
        var row = Stored(1, Start - TimeSpan.FromDays(5));
        _state.PutSession(row);
        _state.PutSession(Stored(2, Start - TimeSpan.FromDays(5)));
        switch (waiter)
        {
            case "fixer job":
            case "fixer name":
                _state.PutPrReview(new PrReviewRow
                {
                    Repo = "o/r", Number = 7, Url = "https://github.com/o/r/pull/7", Base = "main", Head = "abc", ClonePath = "/r/o", Worktree = "/r/o/w",
                    Reviewer = "rev", State = PrReviewState.Reviewed, StartedAt = Start, Fixer = row.Name, FixerJob = waiter == "fixer job" ? row.Id : null,
                });
                break;
            case "open job":
            case "untold job":
                _state.PutJob(new JobRow
                {
                    Id = "j1", Command = "dotnet test", Cwd = "/r/w", Owner = row.SessionId, LogPath = "l", Timeout = TimeSpan.FromHours(1), StartedAt = Start,
                    State = waiter == "open job" ? JobState.Queued : JobState.Succeeded,
                });
                break;
            default:
                _state.Designs = () => [new DesignRow { Id = "DSN-1", Title = "t", DesignerJob = row.Id }];
                break;
        }

        (await LeftAfterARestartAsync()).ShouldBe(["s1"]);
    }

    /// <summary>A completed job stays in the listing, where its transcript's age forgets it: not while something waits on it.</summary>
    [Theory]
    [InlineData(FlightState.Flying, true)]
    [InlineData(FlightState.Landed, false)]
    public async Task AListedOldEndedSessionStaysOnlyWhileItsFlightIsInTheAir(FlightState state, bool stays)
    {
        _state.PutFlight(new FlightRow
        {
            Code = "PIL5", Repo = "pilot", RepoPath = "/r/pilot", Issue = 5, Branch = "flight/pil5", Worktree = "/r/pilot/pil5", Base = "origin/main", State = state, CreatedAt = Start,
        });
        // A listed row takes its flight from its name, as a leg's worker is named.
        var row = Stored(1, Start - TimeSpan.FromDays(5), flight: "PIL5") with { Name = "PIL5 node" };
        _state.PutSession(row);
        var old = (Start - TimeSpan.FromDays(5)).ToUnixTimeMilliseconds();

        var left = await LeftAfterARestartAsync(polls: 2, listing: AgentRows.List(AgentRows.Background(row.SessionId, row.Name, "done", startedAt: old)));

        left.Length.ShouldBe(stays ? 1 : 0);
    }

    /// <summary>A session the node did not start has no ledger entry: its row keeps when it ended all the same, so a restart counts its age from there.</summary>
    [Fact]
    public async Task ARowKeepsWhenItEndedUntilItRunsAgain()
    {
        var live = AgentRows.List(AgentRows.Interactive(AgentRows.SessionA, 4242, "by-hand"));
        _agents.Json = live;
        await PollAsync();
        _time.Advance(TimeSpan.FromDays(3));
        _agents.Json = "[]";

        await PollAsync();

        _state.Sessions().ShouldHaveSingleItem().EndedAt.ShouldBe(Start + TimeSpan.FromDays(3));

        _agents.Json = live;
        await PollAsync();

        _state.Sessions().ShouldHaveSingleItem().EndedAt.ShouldBeNull();
    }

    /// <summary>The thousands of rows a store holds from before go over several polls, so none of them holds the state for long.</summary>
    [Fact]
    public async Task OnePollForgetsNoMoreThanItsShareAndTheNextOnesTheRest()
    {
        const int extra = 50;
        for (var i = 1; i <= (2 * SessionTracker.MostForgottenPerPoll) + extra; i++)
        {
            _state.PutSession(Stored(i, Start - TimeSpan.FromDays(5)));
        }

        (await LeftAfterARestartAsync()).Length.ShouldBe(SessionTracker.MostForgottenPerPoll + extra);
        (await LeftAfterARestartAsync(polls: 2)).ShouldBeEmpty();
    }

    [Fact]
    public async Task RowsAlreadyStoredForAHiddenFolderAreForgottenAtTheNextPoll()
    {
        var data = Path.Combine(Path.GetTempPath(), "pilot-hidden-" + Guid.NewGuid().ToString("N"));
        _state.PutSession(new SessionRow
        {
            Id = "a0000009", SessionId = "a0000009-0000-4000-8000-000000000000", Name = "summary", Kind = SessionKind.Background, Cwd = NodeFolders.Summary(data),
            Role = SessionRole.Worker, ContextTokens = 0, ContextWindow = 1, State = SessionState.Ended, SpendWeighted = 0, StartedAt = DateTimeOffset.UnixEpoch,
        });
        // Made after the row is stored: a tracker takes the rows stored when it starts.
        var tracker = new SessionTracker(_state, _agents, _profile.Options() with { HiddenFolders = [.. NodeFolders.Hidden(data)] }, () => false, _time, NullLogger<SessionTracker>.Instance);
        _agents.Json = "[]";

        await tracker.PollAsync(Ct);

        _state.Sessions().ShouldBeEmpty();
    }
}
