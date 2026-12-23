using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The sweep of ended Claude Code jobs (pilot #891): what it stops and removes, and what it never touches.</summary>
public sealed class ClaudeJobSweepTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Old = TimeSpan.FromDays(2);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2js-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state;
    private readonly ManualTime _time = new(Start);
    private readonly SessionLedger _ledger;
    private readonly FakeJobs _jobs;
    private readonly FakeClaudeAgents _agents = new();
    private readonly StringWriter _log = new();
    private readonly List<(string Id, int Pid)> _processes = [];
    private SessionRow? _watchtower;

    public ClaudeJobSweepTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _ledger = new SessionLedger(time: _time);
        Directory.CreateDirectory(Jobs);
        _jobs = new FakeJobs(Jobs);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Jobs => Path.Combine(_root, "jobs");

    public void Dispose() => TestDirs.DeleteTree(_root);

    private ClaudeJobSweep Sweep() => new(_state, _ledger, _jobs, _agents, "se1", _time)
    {
        CurrentWatchtower = () => _watchtower,
        Error = _log,
    };

    private static string Full(string id) => id + "-0000-4000-8000-000000000000";

    // A job folder as Claude Code writes it: only the fields the sweep reads.
    private string Job(string id, string state, string name, TimeSpan updatedAgo, string? worktree = null)
    {
        var folder = Path.Combine(Jobs, id);
        Directory.CreateDirectory(folder);
        var at = (Start - updatedAgo).ToString("O");
        File.WriteAllText(Path.Combine(folder, "state.json"), System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?>
        {
            ["state"] = state, ["name"] = name, ["sessionId"] = Full(id), ["worktreePath"] = worktree, ["createdAt"] = at, ["updatedAt"] = at,
        }));
        return folder;
    }

    // A process the listing shows for the job.
    private void Process(string id, string name)
    {
        _processes.Add((id, 100 + _processes.Count));
        _agents.Json = "[" + string.Join(",", _processes.Select(p =>
            $$"""{"id":"{{p.Id}}","sessionId":"{{Full(p.Id)}}","pid":{{p.Pid}},"cwd":"/x","kind":"background","name":"{{name}}","state":"working","status":"idle"}""")) + "]";
    }

    private void Row(string id, string name, SessionState state, string[]? earlier = null) => _state.PutSession(new SessionRow
    {
        Id = id, SessionId = Full(id), EarlierSessionIds = earlier, Name = name, Kind = SessionKind.Background, Cwd = "/x",
        Role = SessionRoles.Resolve(name).Role, ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Start - Old,
    });

    private void Ledgered(string id, string name, string? endReason = null)
    {
        _ledger.Started(id, name, SessionRoles.Resolve(name), SessionStartReasons.LegLaunch, null);
        if (endReason is not null)
        {
            _ledger.Stopped([id], endReason, "node");
        }
    }

    [Fact]
    public async Task An_ended_ledger_job_is_stopped_then_removed()
    {
        Job("aaaa1111", "done", "se1-pil891-job-sweep", TimeSpan.FromMinutes(5));
        Ledgered("aaaa1111", "se1-pil891-job-sweep", SessionEndReasons.Landed);
        Process("aaaa1111", "se1-pil891-job-sweep");

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["stop aaaa1111", "rm aaaa1111"]);
        result.Removed.ShouldBe(1);
        result.Stopped.ShouldBe(1);
        _log.ToString().ShouldContain("aaaa1111 se1-pil891-job-sweep");
    }

    [Fact]
    public async Task An_ended_row_job_with_no_process_is_removed_without_a_stop()
    {
        Job("bbbb2222", "stopped", "se1-pil891-nudge", TimeSpan.FromMinutes(5));
        Row("bbbb2222", "se1-pil891-nudge", SessionState.Ended);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm bbbb2222"]);
    }

    /// <summary>PIL1008: a PR fixer's name resolves to the Fixer role, so its old blocked job is pilot's to sweep even with no ledger entry.</summary>
    [Fact]
    public async Task A_fixers_job_with_a_pilot_name_and_no_ledger_entry_is_pilots_to_sweep()
    {
        Job("bbbb4444", "blocked", "se1-fix-pilot-900", Old);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm bbbb4444"]);
    }

    /// <summary>
    /// #893 with #891: a session that ended after its finished turn while it owns a running pilot job is resumed by that job's end, so its
    /// Claude Code job is not swept until then (PIL855's review).
    /// </summary>
    [Fact]
    public async Task An_ended_row_that_owns_a_running_job_keeps_its_claude_job()
    {
        Job("bbbb3333", "stopped", "se1-pil891-review", TimeSpan.FromMinutes(5));
        Row("bbbb3333", "se1-pil891-review", SessionState.Ended);
        _state.PutJob(new JobRow { Id = "j1", Command = "dotnet build", Cwd = _root, State = JobState.Running, Owner = "bbbb3333", LogPath = Path.Combine(_root, "j1.log"), Timeout = TimeSpan.FromMinutes(30), StartedAt = Start });

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    private async Task<IReadOnlyList<string>> SweepOwnerOfEndedJob(bool told, TimeSpan endedAgo)
    {
        Job("bbbb6666", "stopped", "se1-pil1766-review", TimeSpan.FromMinutes(5));
        Row("bbbb6666", "se1-pil1766-review", SessionState.Failed);
        Ledgered("bbbb6666", "se1-pil1766-review", SessionEndReasons.Crashed);
        _state.PutJob(new JobRow
        {
            Id = "j1766", Command = "dotnet build", Cwd = _root, State = JobState.Succeeded, Owner = "bbbb6666", LogPath = Path.Combine(_root, "j1766.log"),
            Timeout = TimeSpan.FromMinutes(30), StartedAt = Start - endedAgo - TimeSpan.FromMinutes(5), EndedAt = Start - endedAgo, Told = told,
        });

        await Sweep().SweepAsync(Ct);

        return _jobs.Calls;
    }

    /// <summary>#1766: a job that ended while the node was down is still untold, so its crashed owner's Claude Code job stays for the tell's resume.</summary>
    [Fact]
    public async Task A_crashed_owner_of_an_ended_untold_job_keeps_its_claude_job() =>
        (await SweepOwnerOfEndedJob(told: false, TimeSpan.FromMinutes(1))).ShouldBeEmpty();

    [Fact]
    public async Task A_crashed_owner_of_an_ended_told_job_is_removed() =>
        (await SweepOwnerOfEndedJob(told: true, TimeSpan.FromMinutes(1))).ShouldBe(["rm bbbb6666"]);

    [Fact]
    public async Task A_crashed_owner_of_a_job_untold_for_over_a_day_is_removed() =>
        (await SweepOwnerOfEndedJob(told: false, TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1))).ShouldBe(["rm bbbb6666"]);

    [Fact]
    public async Task A_ledger_job_is_known_by_the_first_eight_characters_of_a_later_session_id()
    {
        // The folder is named by the id the job started under; the ledger keeps only the later session's full id.
        Job("cccc3333", "done", "renamed by claude", TimeSpan.FromMinutes(5));
        _ledger.Started("zzzz9999", "se1-pil891-x", SessionRoles.Resolve("se1-pil891-x"), SessionStartReasons.LegLaunch, null);
        _ledger.Observe(new SessionRow
        {
            Id = "zzzz9999", SessionId = Full("cccc3333"), Name = "x", Kind = SessionKind.Background, Cwd = "/x", Role = SessionRole.Worker,
            ContextTokens = 0, ContextWindow = 1, State = SessionState.Ended, SpendWeighted = 0, StartedAt = Start,
        }, Start);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm cccc3333"]);
    }

    [Theory]
    [InlineData("se1-aaa123-leg")]
    [InlineData("se1-watchtower")]
    public async Task A_blocked_pilot_role_job_over_a_day_old_with_no_process_is_removed(string name)
    {
        Job("dddd4444", "blocked", name, Old);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm dddd4444"]);
    }

    [Fact]
    public async Task A_blocked_job_under_a_day_old_is_left()
    {
        Job("eeee5555", "blocked", "se1-aaa123-leg", TimeSpan.FromHours(23));

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_blocked_job_with_a_process_is_left()
    {
        Job("ffff6666", "blocked", "se1-aaa123-leg", Old);
        Process("ffff6666", "se1-aaa123-leg");

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_job_of_a_live_row_is_left_under_its_id_and_its_earlier_ids()
    {
        Job("11110000", "blocked", "se1-aaa123-leg", Old);
        Job("22220000", "blocked", "se1-bbb456-leg", Old);
        Row("11110000", "se1-aaa123-leg", SessionState.Working);
        // Resumed since: the live row is a later id and remembers the folder's.
        Row("33330000", "se1-bbb456-leg", SessionState.Idle, earlier: [Full("22220000")]);
        Ledgered("11110000", "se1-aaa123-leg", SessionEndReasons.Finished);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_current_watchtowers_job_is_left()
    {
        Job("44440000", "blocked", "se1-watchtower", Old);
        Row("44440000", "se1-watchtower", SessionState.Ended);
        Ledgered("44440000", "se1-watchtower", SessionEndReasons.Finished);
        _watchtower = _state.Sessions().Single();

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_replaced_watchtower_is_removed()
    {
        Job("55550000", "blocked", "se1-watchtower", Old);
        Row("55550000", "se1-watchtower", SessionState.Ended);
        Ledgered("55550000", "se1-watchtower", SessionEndReasons.Watchtower);
        Row("66660000", "se1-watchtower", SessionState.Idle);
        _watchtower = _state.Sessions().Single(s => s.Id == "66660000");

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm 55550000"]);
    }

    [Theory]
    [InlineData("de1-aaa123-leg")]
    [InlineData("a person's own session")]
    public async Task A_job_pilot_did_not_start_is_left(string name)
    {
        // Old, blocked, and its row ended: still not pilot's, so not touched.
        Job("77770000", "blocked", name, Old);
        Row("77770000", name, SessionState.Ended);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_fixers_old_blocked_job_with_an_ended_row_is_removed_like_any_pilot_session()
    {
        // A PR fixer is pilot's own role now (PIL1008), so the sweep treats its job as it does a reviewer's.
        const string name = "se1-fix-sdlvulkan-renderer-153";
        Job("77770000", "blocked", name, Old);
        Row("77770000", name, SessionState.Ended);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm 77770000"]);
    }

    [Fact]
    public async Task A_job_whose_worktree_still_exists_is_stopped_and_not_removed_until_it_is_gone()
    {
        var plane = Path.Combine(_root, "plane");
        Directory.CreateDirectory(plane);
        File.WriteAllText(Path.Combine(plane, ".git"), "gitdir: elsewhere");
        Job("88880000", "done", "se1-aaa123-leg", TimeSpan.FromMinutes(5), worktree: plane);
        Ledgered("88880000", "se1-aaa123-leg", SessionEndReasons.Landed);
        Process("88880000", "se1-aaa123-leg");

        var first = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["stop 88880000"]);
        first.Kept.ShouldBe(1);

        Directory.Delete(plane, recursive: true);
        _processes.Clear();
        _agents.Json = "[]";
        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["stop 88880000", "rm 88880000"]);
    }

    [Fact]
    public async Task A_job_whose_worktree_folder_was_left_empty_is_removed()
    {
        // A removal that could not finish leaves the folder with nothing in it: no worktree, so nothing to keep the job for (pilot #1564).
        var plane = Path.Combine(_root, "emptied");
        Directory.CreateDirectory(plane);
        Job("99990000", "done", "se1-aaa123-leg", TimeSpan.FromMinutes(5), worktree: plane);
        Ledgered("99990000", "se1-aaa123-leg", SessionEndReasons.Landed);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["rm 99990000"]);
    }

    [Fact]
    public void Rm_is_given_the_job_and_nothing_else()
    {
        ClaudeCliJobs.RemoveArguments("abc12345").ShouldBe(["rm", "abc12345"]);
        ClaudeCliJobs.StopArguments("abc12345").ShouldBe(["stop", "abc12345"]);
        _jobs.Calls.ShouldNotContain(c => c.Contains("--"));
    }

    [Fact]
    public async Task One_failing_call_does_not_stop_the_sweep()
    {
        Job("99990000", "done", "se1-aaa123-one", TimeSpan.FromMinutes(5));
        Job("99991111", "done", "se1-aaa123-two", TimeSpan.FromMinutes(5));
        Job("99992222", "done", "se1-aaa123-three", TimeSpan.FromMinutes(5));
        Ledgered("99990000", "se1-aaa123-one", SessionEndReasons.Finished);
        Ledgered("99991111", "se1-aaa123-two", SessionEndReasons.Finished);
        Ledgered("99992222", "se1-aaa123-three", SessionEndReasons.Finished);
        Process("99990000", "se1-aaa123-one");
        _jobs.Failing.Add("stop 99990000");
        _jobs.Failing.Add("rm 99991111");

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldContain("rm 99992222");
        _jobs.Calls.ShouldNotContain("rm 99990000");
        result.Failed.ShouldBe(2);
        result.Removed.ShouldBe(1);
        _log.ToString().ShouldContain("failed");
    }

    [Fact]
    public async Task A_listing_that_fails_sweeps_nothing()
    {
        Job("aaaa0000", "blocked", "se1-aaa123-leg", Old);
        _agents.Failure = new InvalidOperationException("claude agents exited 1");

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_service_sweeps_once_the_tracker_has_listed_and_not_before()
    {
        Job("bbbb0000", "blocked", "se1-aaa123-leg", Old);
        var ready = new TaskCompletionSource();
        var sweep = new ClaudeJobSweep(_state, _ledger, _jobs, _agents, "se1", _time) { Ready = () => ready.Task, Error = _log };

        await sweep.StartAsync(Ct);
        // The service waits on the tracker's listing: nothing is called before it, and no wall clock is read to show it.
        _jobs.Calls.ShouldBeEmpty();

        ready.SetResult();
        await _jobs.Called.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await sweep.StopAsync(Ct);

        _jobs.Calls.ShouldBe(["rm bbbb0000"]);
    }

    // A plane that is gone from disk: nothing is made there.
    private string GonePlane => Path.Combine(_root, "gone-plane");

    // A planner's job in the given plane, ledgered as ended or (with no reason) left to the blocked rule.
    private void Planner(string id, string state, string plane, string? endReason = SessionEndReasons.Finished)
    {
        var name = "se1-aaa123-plan";
        Job(id, state, name, Old, worktree: plane);
        Ledgered(id, name, endReason);
    }

    private string StateOf(string id) => _jobs.Folders().Single(f => f.Id == id).State;

    private int LinesWith(string text) => _log.ToString().Split('\n').Count(l => l.Contains(text, StringComparison.Ordinal));

    [Fact]
    public async Task Two_blocked_jobs_sharing_a_gone_plane_are_both_stopped_then_removed()
    {
        Planner("a1000001", "blocked", GonePlane);
        // The same folder, spelled another way.
        Planner("a1000002", "blocked", GonePlane + Path.DirectorySeparatorChar);

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["stop a1000001", "stop a1000002", "rm a1000001", "rm a1000002"], ignoreOrder: true);
        _jobs.Calls.Take(2).ShouldAllBe(c => c.StartsWith("stop "));
        result.Removed.ShouldBe(2);
        result.Stopped.ShouldBe(2);
        result.Failed.ShouldBe(0);
        _jobs.Folders().ShouldBeEmpty();
    }

    /// <summary>pil1732 on SE1 (pilot #2116): a stopped job was refused for the two blocked ones beside it.</summary>
    [Fact]
    public async Task A_stopped_job_sharing_with_two_blocked_ones_goes_with_them()
    {
        Planner("a2000001", "stopped", GonePlane);
        Planner("a2000002", "blocked", GonePlane);
        Planner("a2000003", "blocked", GonePlane);

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldNotContain("stop a2000001");
        result.Removed.ShouldBe(3);
        result.Failed.ShouldBe(0);
    }

    [Fact]
    public async Task A_live_job_the_watchtowers_and_a_persons_own_in_a_shared_plane_are_never_touched()
    {
        Planner("a3000001", "blocked", GonePlane);
        Job("a3000002", "blocked", "se1-bbb456-leg", Old, worktree: GonePlane);
        Row("a3000002", "se1-bbb456-leg", SessionState.Working);
        Job("a3000003", "blocked", "se1-watchtower", Old, worktree: GonePlane);
        Row("a3000003", "se1-watchtower", SessionState.Ended);
        _watchtower = _state.Sessions().Single(s => s.Id == "a3000003");
        Job("a3000004", "blocked", "a person's own session", Old, worktree: GonePlane);

        await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["stop a3000001", "rm a3000001"]);
        _jobs.Folders().Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_shared_plane_still_on_disk_keeps_its_jobs_with_no_stop()
    {
        var plane = Path.Combine(_root, "plane");
        Directory.CreateDirectory(plane);
        File.WriteAllText(Path.Combine(plane, ".git"), "gitdir: elsewhere");
        Planner("a4000001", "blocked", plane);
        Planner("a4000002", "blocked", plane);

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBeEmpty();
        result.Kept.ShouldBe(2);
    }

    [Fact]
    public async Task With_the_service_down_only_an_unclaimed_ended_job_goes_and_the_next_pass_takes_the_rest()
    {
        Planner("a5000001", "stopped", GonePlane);
        Planner("a5000002", "blocked", GonePlane);
        Planner("a5000003", "blocked", GonePlane);
        Planner("a5000004", "blocked", Path.Combine(_root, "alone"));
        Planner("a5000005", "done", Path.Combine(_root, "other"));
        _jobs.ServiceDown = true;
        var sweep = Sweep();

        var down = await sweep.SweepAsync(Ct);

        _jobs.Calls.Count(c => c.StartsWith("stop ")).ShouldBe(1);
        _jobs.Calls.Where(c => c.StartsWith("rm ")).ShouldBe(["rm a5000005"]);
        down.Removed.ShouldBe(1);
        down.Left.ShouldBe(4);
        down.Failed.ShouldBe(0);
        LinesWith("background service is down").ShouldBe(1);
        LinesWith("4 job(s) left for a later pass").ShouldBe(1);
        LinesWith("a500000").ShouldBe(1);

        _jobs.ServiceDown = false;
        var up = await sweep.SweepAsync(Ct);

        up.Removed.ShouldBe(4);
        up.Left.ShouldBe(0);
        _jobs.Folders().ShouldBeEmpty();
    }

    [Fact]
    public async Task With_the_service_first_found_down_by_an_rm_no_later_call_needs_it()
    {
        Planner("a6000001", "blocked", Path.Combine(_root, "one"));
        Planner("a6000002", "blocked", Path.Combine(_root, "two"));
        _jobs.ServiceDown = true;

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.Count.ShouldBe(1);
        result.Left.ShouldBe(2);
        result.Failed.ShouldBe(0);
    }

    [Fact]
    public async Task With_the_service_down_no_rm_is_made_for_a_job_that_one_outside_the_sweep_claims()
    {
        // A stop finds the service down, and every stop comes before any rm.
        Planner("a9000001", "blocked", Path.Combine(_root, "alone"));
        Process("a9000001", "se1-aaa123-plan");
        Planner("a9000002", "done", GonePlane);
        Job("a9000003", "blocked", "a person's own session", Old, worktree: GonePlane);
        _jobs.ServiceDown = true;

        var result = await Sweep().SweepAsync(Ct);

        _jobs.Calls.ShouldBe(["stop a9000001"]);
        result.Left.ShouldBe(2);
        result.Failed.ShouldBe(0);
    }

    [Fact]
    public async Task With_the_service_down_but_not_yet_found_so_a_claimed_ended_job_is_refused_for_the_claim()
    {
        Planner("a9100001", "done", GonePlane);
        Job("a9100002", "blocked", "a person's own session", Old, worktree: GonePlane);
        _jobs.ServiceDown = true;

        var result = await Sweep().SweepAsync(Ct);

        result.Failed.ShouldBe(1);
        result.Left.ShouldBe(0);
        LinesWith("claims this worktree").ShouldBe(1);
    }

    [Fact]
    public async Task The_same_refusal_is_logged_once_and_a_changed_one_again()
    {
        // Blocked and alone in its plane: its rm is the one the service being down fails.
        Planner("a7000001", "blocked", GonePlane);
        _jobs.Refusals["rm a7000001"] = "first answer";
        var sweep = Sweep();

        for (var pass = 0; pass < 3; pass++)
        {
            (await sweep.SweepAsync(Ct)).Failed.ShouldBe(1);
        }
        _jobs.ServiceDown = true;
        _jobs.Refusals.Clear();
        (await sweep.SweepAsync(Ct)).Left.ShouldBe(1);
        _jobs.ServiceDown = false;
        _jobs.Refusals["rm a7000001"] = "first answer";
        await sweep.SweepAsync(Ct);

        LinesWith("first answer").ShouldBe(1);

        _jobs.Refusals["rm a7000001"] = "second answer";
        await sweep.SweepAsync(Ct);

        LinesWith("second answer").ShouldBe(1);
    }

    /// <summary>A job swept only for being blocked reads as stopped once the sweep stopped it: it is still taken once claude allows it.</summary>
    [Fact]
    public async Task A_job_the_sweep_stopped_and_could_not_remove_is_taken_by_a_later_pass()
    {
        Planner("a8000001", "blocked", GonePlane, endReason: null);
        Job("a8000002", "blocked", "a person's own session", Old, worktree: GonePlane);
        var sweep = Sweep();

        await sweep.SweepAsync(Ct);
        await sweep.SweepAsync(Ct);

        StateOf("a8000001").ShouldBe("stopped");
        LinesWith("claims this worktree").ShouldBe(1);

        Directory.Delete(Path.Combine(Jobs, "a8000002"), recursive: true);
        (await sweep.SweepAsync(Ct)).Removed.ShouldBe(1);
    }

    [Theory]
    [InlineData("couldn't stop 1688841b \u2014 the background service may be restarting. Try again in a moment.", true)]
    [InlineData("couldn't remove 1688841b \u2014 the background service may be restarting. Try again in a moment.", true)]
    [InlineData("kept 1688841b \u2014 its worktree is still at /r/plane. Another running background session (80ca266d) claims this worktree", false)]
    public void A_service_that_is_down_is_told_from_a_refusal(string answer, bool down) => ClaudeCliJobs.IsServiceDown(answer).ShouldBe(down);

    // Reads the temp folder as the real implementation does, and answers as the measured claude does (pilot #2116): stop writes the state
    // stopped; rm is refused while another job that is not ended records the same worktree, and else takes the folder; with the service
    // down, stop and the rm of a job that is not ended change nothing and say so, and the rm of an ended one works or is refused as above.
    private sealed class FakeJobs(string jobsFolder) : IClaudeJobs
    {
        private readonly ClaudeCliJobs folders = new(jobsFolder);
        private readonly List<string> _calls = [];

        public HashSet<string> Failing { get; } = [];

        /// <summary>Calls claude refuses, with what it answers.</summary>
        public Dictionary<string, string> Refusals { get; } = [];

        public bool ServiceDown { get; set; }

        /// <summary>Completes on the first call made.</summary>
        public TaskCompletionSource Called { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public List<string> Calls
        {
            get
            {
                lock (_calls)
                {
                    return [.. _calls];
                }
            }
        }

        public IReadOnlyList<ClaudeJobFolder> Folders() => folders.Folders();

        public Task<ClaudeJobCall> StopAsync(string job, CancellationToken cancellationToken)
        {
            var call = $"stop {job}";
            return Record(call, Refused(call) ?? (ServiceDown ? Down(call) : Stop(job)));
        }

        public Task<ClaudeJobCall> RemoveAsync(string job, CancellationToken cancellationToken) => Record($"rm {job}", Refused($"rm {job}") ?? Remove(job));

        private ClaudeJobCall? Refused(string call) =>
            Refusals.TryGetValue(call, out var answer) ? new ClaudeJobCall(false, answer)
            : Failing.Contains(call) ? new ClaudeJobCall(false, "exit 1") : null;

        private static ClaudeJobCall Down(string call) => new(false, $"{call}: the background service may be restarting", ServiceDown: true);

        private ClaudeJobCall Stop(string job)
        {
            var file = Path.Combine(jobsFolder, job, "state.json");
            if (File.Exists(file))
            {
                var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))?.AsObject() ?? throw new InvalidOperationException("no state");
                state["state"] = "stopped";
                File.WriteAllText(file, state.ToJsonString());
            }
            return new ClaudeJobCall(true, "");
        }

        private ClaudeJobCall Remove(string job)
        {
            var all = folders.Folders();
            var mine = all.SingleOrDefault(f => f.Id == job);
            var claimant = all.FirstOrDefault(f => f.Id != job && !f.Ended && Plane(f) is { } p && mine is not null && p == Plane(mine))?.Id;
            if (ServiceDown && (mine is null || !mine.Ended))
            {
                return Down($"rm {job}");
            }
            if (claimant is not null)
            {
                return new ClaudeJobCall(false, $"kept {job}: another running background session ({claimant}) claims this worktree");
            }
            if (mine is not null)
            {
                Directory.Delete(Path.Combine(jobsFolder, job), recursive: true);
            }
            return new ClaudeJobCall(true, "");
        }

        private static string? Plane(ClaudeJobFolder job) => job.WorktreePath is { } path ? Path.TrimEndingDirectorySeparator(path) : null;

        private Task<ClaudeJobCall> Record(string call, ClaudeJobCall answer)
        {
            lock (_calls)
            {
                _calls.Add(call);
            }
            Called.TrySetResult();
            return Task.FromResult(answer);
        }
    }
}
