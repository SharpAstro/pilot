using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Sessions;

/// <summary>
/// #1206 (DE1 PIL1191): a say resumed a worker whose process still ran, and the copy came up beside it on another effort and renamed itself.
/// A resume now confirms the old process is gone first, and a copy on recorded options keeps the recorded name.
/// </summary>
public sealed class LiveWorkerResumeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static long Recent => DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeMilliseconds();

    private static readonly WorkerStart Start = new WorkerStart("se1-pil1191-leg", "/r/pilot", "pil1191", "b", "sonnet", "medium");

    private readonly TempProfile _profile = new TempProfile();
    private readonly FakeClaudeAgents _agents = new FakeClaudeAgents();
    private readonly NodeState _state = new NodeState(new InMemoryJournal(), TimeProvider.System);
    private readonly StartOptionsBook _book = new StartOptionsBook();
    private readonly SessionTracker _tracker;
    private readonly FakeSessionDelivery _delivery;

    public LiveWorkerResumeTests()
    {
        _tracker = new SessionTracker(_state, _agents, _profile.Options(), () => false, TimeProvider.System, NullLogger<SessionTracker>.Instance)
        {
            Starts = _book,
        };
        _delivery = new FakeSessionDelivery(_agents);
        _book.Record(new SessionStartOptions(Start.Name, AgentRows.SessionB[..8], [.. ClaudeWorkerLauncher.SessionArguments(Start)]));
    }

    public void Dispose() => _profile.Dispose();

    private string Cwd => _profile.Folder.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>An idle worker the transcript says runs on opus at xhigh (the start says sonnet, medium) with process <paramref name="pid"/>,
    /// listed under <paramref name="listedName"/>: the start's name unless a test gives the title Claude Code retitled it to.</summary>
    private async Task<SessionRow> IdleMismatchedAsync(int pid, string? listedName = null)
    {
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m1", input: 10, output: 100, model: "claude-opus-5-5", effort: "xhigh"));
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, listedName ?? Start.Name, "working", pid: pid, status: "idle", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        return _state.Sessions().Single();
    }

    private SessionMessenger Messenger(Func<int, TimeSpan, CancellationToken, Task<bool>> waitGone, StringWriter? log = null) =>
        new SessionMessenger(_state, _tracker, _delivery, log ?? TextWriter.Synchronized(new StringWriter()), _book) { WaitGone = waitGone, GoneWait = TimeSpan.FromMilliseconds(300) };

    private static CommandRequest Say(SessionRow row) =>
        new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(row.Id), Args = ["go on"], Who = "tests" };

    /// <summary>
    /// #1555 (DE1 PIL1521, 2026-12-01 12:39): the row read Idle while Claude Code's own job record said the worker was in a turn (tempo
    /// active). The resume stopped it mid-turn and Claude Code woke a copy on the person's defaults. Such a session is neither stopped nor
    /// resumed: the words go to the running job. A job record that says idle resumes as before.
    /// </summary>
    private async Task<(SessionRow Row, string Job)> IdleRowWithJobAsync(string jobJson)
    {
        _profile.Append(_profile.TranscriptPath(AgentRows.SessionB), Lines.Assistant("m1", input: 10, output: 100, model: "claude-sonnet-5-5", effort: "medium"));
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", pid: 4242, status: "idle", cwd: Cwd, startedAt: Recent));
        await _tracker.PollAsync(Ct);
        var row = _state.Sessions().Single();
        row.State.ShouldBe(SessionState.Idle);
        var job = Directory.CreateDirectory(Path.Combine(_profile.Profile.Root, "jobs", AgentRows.SessionB[..8])).FullName;
        File.WriteAllText(Path.Combine(job, "state.json"), jobJson);
        return (row, job);
    }

    [Fact]
    public async Task ACompactionOfAWorkerClaudeCodeShowsInATurnIsRefusedWithNoStopNoResumeAndNoRelay()
    {
        var (row, _) = await IdleRowWithJobAsync("""{"state":"working","tempo":"active"}""");
        var messenger = Messenger((_, _, _) => Task.FromResult(true));

        var result = await messenger.CompactAsync(new CommandRequest { Verb = Verbs.Compact, Target = Verbs.SessionTarget(row.Id), Args = ["focus"], Who = "tests" }, Ct);

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("a compaction is only ever its next turn");
        _delivery.Calls.ShouldNotContain(c => c.StartsWith("stop ", StringComparison.Ordinal));
        _delivery.Resumes.ShouldBeEmpty();
        _delivery.Relays.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASayToAWorkerWhoseJobRecordSaysIdleIsStoppedAndResumedAsBefore()
    {
        var (row, _) = await IdleRowWithJobAsync("""{"state":"working","tempo":"idle"}""");
        var messenger = Messenger((_, _, _) => Task.FromResult(true));

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        _delivery.Calls.ShouldContain(c => c.StartsWith("stop ", StringComparison.Ordinal));
        _delivery.Resumes.ShouldHaveSingleItem();
        _delivery.Relays.ShouldBeEmpty();
    }

    // A worker that reported blocked reads as waiting before its turn has ended (#2243).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASayToAWorkerClaudeCodeShowsInATurnIsRelayedWithNoStopAndNoResume(bool reportedBlocked)
    {
        var (row, _) = await IdleRowWithJobAsync("""{"state":"working","tempo":"active"}""");
        if (reportedBlocked)
        {
            row = row with { State = SessionState.Waiting, Reported = ReportBook.Blocked };
            _state.PutSession(row);
        }
        var seen = new List<int>();
        var messenger = Messenger((pid, _, _) => { seen.Add(pid); return Task.FromResult(true); });

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        seen.ShouldBeEmpty("nothing was stopped, so nothing was waited for");
        _delivery.Calls.ShouldNotContain(c => c.StartsWith("stop ", StringComparison.Ordinal));
        _delivery.Resumes.ShouldBeEmpty();
        _delivery.Relays.ShouldHaveSingleItem().DirectOnly.ShouldBeTrue();
        _profile.Profile.JobTempo(AgentRows.SessionB).ShouldBe(ClaudeProfile.ActiveTempo);
    }

    [Fact]
    public async Task ASayToAnIdleWorkerWhoseStopDidNotTakeIsRelayedAndNeverResumed()
    {
        var row = await IdleMismatchedAsync(4242);
        var seen = new List<int>();
        var messenger = Messenger((pid, _, _) => { seen.Add(pid); return Task.FromResult(false); });

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        seen.ShouldBe([4242]);
        _delivery.Resumes.ShouldBeEmpty();
        _delivery.Calls.ShouldNotContain(c => c.StartsWith("resume ", StringComparison.Ordinal));
        _delivery.Relays.ShouldHaveSingleItem().DirectOnly.ShouldBeTrue();
    }

    [Fact]
    public async Task AMismatchedWorkersCopyKeepsTheRecordedNameAndStartsOnlyAfterTheOldPidIsGone()
    {
        var row = await IdleMismatchedAsync(4242);
        IReadOnlyList<string>? callsWhenChecked = null;
        var log = new StringWriter();
        var messenger = Messenger((_, _, _) => { callsWhenChecked = _delivery.Calls; return Task.FromResult(true); }, log);

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        callsWhenChecked.ShouldNotBeNull().ShouldBe([$"stop {AgentRows.SessionB}"]);
        var request = _delivery.Resumes.ShouldHaveSingleItem();
        request.Name.ShouldBe(Start.Name);
        var args = ClaudeCliDelivery.ResumeArguments(request);
        args.ShouldBe(["--bg", "--resume", AgentRows.SessionB, .. ClaudeWorkerLauncher.SessionArguments(Start)]);
        args.Count(a => a is "-n" or "--name").ShouldBe(1);
        log.ToString().ShouldContain(Start.Name);
    }

    [Fact]
    public async Task ARetitledWorkersCopyIsResumedUnderTheRecordedNameNotTheListedOne()
    {
        // Claude Code retitles a session after its work: the listing then shows the title, and the copy must not take it.
        var row = await IdleMismatchedAsync(4242, listedName: "Stop the stray worker of a redone leg");
        var messenger = Messenger((_, _, _) => Task.FromResult(true));

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        var request = _delivery.Resumes.ShouldHaveSingleItem();
        request.Name.ShouldBe(Start.Name);
        ClaudeCliDelivery.ResumeArguments(request).ShouldNotContain("Stop the stray worker of a redone leg");
    }

    [Fact]
    public async Task TheGoneCheckWaitsOnThePidAListingJustBeforeTheStopGivesNotTheLastPolls()
    {
        // The last poll gave 4242, which may since belong to something else; a listing just before the stop gives 6161, and after it none.
        var row = await IdleMismatchedAsync(4242);
        _agents.Json = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", pid: 6161, status: "idle", cwd: Cwd, startedAt: Recent));
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", cwd: Cwd, startedAt: Recent));
        var seen = new List<int>();
        var messenger = Messenger((pid, _, _) => { seen.Add(pid); return Task.FromResult(true); });

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        seen.ShouldBe([6161]);
        _delivery.Resumes.ShouldHaveSingleItem().SessionId.ShouldBe(AgentRows.SessionB);
        _delivery.Relays.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheGoneCheckWaitsOnTheProcessTheSessionHasAfterTheStop()
    {
        var row = await IdleMismatchedAsync(4242);
        _delivery.ListingAfterStop = AgentRows.List(AgentRows.Background(AgentRows.SessionB, Start.Name, "working", pid: 5151, status: "idle", cwd: Cwd, startedAt: Recent));
        var seen = new List<int>();
        var messenger = Messenger((pid, _, _) => { seen.Add(pid); return Task.FromResult(false); });

        var result = await messenger.SayAsync(Say(row), Ct);

        result.Ok.ShouldBeTrue(result.Error);
        seen.ShouldBe([5151]);
        _delivery.Resumes.ShouldBeEmpty();
    }

    [Fact]
    public void ACopyOnOptionsThatLostTheNameStillCarriesTheRecordedOne()
    {
        var request = new ResumeRequest(AgentRows.SessionB, Start.Name, "/w", "text", StartOptions: ["--model", "sonnet"]);

        ClaudeCliDelivery.ResumeArguments(request).ShouldBe(["--bg", "--resume", AgentRows.SessionB, "--model", "sonnet", "--name", Start.Name]);
    }

    // Slow: the issue asks to test with a real second process. A real sleeping child stands in for the live worker's pid (it never spins,
    // and it is ended in the finally); the real exit-wait is what refuses the resume.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASayUnderAnEffortMismatchLeavesOneLiveSessionWhenARealProcessStillRuns()
    {
        var shell = OperatingSystem.IsWindows() ? "pwsh" : "sleep";
        var args = OperatingSystem.IsWindows() ? new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 120" } : ["120"];
        using var child = Process.Start(new ProcessStartInfo(shell, args) { UseShellExecute = false, CreateNoWindow = true }).ShouldNotBeNull();
        try
        {
            var row = await IdleMismatchedAsync(child.Id);
            var messenger = new SessionMessenger(_state, _tracker, _delivery, TextWriter.Synchronized(new StringWriter()), _book)
            {
                WaitGone = SessionMessenger.WaitProcessGoneAsync,
                GoneWait = TimeSpan.FromMilliseconds(500),
            };

            var result = await messenger.SayAsync(Say(row), Ct);

            result.Ok.ShouldBeTrue(result.Error);
            _delivery.Resumes.ShouldBeEmpty();
        }
        finally
        {
            child.Kill(entireProcessTree: true);
            await ExitWait.ForAsync(child, "the live worker stand-in", CancellationToken.None);
        }
    }
}
