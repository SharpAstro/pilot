using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>How an agents row, a record, a name and v1's registry make a <see cref="SessionRow"/>.</summary>
public sealed class SessionRowTests : IDisposable
{
    private readonly TempProfile _profile = new TempProfile();

    public void Dispose() => _profile.Dispose();

    [Theory]
    [InlineData("busy", "working", SessionState.Working)]
    [InlineData("idle", null, SessionState.Idle)]
    [InlineData("waiting", null, SessionState.Waiting)]
    [InlineData("busy", null, SessionState.Working)]
    [InlineData(null, "working", SessionState.Working)]
    [InlineData(null, "blocked", SessionState.Waiting, true)]
    // Claude Code leaves a background session it stopped marked blocked, with no process left: ended.
    [InlineData(null, "blocked", SessionState.Ended)]
    [InlineData(null, "done", SessionState.Ended)]
    [InlineData(null, "failed", SessionState.Failed)]
    // A background job Claude Code calls done once a turn ends, its process still there and idle.
    [InlineData("idle", "done", SessionState.Idle)]
    [InlineData("busy", "failed", SessionState.Failed)]
    [InlineData(null, null, SessionState.Ended)]
    // A live session running a shell command, or under a status this code does not know, is mid-turn.
    [InlineData("shell", null, SessionState.Working, true)]
    [InlineData("shell", "done", SessionState.Working, true)]
    [InlineData("compacting", null, SessionState.Working, true)]
    [InlineData("compacting", "blocked", SessionState.Working, true)]
    [InlineData("compacting", null, SessionState.Ended)]
    [InlineData("compacting", "done", SessionState.Ended)]
    public void AStateComesFromTheStatusWhileItRunsElseFromTheState(string? status, string? state, SessionState expected, bool alive = false)
    {
        SessionStates.Map(status, state, alive).ShouldBe(expected);
    }

    [Fact]
    public void ARowWithNoResponseYetCarriesTheModelAndEffortTheNodeStartedItWith()
    {
        var agent = ClaudeAgentsJson.Parse(AgentRows.List(AgentRows.Background(AgentRows.SessionB, "du1-worker", "busy"))).ShouldNotBeNull().Single();
        var started = new SessionStartOptions("du1-worker", "job", ["--model", "sonnet", "--effort", "high"]);

        var row = SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, started: started);
        (row.Model, row.Effort).ShouldBe(("sonnet", "high"));

        // Without a start record nothing is made up; with a transcript's own words they win.
        var none = SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc);
        (none.Model, none.Effort).ShouldBe((null, null));
        var said = SessionRowBuilder.Build(agent, TranscriptFacts.None with { Model = "claude-opus-5-5", Effort = "xhigh" }, null, null, SessionRoleInfo.AdHoc, started: started);
        (said.Model, said.Effort).ShouldBe(("claude-opus-5-5", "xhigh"));
    }

    [Fact]
    public void AFailedJobWhoseTurnEndedBeforeItsProcessWentIsEndedAfterItsTurnNotFailed()
    {
        var agent = ClaudeAgentsJson.Parse(AgentRows.List(AgentRows.Background(AgentRows.SessionB, "du1-worker", "failed"))).ShouldNotBeNull().Single();
        var resumed = agent.StartedAt ?? throw new InvalidOperationException("the fixture has a start");
        var stop = new HookState("Stop", resumed.AddMinutes(5), SessionState.Idle, null, null);

        var row = SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop);
        row.State.ShouldBe(SessionState.Ended);
        row.EndedBecause.ShouldNotBeNull().ShouldStartWith(SessionRowBuilder.TurnFinishedEnd);
        row.EndedBecause.ShouldNotContain("stop held");

        // The hook held that stop: the row says so.
        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop with { StopHeld = true })
            .EndedBecause.ShouldNotBeNull().ShouldContain("stop held: files not committed");

        // A stop held for commits not pushed says so.
        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop with { StopHeld = true, StopHeldReason = "commits not pushed" })
            .EndedBecause.ShouldNotBeNull().ShouldContain("stop held: commits not pushed");

        // A real crash: no Stop since the resume, no hook at all, or an API error.
        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop with { At = resumed.AddMinutes(-5) }).State.ShouldBe(SessionState.Failed);
        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc).State.ShouldBe(SessionState.Failed);
        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop with { ApiError = "rate_limit" }).State.ShouldBe(SessionState.Failed);
        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop with { Event = "PostToolUse", State = SessionState.Working }).State.ShouldBe(SessionState.Failed);

        // PIL1382 review note: the guard is the background kind; an interactive row (no pid, state failed) with the same Stop is still Failed.
        var interactive = ClaudeAgentsJson.Parse(AgentRows.List(AgentRows.Background(AgentRows.SessionB, "du1-worker", "failed").Replace("\"kind\":\"background\"", "\"kind\":\"interactive\""))).ShouldNotBeNull().Single();
        var interactiveRow = SessionRowBuilder.Build(interactive, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc, stop);
        interactiveRow.State.ShouldBe(SessionState.Failed);
        (interactiveRow.EndedBecause ?? "").ShouldNotStartWith(SessionRowBuilder.TurnFinishedEnd);
    }

    [Fact]
    public void AnInteractiveRowAndABackgroundRowMakeTheirRows()
    {
        var rows = ClaudeAgentsJson.Parse(AgentRows.List(
            AgentRows.Interactive(AgentRows.SessionA, 4242, "tianwen-lib-3a", status: "waiting"),
            AgentRows.Background(AgentRows.SessionB, "PIL5 node", "working", pid: 4343, status: "busy"),
            AgentRows.Background(AgentRows.SessionC, "old job", "done"))).ShouldNotBeNull();
        _profile.WriteSessionRecord(4242, "{\"pid\":4242,\"status\":\"waiting\",\"waitingFor\":\"approve Bash\",\"bridgeSessionId\":\"session_01Fake\"}");

        var interactive = SessionRowBuilder.Build(rows[0], TranscriptFacts.None, _profile.Profile.ReadSessionRecord(4242), "repo", SessionRoleInfo.AdHoc);
        var background = SessionRowBuilder.Build(rows[1], TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc);
        var done = SessionRowBuilder.Build(rows[2], TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc);

        // An interactive row has no id: the short id is the session id's first eight digits.
        interactive.Id.ShouldBe("a1b2c3d4");
        interactive.SessionId.ShouldBe(AgentRows.SessionA);
        interactive.Name.ShouldBe("tianwen-lib-3a");
        interactive.Kind.ShouldBe(SessionKind.Interactive);
        interactive.Cwd.ShouldBe("C:\\work\\repo");
        interactive.State.ShouldBe(SessionState.Waiting);
        interactive.WaitingFor.ShouldBe("approve Bash");
        interactive.RemoteControlUrl.ShouldBe("https://claude.ai/code/session_01Fake");
        interactive.StartedAt.ShouldBe(DateTimeOffset.FromUnixTimeMilliseconds(1792000000000));

        background.Id.ShouldBe("b2c3d4e5");
        background.Kind.ShouldBe(SessionKind.Background);
        background.State.ShouldBe(SessionState.Working);
        background.WaitingFor.ShouldBeNull();
        background.RemoteControlUrl.ShouldBeNull();

        done.State.ShouldBe(SessionState.Ended);
    }

    [Fact]
    public void ASessionWithoutANameIsNamedByItsId()
    {
        var agent = new ClaudeAgentRow(null, AgentRows.SessionA, 1, "C:\\work", "interactive", null, "idle", null, null, null);

        SessionRowBuilder.Build(agent, TranscriptFacts.None, null, null, SessionRoleInfo.AdHoc).Name.ShouldBe("a1b2c3d4");
    }

    [Fact]
    public void AWaitingSessionWithNoWaitingForSaysTheQuestionTheTranscriptHolds()
    {
        var agent = new ClaudeAgentRow(null, AgentRows.SessionA, 1, "C:\\work", "interactive", "x", "waiting", null, null, null);
        var facts = TranscriptFacts.None with { PendingQuestion = "Which option?" };

        SessionRowBuilder.Build(agent, facts, null, null, SessionRoleInfo.AdHoc).WaitingFor.ShouldBe("Which option?");
        SessionRowBuilder.Build(agent with { Status = "idle" }, facts, null, null, SessionRoleInfo.AdHoc).WaitingFor.ShouldBeNull();
    }

    [Fact]
    public void WhyTheLastTurnEndedIsTheApiErrorElseTheStopReasonElseTheHooksEndElseTheHookThatEndedIt()
    {
        var idle = new ClaudeAgentRow(null, AgentRows.SessionA, 1, "C:\\work", "background", "PIL5 node", "idle", null, null, null);
        var gone = idle with { Pid = null };
        var at = new DateTimeOffset(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);
        var stopHook = new HookState("Stop", at, SessionState.Idle, null, ApiError: "rate_limit_error");
        var endHook = new HookState("SessionEnd", at, SessionState.Ended, null, ApiError: null, EndReason: "prompt_input_exit");
        var every = TranscriptFacts.None with { Stop = new ApiStop("usage_limit_reached", at.AddHours(1)), StopReason = "end_turn" };
        string? Why(ClaudeAgentRow agent, TranscriptFacts facts, HookState? hook) =>
            SessionRowBuilder.Build(agent, facts, null, null, SessionRoleInfo.AdHoc, hook).LastTurnEnd;

        // Every source present: the transcript's apiError wins over the hook's, the stop_reason and the hook.
        Why(idle, every, stopHook).ShouldBe("usage_limit_reached");
        Why(gone, every, endHook with { ApiError = "overloaded_error" }).ShouldBe("usage_limit_reached");
        // No apiError in the transcript: the hook's apiError, still before the stop_reason.
        Why(idle, every with { Stop = null }, stopHook).ShouldBe("rate_limit_error");
        // No apiError at all: the last assistant message's stop_reason.
        Why(idle, every with { Stop = null }, stopHook with { ApiError = null }).ShouldBe("end_turn");
        Why(gone, every with { Stop = null }, endHook).ShouldBe("end_turn");
        // No stop_reason: the ending hook's reason.
        Why(gone, TranscriptFacts.None, endHook).ShouldBe("prompt_input_exit");
        // No reason on the hook: the hook that ended the turn, by its event.
        Why(idle, TranscriptFacts.None, stopHook with { ApiError = null }).ShouldBe("the Stop hook");
        Why(gone, TranscriptFacts.None, endHook with { EndReason = null }).ShouldBe("the SessionEnd hook");
        // Nothing to go on: unknown. A working hook's apiError is a stop a later turn cleared, and a working hook ended no turn.
        Why(idle, TranscriptFacts.None, null).ShouldBeNull();
        Why(idle with { Status = "busy" }, TranscriptFacts.None, new HookState("UserPromptSubmit", at, SessionState.Working, null, ApiError: "rate_limit_error")).ShouldBeNull();
    }

    [Fact]
    public void AListingThatIsNotAnArrayIsNoListing()
    {
        ClaudeAgentsJson.Parse("").ShouldBeNull();
        ClaudeAgentsJson.Parse("claude: not logged in").ShouldBeNull();
        ClaudeAgentsJson.Parse("{\"error\":1}").ShouldBeNull();
        ClaudeAgentsJson.Parse("[]").ShouldBeEmpty();
        // A row with no session id, or one that is no id, has no transcript to follow.
        ClaudeAgentsJson.Parse("[{\"name\":\"x\"},{\"sessionId\":\"../x\"}]").ShouldBeEmpty();
    }

    [Theory]
    [InlineData("du1-watchtower")]
    [InlineData("watchtower")]
    public void AWatchtowerIsNamedLikeOne(string name)
    {
        SessionRoles.Resolve(name).ShouldBe(new SessionRoleInfo(SessionRole.Watchtower, null, null, null));
    }

    [Fact]
    public void AnInteractiveSessionNamedLikeAWatchtowerIsNone() =>
        SessionRoles.Resolve("surface-watchtower", background: false).ShouldBe(SessionRoleInfo.AdHoc);

    [Theory]
    [InlineData("autopilot")]
    [InlineData("pilot-dashboard")]
    public void V1sNamesAreNoWatchtower(string name)
    {
        SessionRoles.Resolve(name).Role.ShouldNotBe(SessionRole.Watchtower);
    }

    [Theory]
    [InlineData("PIL5 node", "PIL5", "node")]
    [InlineData("TIA1611a release notes", "TIA1611a", "release notes")]
    [InlineData("DPS1 scaffold", "DPS1", "scaffold")]
    public void AWorkersFlightAndLegComeFromItsName(string name, string flight, string leg)
    {
        SessionRoles.Resolve(name).ShouldBe(new SessionRoleInfo(SessionRole.Worker, flight, leg, null));
    }

    [Theory]
    [InlineData("tianwen-lib-3a")]
    [InlineData("pilot-43")]
    [InlineData("Review Measurements phase 2 epic")]
    [InlineData("w-node")]
    [InlineData(null)]
    [InlineData("")]
    public void AnythingElseIsAdHoc(string? name)
    {
        SessionRoles.Resolve(name).ShouldBe(SessionRoleInfo.AdHoc);
    }

    [Fact]
    public void ARepoIsTheGitRootOfTheFolderAndALinkedWorktreeMapsToItsMainCheckout()
    {
        var main = Path.Combine(_profile.Folder, "code", "pilot");
        Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "w-node"));
        Directory.CreateDirectory(Path.Combine(main, "src", "deep"));
        var worktree = Path.Combine(main, ".claude", "worktrees", "w-node");
        Directory.CreateDirectory(Path.Combine(worktree, "src"));
        File.WriteAllText(Path.Combine(worktree, ".git"), $"gitdir: {Path.Combine(main, ".git", "worktrees", "w-node")}\n");
        // A worktree kept elsewhere still names its repo by the main checkout.
        var elsewhere = Path.Combine(_profile.Folder, "trees", "w-gui");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, ".git"), $"gitdir: {Path.Combine(main, ".git", "worktrees", "w-gui").Replace('\\', '/')}\n");

        RepoOf.Find(Path.Combine(main, "src", "deep")).ShouldBe("pilot");
        RepoOf.Find(Path.Combine(worktree, "src")).ShouldBe("pilot");
        RepoOf.Find(elsewhere).ShouldBe("pilot");
        RepoOf.Find(Path.Combine(_profile.Folder, "claude")).ShouldBeNull();
        RepoOf.Find("").ShouldBeNull();
    }
}
