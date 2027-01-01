using Pilot.Contracts;

namespace Pilot.Node.Sessions;

/// <summary>Where a session is now: from the agents row's <c>status</c> while it runs, else its <c>state</c>. Port of v1's <c>session_view()</c> status.</summary>
public static class SessionStates
{
    /// <param name="status">busy, idle, waiting or shell (a live session running a shell command, mid-turn): the agents row's, else the session record's. A status not known reads as working while the process is alive.</param>
    /// <param name="state">A background session's: working, blocked, done, failed.</param>
    /// <param name="alive">Whether its process still runs (the agents row has a pid).</param>
    public static SessionState Map(string? status, string? state, bool alive = false)
    {
        if (state == "failed")
        {
            return SessionState.Failed;
        }

        // Claude Code calls a background session's job done once a turn ends, though its process lives on, idle: while
        // it reports a status the session is running, whatever its state says.
        switch (status)
        {
            case Busy:
            case Shell:
                return SessionState.Working;
            case WaitingStatus:
                return SessionState.Waiting;
            case Idle:
                return SessionState.Idle;
        }

        // A status this code does not know, on a live process, is a session mid-turn that Claude Code gave a new name.
        if (alive && !string.IsNullOrEmpty(status))
        {
            return SessionState.Working;
        }

        // Blocked: waiting on something it cannot ask for in the background (an approval). While its process runs it is
        // waiting, not ended, so it reads as waiting on a person and the leg watch rings for it rather than taking it for a
        // stopped session. Claude Code leaves a session it stopped marked blocked too, with no process: that one ended.
        return state switch
        {
            "working" => SessionState.Working,
            "blocked" when alive => SessionState.Waiting,
            _ => SessionState.Ended,
        };
    }

    /// <summary>Whether <paramref name="status"/> says the session is mid-turn: busy, or running a shell command.</summary>
    public static bool IsMidTurn(string? status) => status is Busy or Shell;

    /// <summary>Whether <paramref name="status"/> is one Claude Code status this code knows by name.</summary>
    public static bool IsKnown(string status) => status is Busy or WaitingStatus or Idle or Shell;

    private const string Busy = "busy";
    private const string Shell = "shell";
    internal const string WaitingStatus = "waiting";
    private const string Idle = "idle";

    /// <summary>What a blocked background session waits on, when nothing more precise says.</summary>
    public const string BlockedWaitingFor = "an approval Claude Code cannot ask for in the background (a project's MCP servers, a trust prompt); open the session to answer it";
}

/// <summary>A session's row from its parts. Pure: the same parts always make the same row.</summary>
public static class SessionRowBuilder
{
    /// <summary>
    /// How old a PermissionRequest hook must be before a listing that says busy or shell has the word over it: older than any listing
    /// read before the prompt opened.
    /// </summary>
    private static readonly TimeSpan PromptSettles = TimeSpan.FromSeconds(10);

    /// <summary>The start of <see cref="SessionRow.EndedBecause"/> for a background job Claude Code ended by design once its turn was over (PIL815).</summary>
    public const string TurnFinishedEnd = "Claude Code ended the job after its turn finished";

    /// <param name="agent">The agents row.</param>
    /// <param name="transcripts">What its transcripts say.</param>
    /// <param name="record">Its session record, while its process lives.</param>
    /// <param name="repo">The repo its folder belongs to.</param>
    /// <param name="role">Its role, flight, leg and budget.</param>
    /// <param name="hook">The session's latest hook, which has the last word on a running session's state: it fired on
    /// the transition itself, where the listing is read every few seconds.</param>
    /// <param name="report">What the session reported of itself: applied only while its process lives and it is newer than the hook.</param>
    /// <param name="started">What the node started it with: its model and effort stand in until the transcript has its first response (#1654).</param>
    /// <param name="job">Claude Code's record of the job (its state.json): one whose turn finished and whose process is gone says it ended by design.</param>
    /// <param name="now">When the row is built. A permission prompt that has ended has no hook of its own until the session's next one, so
    /// past <see cref="PromptSettles"/> the listing's busy or shell ends the wait; null leaves the hook the last word.</param>
    public static SessionRow Build(ClaudeAgentRow agent, TranscriptFacts transcripts, SessionRecord? record, string? repo, SessionRoleInfo role, HookState? hook = null, SessionReport? report = null, ClaudeJobRecord? job = null, SessionStartOptions? started = null, DateTimeOffset? now = null)
    {
        var status = agent.Status ?? record?.Status;
        var state = SessionStates.Map(status, agent.State, agent.Pid is not null);
        // The listing says waiting for as long as a prompt stands, also while a hook is held, and busy once it has ended: by Claude
        // Code's own limit, by an answer in the terminal or otherwise, none of which fires a hook before the call's own.
        var promptEnded = hook is { Event: "PermissionRequest", State: SessionState.Waiting } && now - hook.At > PromptSettles
            && agent.Pid is not null && SessionStates.IsMidTurn(status);
        string? hookWaiting = null;
        DateTimeOffset? hookWaitingAt = null;
        string? hookAsking = null;
        // A live process is never ended, whatever a hook said: a background session resumed in place sends its SessionEnd
        // after the resumed process is up, and that once left every watchtower the node told something as ended while it
        // ran on, so the node started another (eleven alive at once on DE1, 2026-10-23).
        if (!promptEnded && hook?.State is { } hooked && (agent.Pid is not null ? hooked != SessionState.Ended : hooked == SessionState.Ended))
        {
            state = hooked;
            hookWaiting = hook.WaitingFor;
            hookWaitingAt = hooked == SessionState.Waiting ? hook.At : null;
            hookAsking = hooked == SessionState.Waiting ? hook.Asking : null;
        }
        SessionReport? reported = null;
        // A blocked report is followed by the turn's own Stop (or an idle_prompt): those only say the turn ended, which is
        // what a blocked session does, so they must not clear it. Only work taken up again, a newer report or an end does.
        var endOfTurn = hook is { State: SessionState.Idle, ApiError: null, Event: "Stop" or "Notification" };
        if (report is not null && agent.Pid is not null
            && (hook is null || report.At > hook.At || (report.State == ReportBook.Blocked && endOfTurn))
            && report.State is ReportBook.Idle or ReportBook.Working or ReportBook.Blocked
            // A person answered after the report (while the node was down, so no hook dropped it): the wait is over.
            && !(report.State == ReportBook.Blocked && transcripts.PersonPromptAt is { } prompted && prompted > report.At))
        {
            reported = report;
            hookAsking = null;
            switch (report.State)
            {
                case ReportBook.Working:
                    state = SessionState.Working;
                    hookWaiting = null;
                    hookWaitingAt = null;
                    break;
                case ReportBook.Idle:
                    state = SessionState.Idle;
                    hookWaiting = null;
                    hookWaitingAt = null;
                    break;
                default:
                    state = SessionState.Waiting;
                    hookWaiting = report.Message ?? "blocked (no reason given)";
                    hookWaitingAt = report.At;
                    break;
            }
        }
        // A resumed worker whose turn ended (its Stop hook fired after its last start, held or let through) and whose process then
        // exited with Claude Code's job record reading failed ended its turn; it did not crash (SE1 2026-11-27, a9d21c70). A real
        // crash has no Stop since the resume, or an API error.
        var turnEndedThenFailed = agent.Pid is null && agent.Kind == "background" && state == SessionState.Failed && transcripts.Stop?.Error is null
            && hook is { Event: "Stop", State: SessionState.Idle, ApiError: null } stop && stop.At >= (agent.StartedAt ?? DateTimeOffset.MinValue);
        if (turnEndedThenFailed)
        {
            state = SessionState.Ended;
        }
        var waiting = state == SessionState.Waiting;
        var endedBecause = state is SessionState.Ended or SessionState.Failed ? EndedBecause(agent, state, hook, job, turnEndedThenFailed) : null;
        var pending = waiting ? transcripts.PendingTool : null;
        // A question is no call it asks leave to run: what it waits on (WaitingFor) is the question already.
        // The PermissionRequest hook names the very call that asks; the transcript's last call with no result is the next best.
        var asking = waiting ? hookAsking ?? (pending is null ? null : PermissionAsks.Asking(pending.Name, pending.Summary)) : null;
        // The transcript's record of an API stop, or the hook's; a later reply or turn clears both.
        var apiError = transcripts.Stop?.Error ?? (hook?.State is SessionState.Working ? null : hook?.ApiError);
        return new SessionRow
        {
            Id = agent.ShortId,
            SessionId = agent.SessionId,
            Name = agent.Name is { Length: > 0 } ? agent.Name : agent.ShortId,
            Kind = string.Equals(agent.Kind, "background", StringComparison.Ordinal) ? SessionKind.Background : SessionKind.Interactive,
            Cwd = agent.Cwd,
            Repo = repo,
            Role = role.Role,
            Flight = role.Flight,
            Leg = role.Leg,
            Model = transcripts.Model ?? (started is null ? null : SessionModelCheck.Flag(started.Arguments, "--model")),
            Effort = transcripts.Effort ?? (started is null ? null : SessionModelCheck.Flag(started.Arguments, "--effort")),
            ContextTokens = transcripts.ContextTokens,
            ContextWindow = ContextWindows.For(transcripts.Model, transcripts.RequestedModel, transcripts.ContextTokens),
            LastResponseAt = transcripts.LastResponseAt,
            LastRequestAt = transcripts.LastRequestAt,
            PersonPromptAt = transcripts.PersonPromptAt,
            State = state,
            WaitingFor = waiting
                ? hookWaiting ?? agent.WaitingFor ?? record?.WaitingFor ?? transcripts.PendingQuestion ?? (agent.State == "blocked" ? SessionStates.BlockedWaitingFor : null)
                : null,
            // The hook fired the moment it began to wait; the pending call's line is the next best word on when.
            WaitingSince = waiting ? hookWaitingAt ?? pending?.At : null,
            Asking = asking,
            // The listing keeps saying waiting for a session whose process died at the prompt; nobody is there to answer.
            // The same for an idle one: a session stopped from outside (claude stop) still lists idle, with no process (PIL530).
            Gone = state is SessionState.Waiting or SessionState.Idle && agent.Pid is null,
            SpendWeighted = transcripts.SpendWeighted,
            Subagents = transcripts.Subagents is { Count: > 0 } subagents ? [.. subagents] : null,
            ApiError = apiError,
            LastTurnEnd = apiError ?? transcripts.StopReason ?? (hook?.EndReason is { Length: > 0 } hookEnd ? hookEnd : hook is { Event: { Length: > 0 } hookEvent, State: SessionState.Idle or SessionState.Ended } ? $"the {hookEvent} hook" : null),
            ApiErrorResetsAt = transcripts.Stop?.ResetsAt,
            Budget = role.Budget,
            EndedBecause = endedBecause,
            RemoteControlUrl = record?.BridgeSessionId is { Length: > 0 } bridge ? $"https://claude.ai/code/{bridge}" : null,
            StartedAt = agent.StartedAt ?? DateTimeOffset.UnixEpoch,
            Reported = reported?.State,
            ReportedAt = reported?.At,
        };
    }

    /// <summary>
    /// Why a row the listing and hooks say ended did: its SessionEnd hook's word, else (for a background job whose record reads a
    /// finished turn) that Claude Code ended it after the turn, which it does by design (PIL815), else the listing's state with no process.
    /// </summary>
    private static string? EndedBecause(ClaudeAgentRow agent, SessionState state, HookState? hook, ClaudeJobRecord? job, bool failedAfterTurn = false)
    {
        if (failedAfterTurn)
        {
            return $"{TurnFinishedEnd} (failed after its turn ended{(hook?.StopHeld == true ? $", stop held: {hook.StopHeldReason ?? "files not committed"}" : "")})";
        }
        if (hook is { State: SessionState.Ended } ended && agent.Pid is null)
        {
            return ended.EndReason is { Length: > 0 } reason ? $"session ended ({reason})" : "session ended";
        }
        if (agent.Pid is null && state == SessionState.Ended && job is { TurnFinished: true })
        {
            return $"{TurnFinishedEnd} ({job.State.ToLowerInvariant()})";
        }
        if (agent.Pid is null)
        {
            var listed = agent.State is { Length: > 0 } s ? s : state.ToString().ToLowerInvariant();
            return $"Claude Code lists it as {listed} with no process";
        }
        return null;
    }
}

/// <summary>The repo a folder belongs to: the git root of a checkout, or of the main checkout a linked worktree was made from.</summary>
public static class RepoOf
{
    /// <returns>The repo's folder name (<c>pilot</c>), or null outside any repo.</returns>
    public static string? Find(string? cwd)
    {
        if (string.IsNullOrEmpty(cwd))
        {
            return null;
        }

        try
        {
            for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
            {
                var dotGit = Path.Combine(dir.FullName, ".git");
                if (Directory.Exists(dotGit))
                {
                    return dir.Name;
                }
                if (File.Exists(dotGit))
                {
                    return MainCheckout(File.ReadAllText(dotGit)) ?? dir.Name;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return null;
    }

    /// <summary>A linked worktree's <c>.git</c> file says <c>gitdir: &lt;main&gt;/.git/worktrees/&lt;name&gt;</c>: the folder holding that <c>.git</c> is the repo.</summary>
    private static string? MainCheckout(string dotGitFile)
    {
        const string prefix = "gitdir:";
        var line = dotGitFile.Split('\n', 2)[0].Trim();
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var gitDir = line[prefix.Length..].Trim().Replace('\\', '/');
        var marker = gitDir.LastIndexOf("/.git/worktrees/", StringComparison.Ordinal);
        if (marker <= 0)
        {
            return null;
        }
        var name = gitDir[..marker].Split('/')[^1];
        return name.Length > 0 ? name : null;
    }
}
