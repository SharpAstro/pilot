using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A Stop in a flight's plane with files not committed is sent back to commit, revert or delete them, once per turn; a second stop is let
/// through and rings. Every other stop goes through in silence. Over a repo of the test's own, on the in-memory git model.
/// </summary>
public sealed class StopGateTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2g-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly SeededRepos _repos;
    private readonly StopGate _gate;
    private readonly Pilot.Node.Sessions.ClaudeProfile _profile;
    private readonly Clock _clock = new(new DateTimeOffset(2026, 12, 5, 10, 0, 0, TimeSpan.Zero));

    public StopGateTests()
    {
        _repos = new SeededRepos(_root);
        _repos.Seed("tianwen", "https://github.com/SharpAstro/tianwen.git", withOrigin: true);
        _repos.Run(Repo, "worktree", "add", "-q", "-b", "flight/tia7", Plane);
        // Claude Code's own worktree for a background session, beside the plane: no flight of the node's.
        _repos.Run(Repo, "worktree", "add", "-q", "-b", "worktree-other", Theirs);
        _profile = new Pilot.Node.Sessions.ClaudeProfile(Path.Combine(_root, "claude"));
        _gate = new StopGate(_state, _repos.Planes(), _clock, new Pilot.Node.Sessions.BackgroundTaskBook(_profile, _clock));
        Fly(Flight());
    }

    private string Repo => Path.Combine(_root, "tianwen");

    private string Plane => Path.Combine(Repo, ".claude", "worktrees", "TIA7");

    private string Theirs => Path.Combine(Repo, ".claude", "worktrees", "other");

    public void Dispose() => _repos.Dispose();

    private FlightRow Flight() => new()
    {
        Code = "TIA7",
        Repo = "tianwen",
        RepoPath = Repo,
        Issue = 7,
        Branch = "flight/tia7",
        Worktree = Plane,
        Base = "origin/main",
        State = FlightState.Flying,
        CreatedAt = DateTimeOffset.UnixEpoch,
    };

    private void Fly(FlightRow flight, NodeState? state = null)
    {
        state ??= _state;
        state.PutFlight(flight);
        state.PutLeg(new LegRow { Flight = flight.Code, Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying });
    }

    private static string StopJson(string cwd, bool active = false, string name = "Stop", string extra = "") =>
        $$"""{"session_id":"{{AgentRows.SessionA}}","hook_event_name":"{{name}}","cwd":{{JsonSerializer.Serialize(cwd)}},"stop_hook_active":{{(active ? "true" : "false")}}{{extra}}}""";

    private Task<string?> Decide(string cwd, bool active = false, string name = "Stop", string extra = "") =>
        _gate.DecideAsync(JsonDocument.Parse(StopJson(cwd, active, name, extra)).RootElement, Ct);

    private CardRow[] Rings() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == StopGate.Kind)];

    [Fact]
    public async Task AStopInADirtyPlaneIsBlockedWithAReasonNamingTheFile()
    {
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        var decision = JsonDocument.Parse((await Decide(Plane)).ShouldNotBeNull()).RootElement;

        decision.GetProperty("decision").GetString().ShouldBe("block");
        var reason = decision.GetProperty("reason").GetString().ShouldNotBeNull();
        reason.ShouldContain("1 file not committed");
        reason.ShouldContain("stray.txt");
        reason.ShouldContain("Commit real work");
        reason.ShouldContain("git restore --staged --worktree <file>");
        reason.ShouldContain("untracked scratch file");
        // The word is delete, never drop; a file that is not work but must stay goes in .gitignore.
        reason.ShouldNotContain("drop", Case.Insensitive);
        reason.ShouldContain(".gitignore");
        // Told, not rung: the session is still at it.
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFolderInsideThePlaneCountsAsThePlane()
    {
        Directory.CreateDirectory(Path.Combine(Plane, "src"));
        File.WriteAllText(Path.Combine(Plane, "src", "stray.cs"), "//\n");

        // git names a folder it does not track, not the files in it, as finish-leg does.
        (await Decide(Path.Combine(Plane, "src"))).ShouldNotBeNull().ShouldContain("?? src/");
    }

    [Fact]
    public async Task ASecondStopOnTheSameFilesIsLetThroughAndRings()
    {
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");
        (await Decide(Plane)).ShouldNotBeNull();

        (await Decide(Plane, active: true)).ShouldBeNull();

        var ring = Rings().ShouldHaveSingleItem();
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Subject.ShouldBe(Verbs.LegTarget("TIA7", "parser"));
        ring.Title.ShouldContain("stray.txt");
        ring.Detail.ShouldNotBeNull().ShouldStartWith("it was told once to commit, revert or delete them");
        var again = ring.Choices[0];
        again.Verb.ShouldBe(Verbs.Say);
        again.Target.ShouldBe(Verbs.SessionTarget(AgentRows.SessionA));
        // The first choice is to commit; the word is delete, never drop.
        again.Label.ShouldBe("Tell it to commit");
        again.Args.ShouldHaveSingleItem().ShouldNotContain("drop", Case.Insensitive);
        // The summary names the file, says it was told once and stopped again, and does not repeat the button.
        var summary = ring.Summary.ShouldNotBeNull();
        summary.ShouldContain("stray.txt");
        summary.ShouldContain("told once");
        summary.ShouldContain("stopped again");
        summary.ShouldNotContain("drop", Case.Insensitive);
        summary.ShouldNotContain(again.Label);
        CardSummaries.Usable(summary).ShouldBeTrue();
        summary.Length.ShouldBeLessThanOrEqualTo(240);

        // Committed at last: the next stop goes through and the ring closes.
        _repos.Run(Plane, "add", ".");
        _repos.Run(Plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "stray");
        (await Decide(Plane)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnUntrackedScratchTestIsNamedAndTheRingOffersDelete()
    {
        Directory.CreateDirectory(Path.Combine(Plane, "src", "X.Tests"));
        File.WriteAllText(Path.Combine(Plane, "src", "X.Tests", "ScratchLookTests.cs"), "//\n");

        var reason = JsonDocument.Parse((await Decide(Plane)).ShouldNotBeNull()).RootElement.GetProperty("reason").GetString().ShouldNotBeNull();
        reason.ShouldContain("commit");
        reason.ShouldContain("delete");
        reason.ShouldContain("ScratchLookTests.cs looks like scratch");

        (await Decide(Plane, active: true)).ShouldBeNull();
        var choices = Rings().ShouldHaveSingleItem().Choices;
        choices.Select(c => c.Label).ShouldBe(["Tell it to commit", "Tell it to delete them"]);
        var del = choices[1];
        del.Verb.ShouldBe(Verbs.Say);
        del.Target.ShouldBe(Verbs.SessionTarget(AgentRows.SessionA));
        var text = del.Args.ShouldHaveSingleItem();
        // The path from the plane's root, so the session deletes exactly that file.
        text.ShouldContain("src/X.Tests/ScratchLookTests.cs");
        text.ShouldContain("Delete");
        text.ShouldContain("git status is clean");
        text.ShouldContain("report");
    }

    [Theory]
    [InlineData("ScratchLookTests.cs", true)]
    [InlineData("mySCRATCH.cs", true)]
    [InlineData("ZzProbe.cs", true)]
    [InlineData("zzprobe.cs", true)]
    [InlineData("TmpCapture.png", true)]
    [InlineData("tmp.txt", true)]
    [InlineData("ParserTests.cs", false)]
    [InlineData("AtmpTests.cs", false)]
    [InlineData("Fizz.cs", false)]
    public void IsLikelyScratchNamesEachPrefixAndTheWordInAnyCase(string name, bool scratch) =>
        StopGate.IsLikelyScratch(name).ShouldBe(scratch);

    [Fact]
    public async Task AZzOrTmpFileIsNamedAsLikelyScratchToo()
    {
        File.WriteAllText(Path.Combine(Plane, "ZzLook.cs"), "//\n");
        File.WriteAllText(Path.Combine(Plane, "tmpshot.png"), "x\n");
        File.WriteAllText(Path.Combine(Plane, "real.cs"), "//\n");

        var reason = JsonDocument.Parse((await Decide(Plane)).ShouldNotBeNull()).RootElement.GetProperty("reason").GetString().ShouldNotBeNull();
        reason.ShouldMatch(@"(ZzLook\.cs, tmpshot\.png|tmpshot\.png, ZzLook\.cs) looks like scratch\.");
        reason.ShouldNotContain("real.cs looks");
    }

    [Fact]
    public async Task AModifiedTrackedFileRingsWithOnlyCommit()
    {
        File.WriteAllText(Path.Combine(Plane, "README.md"), "changed\n");
        File.WriteAllText(Path.Combine(Plane, "ScratchNew.cs"), "//\n");
        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();

        Rings().ShouldHaveSingleItem().Choices.ShouldHaveSingleItem().Label.ShouldBe("Tell it to commit");
    }

    [Fact]
    public async Task ATrackedFileModifiedAloneIsToldToRestoreAndTheRingOffersRevert()
    {
        File.WriteAllText(Path.Combine(Plane, "README.md"), "changed\n");

        var reason = JsonDocument.Parse((await Decide(Plane)).ShouldNotBeNull()).RootElement.GetProperty("reason").GetString().ShouldNotBeNull();
        reason.ShouldContain("git restore");
        reason.ShouldContain("revert");

        (await Decide(Plane, active: true)).ShouldBeNull();
        var choices = Rings().ShouldHaveSingleItem().Choices;
        choices.Select(c => c.Label).ShouldBe(["Tell it to commit", "Tell it to revert them"]);
        choices[0].Consequence.ShouldNotBeNull().ShouldContain("commit what it left");
        choices[1].Consequence.ShouldBe(ChoiceConsequences.RevertLine);
        var text = choices[1].Args.ShouldHaveSingleItem();
        choices[1].Verb.ShouldBe(Verbs.Say);
        choices[1].Target.ShouldBe(Verbs.SessionTarget(AgentRows.SessionA));
        text.ShouldContain("git restore --staged --worktree README.md");
        text.ShouldContain("git status is clean");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStagedTrackedEditRingsWithRevertNamingTheFile(bool editedAgain)
    {
        File.WriteAllText(Path.Combine(Plane, "README.md"), "changed" + Environment.NewLine);
        _repos.Run(Plane, "add", "README.md");
        if (editedAgain) File.WriteAllText(Path.Combine(Plane, "README.md"), "changed again" + Environment.NewLine);

        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        var choices = Rings().ShouldHaveSingleItem().Choices;
        choices.Select(c => c.Label).ShouldBe(["Tell it to commit", "Tell it to revert them"]);
        choices[1].Args.ShouldHaveSingleItem().ShouldContain("git restore --staged --worktree README.md");
    }

    [Fact]
    public async Task TheRevertInstructionJoinsSeveralFilesWithSpacesNotCommas()
    {
        File.WriteAllText(Path.Combine(Plane, "README.md"), "changed" + Environment.NewLine);
        const string second = "notes.txt";
        File.WriteAllText(Path.Combine(Plane, second), "one" + Environment.NewLine);
        _repos.Run(Plane, "add", second);
        _repos.Run(Plane, "commit", "-q", "-m", "add notes");
        File.WriteAllText(Path.Combine(Plane, second), "two" + Environment.NewLine);

        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        var text = Rings().ShouldHaveSingleItem().Choices[1].Args.ShouldHaveSingleItem();
        text.ShouldContain($"git restore --staged --worktree README.md {second}");
        text.ShouldNotContain("README.md,");
    }

    [Fact]
    public async Task TheRevertInstructionQuotesAFileNameHoldingASpace()
    {
        const string spaced = "my notes.txt";
        File.WriteAllText(Path.Combine(Plane, spaced), "one" + Environment.NewLine);
        _repos.Run(Plane, "add", spaced);
        _repos.Run(Plane, "commit", "-q", "-m", "add spaced");
        File.WriteAllText(Path.Combine(Plane, spaced), "two" + Environment.NewLine);

        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        var text = Rings().ShouldHaveSingleItem().Choices[1].Args.ShouldHaveSingleItem();
        text.ShouldContain($"git restore --staged --worktree \"{spaced}\"");
    }

    [Fact]
    public async Task ACleanPlaneLetsTheStopThrough()
    {
        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionOutsideAPlaneIsNeverBlocked()
    {
        File.WriteAllText(Path.Combine(Repo, "stray.txt"), "main checkout\n");
        File.WriteAllText(Path.Combine(Theirs, "stray.txt"), "a worktree the node did not make\n");
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Repo)).ShouldBeNull();
        (await Decide(Theirs)).ShouldBeNull();
        (await Decide(_root)).ShouldBeNull();
        // A folder whose name only starts like the plane's is not in it.
        (await Decide(Plane + "x")).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyAStopOfTheSessionsOwnInALiveFlightIsAnswered()
    {
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Plane, name: "UserPromptSubmit")).ShouldBeNull();
        (await Decide(Plane, name: "SubagentStop")).ShouldBeNull();
        (await Decide(Plane, extra: ""","agent_id":"a1" """)).ShouldBeNull();
        (await _gate.DecideAsync(JsonDocument.Parse("""{"hook_event_name":"Stop"}""").RootElement, Ct)).ShouldBeNull();
        (await _gate.DecideAsync(JsonDocument.Parse("[]").RootElement, Ct)).ShouldBeNull();

        _state.PutFlight(Flight() with { State = FlightState.Landed, LandedAt = DateTimeOffset.UnixEpoch });
        (await Decide(Plane)).ShouldBeNull();
    }

    private const string OtherJob = "b2c3d4e5";

    private static SessionRow Row(string sessionId, SessionState state) => new()
    {
        Id = sessionId[..8], SessionId = sessionId, Name = "se1-tia7-x", Kind = SessionKind.Background, Cwd = "x", Role = SessionRole.Worker,
        ContextTokens = 0, ContextWindow = 0, State = state, SpendWeighted = 0, StartedAt = DateTimeOffset.UnixEpoch, Flight = "TIA7",
    };

    private void FlyWithWorker(string? worker, SessionState? workerState)
    {
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying, WorkerJob = worker });
        if (workerState is { } s) _state.PutSession(Row(AgentRows.SessionB, s));
        // The stopping session (SessionA) belongs to an earlier, Done leg.
        _state.PutSession(Row(AgentRows.SessionA, SessionState.Idle));
    }

    [Fact]
    public async Task ADoneLegsWorkerStoppingWhileTheFlyingWorkerIsLiveIsLetThroughSilently()
    {
        FlyWithWorker(OtherJob, SessionState.Working);
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "the live leg's\n");

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(JobState.Queued)]
    [InlineData(JobState.Running)]
    public async Task ANonCurrentSessionIsLetThroughWhileAJobOfTheFlyingLegIsQueuedOrRunning(JobState job)
    {
        FlyWithWorker(OtherJob, SessionState.Ended);
        _state.PutJob(new JobRow { Id = "j1", Command = "dotnet test", Cwd = Plane, State = job, LogPath = "l", Timeout = TimeSpan.FromMinutes(1), StartedAt = DateTimeOffset.UnixEpoch, Flight = "TIA7", Leg = "parser" });
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheFlyingLegsOwnWorkerIsStillToldToCommitAndRingsOnItsSecondStop()
    {
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying, WorkerJob = AgentRows.SessionA[..8] });
        _state.PutSession(Row(AgentRows.SessionA, SessionState.Working));
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    private CardRow[] UnpushedRings() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == StopGate.UnpushedKind)];

    private void CommitFile(string name)
    {
        File.WriteAllText(Path.Combine(Plane, name), "work\n");
        _repos.Run(Plane, "add", ".");
        _repos.Run(Plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "add " + name);
    }

    private void PushPlane() => _repos.Run(Plane, "push", "-q", "-u", "origin", "flight/tia7");

    [Fact]
    public async Task AnUnpushedCommitOfAPushedBranchGetsAPushNudgeNamingTheWayUp()
    {
        PushPlane();
        CommitFile("a.txt");

        var reason = JsonDocument.Parse((await Decide(Plane)).ShouldNotBeNull()).RootElement.GetProperty("reason").GetString().ShouldNotBeNull();

        reason.ShouldContain("1 commit");
        reason.ShouldContain("origin/flight/tia7");
        reason.ShouldContain("add a.txt");
        reason.ShouldContain("pilot leg finish");
        reason.ShouldContain("never a bare git push");
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASecondStopWithAnUnpushedCommitIsLetThroughAndRings()
    {
        PushPlane();
        CommitFile("a.txt");
        (await Decide(Plane)).ShouldNotBeNull();

        (await Decide(Plane, active: true)).ShouldBeNull();

        var ring = UnpushedRings().ShouldHaveSingleItem();
        ring.Kind.ShouldBe(StopGate.UnpushedKind);
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Subject.ShouldBe(Verbs.LegTarget("TIA7", "parser"));
        var choice = ring.Choices.ShouldHaveSingleItem();
        choice.Label.ShouldBe("Tell it once more");
        choice.Verb.ShouldBe(Verbs.Say);
        choice.Target.ShouldBe(Verbs.SessionTarget(AgentRows.SessionA));
        CardSummaries.Usable(ring.Summary.ShouldNotBeNull()).ShouldBeTrue();
        Rings().ShouldBeEmpty();

        // Pushed at last: the next stop goes through and the ring closes.
        PushPlane();
        (await Decide(Plane)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task APlaneAtOriginsHeadGetsNothing()
    {
        CommitFile("a.txt");
        PushPlane();

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailedLegWithAnUnpushedCommitGetsNeitherTheNudgeNorTheRing()
    {
        // A failed leg cannot finish and the flight cannot open its PR: no push is the next step, so there is nothing to nudge toward.
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Failed });
        PushPlane();
        CommitFile("a.txt");

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ABranchNeverPushedGetsNothingForItsCommits()
    {
        CommitFile("a.txt");

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task UncommittedFilesStillWinOverUnpushedCommits()
    {
        PushPlane();
        CommitFile("a.txt");
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("not committed");
    }

    [Fact]
    public async Task ABystanderALiveJobAndALegWaitLetAnUnpushedCommitThrough()
    {
        PushPlane();
        CommitFile("a.txt");

        // A Done leg's worker while the flying leg has a live worker.
        FlyWithWorker(OtherJob, SessionState.Working);
        (await Decide(Plane)).ShouldBeNull();

        // The owner with a live job of the leg.
        FlyAsOwner(ticker: false, JobState.Running);
        (await Decide(Plane)).ShouldBeNull();

        // The owner on 'leg wait', with no job.
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying,
            WorkerJob = AgentRows.SessionA[..8], Wait = new LegWait { Path = Path.Combine(_root, "go"), Since = DateTimeOffset.UnixEpoch, Until = DateTimeOffset.UnixEpoch.AddHours(1) } });
        _state.PutJob(new JobRow { Id = "j1", Command = "dotnet test", Cwd = Plane, State = JobState.Succeeded, LogPath = "l", Timeout = TimeSpan.FromMinutes(1), StartedAt = DateTimeOffset.UnixEpoch, Flight = "TIA7", Leg = "parser" });
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    private void FlyAsOwner(bool ticker, JobState? job, string leg = "parser")
    {
        var me = AgentRows.SessionA[..8];
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Flying,
            WorkerJob = ticker ? null : me, TickerJob = ticker ? me : null });
        _state.PutSession(Row(AgentRows.SessionA, SessionState.Working));
        if (job is { } j)
        {
            _state.PutJob(new JobRow { Id = "j1", Command = "dotnet test", Cwd = Plane, State = j, LogPath = "l", Timeout = TimeSpan.FromMinutes(1), StartedAt = DateTimeOffset.UnixEpoch, Flight = "TIA7", Leg = leg });
        }
    }

    [Theory]
    [InlineData(JobState.Queued, false)]
    [InlineData(JobState.Running, false)]
    [InlineData(JobState.Queued, true)]
    [InlineData(JobState.Running, true)]
    public async Task TheFlyingLegsOwnWorkerOrTickerStoppingWithItsJobLiveIsLetThroughWithNoCard(JobState job, bool ticker)
    {
        FlyAsOwner(ticker, job);
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "a mutation test's edit\n");

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, "parser")]
    [InlineData(JobState.Succeeded, "parser")]
    [InlineData(JobState.Running, "other")]
    public async Task TheOwnersStopWithNoLiveJobOfTheLegIsStillNudgedAndRung(JobState? job, string leg)
    {
        FlyAsOwner(false, job, leg);
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AnOpenCardStaysOpenAndUnrungThroughAStopWithALiveJobAndClosesOnTheNextCleanStop()
    {
        FlyAsOwner(false, null);
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");
        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();

        FlyAsOwner(false, JobState.Running);
        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem().RungAgainAt.ShouldBeNull();

        _state.PutJob(_state.Jobs().Single() with { State = JobState.Succeeded });
        _repos.Run(Plane, "add", ".");
        _repos.Run(Plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "stray");
        (await Decide(Plane)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ACleanStopWithALiveJobLeavesAnOpenCardOpenUntilTheNextStopAfterTheJobEnds()
    {
        FlyAsOwner(false, null);
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");
        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();

        // The files are committed, so the plane is clean, but a job of the leg is live: the early return comes before the close.
        _repos.Run(Plane, "add", ".");
        _repos.Run(Plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "stray");
        FlyAsOwner(false, JobState.Running);
        (await Decide(Plane)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();

        _state.PutJob(_state.Jobs().Single() with { State = JobState.Succeeded });
        (await Decide(Plane)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    // The owner's transcript as Claude Code writes it, under the test's own profile (#1834).
    private void WriteTranscript(string sessionId, params string[] lines)
    {
        var folder = Path.Combine(_root, "claude", "projects", "proj");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, sessionId + ".jsonl"), string.Join("\n", lines) + "\n");
    }

    private string TaskStart(string id) =>
        $$"""{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t1","content":"Command running in background with ID: {{id}}."}]},"toolUseResult":{"backgroundTaskId":"{{id}}"},"timestamp":"{{_clock.Now:yyyy-MM-ddTHH:mm:ss.fffZ}}"}""";

    private string TaskEnd(string id) =>
        $$"""{"type":"user","isSidechain":false,"message":{"role":"user","content":"<task-notification>\n<task-id>{{id}}</task-id>\n<status>completed</status>\n</task-notification>"},"timestamp":"{{_clock.Now:yyyy-MM-ddTHH:mm:ss.fffZ}}"}""";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheOwnersStopWithAnUnpushedCommitAndARunningBackgroundTaskIsLetThroughWithNoCard(bool active)
    {
        PushPlane();
        CommitFile("a.txt");
        FlyAsOwner(false, null);
        WriteTranscript(AgentRows.SessionA, TaskStart("bymoazd0i"));

        (await Decide(Plane, active: active)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ADirtyPlaneWithARunningBackgroundTaskIsLetThroughWithNoCard()
    {
        FlyAsOwner(false, null);
        Stray();
        WriteTranscript(AgentRows.SessionA, TaskStart("bymoazd0i"));

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheOwnersCleanStopWithAnUnpushedCommitAndNoBackgroundTaskGetsNeitherNudgeNorCard()
    {
        // The PDF580c15 sequence: a pushed branch, one commit not pushed, a clean plane, the leg's own worker stopping: its finish pushes.
        PushPlane();
        CommitFile("a.txt");
        FlyAsOwner(false, null);

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
        Rings().ShouldBeEmpty();
        _state.Cards(openOnly: true).ShouldBeEmpty();
    }

    [Fact]
    public async Task TheOwnersOpenUnpushedCardIsLeftAsItIsAndAPushClosesIt()
    {
        PushPlane();
        CommitFile("a.txt");
        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        var ring = UnpushedRings().ShouldHaveSingleItem();

        FlyAsOwner(false, null);
        (await Decide(Plane)).ShouldBeNull();
        UnpushedRings().ShouldHaveSingleItem().Id.ShouldBe(ring.Id);

        PushPlane();
        (await Decide(Plane)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ADirtyOwnersStopPastABackgroundTasksBoundIsNudgedAndRung()
    {
        FlyAsOwner(false, null);
        Stray();
        WriteTranscript(AgentRows.SessionA, TaskStart("bymoazd0i"));
        (await Decide(Plane)).ShouldBeNull();

        _clock.Now += TimeSpan.FromMinutes(16);
        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    private static string TaskUpdateLine() =>
        """{"type":"user","isSidechain":false,"message":{"role":"user","content":[{"type":"tool_result","tool_use_id":"t9","content":"Updated task #8 status"}]},"toolUseResult":{"success":true,"taskId":"8","updatedFields":["status"],"statusChange":{"from":"pending","to":"in_progress"}},"timestamp":"2026-01-01T00:00:00.000Z"}""";

    [Fact]
    public async Task ATaskUpdateResultInTheOwnersTranscriptIsNoBackgroundTask()
    {
        FlyAsOwner(false, null);
        Stray();
        WriteTranscript(AgentRows.SessionA, TaskUpdateLine().Replace("2026-01-01T00:00:00.000Z", $"{_clock.Now:yyyy-MM-ddTHH:mm:ss.fffZ}"));

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
    }

    [Fact]
    public async Task AStopAfterTheBackgroundTasksEndIsNudgedAndRungAsBefore()
    {
        FlyAsOwner(false, null);
        Stray();
        WriteTranscript(AgentRows.SessionA, TaskStart("x"), TaskEnd("x"));

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ANonCurrentKnownSessionWithNoLiveWorkStillGetsTheUnpushedNudgeThenRing()
    {
        PushPlane();
        CommitFile("a.txt");
        // SessionA is known but not the flying leg's worker, and that worker is ended with no job live: the stop is nobody's but its own.
        FlyWithWorker(OtherJob, SessionState.Ended);

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("not on origin/flight/tia7");
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task TheHoldNamesItsReason()
    {
        PushPlane();
        CommitFile("a.txt");
        var unpushed = await _gate.DecideWithHoldAsync(JsonDocument.Parse(StopJson(Plane)).RootElement, Ct);
        unpushed.Decision.ShouldNotBeNull();
        unpushed.Reason.ShouldBe(StopGate.CommitsNotPushed);

        Stray();
        var dirty = await _gate.DecideWithHoldAsync(JsonDocument.Parse(StopJson(Plane)).RootElement, Ct);
        dirty.Reason.ShouldBe(StopGate.FilesNotCommitted);

        var ringed = await _gate.DecideWithHoldAsync(JsonDocument.Parse(StopJson(Plane, active: true)).RootElement, Ct);
        ringed.Decision.ShouldBeNull();
        ringed.Reason.ShouldBeNull();
    }

    [Fact]
    public async Task ANonOwnerSessionOrATaskOfAnotherSessionGetsNoExemption()
    {
        PushPlane();
        CommitFile("a.txt");
        // SessionA is not the flying leg's worker or ticker: its own task does not make it an owner.
        FlyWithWorker(OtherJob, SessionState.Ended);
        WriteTranscript(AgentRows.SessionA, TaskStart("bymoazd0i"));
        _state.Sessions().ShouldNotBeEmpty();
        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("not on origin/flight/tia7");

        // The owner, whose transcript holds no task: the task sits in another session's. Its dirty plane is still nudged.
        FlyAsOwner(false, null);
        Stray();
        WriteTranscript(AgentRows.SessionA, "{}");
        WriteTranscript(AgentRows.SessionB, TaskStart("bymoazd0i"));
        (await Decide(Plane)).ShouldNotBeNull();
    }

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string Me => AgentRows.SessionA[..8];

    private void PutEndedJob(string id, string? owner, bool told, string? way, string leg = "parser", JobKind kind = JobKind.Run, DateTimeOffset? ended = null)
    {
        var at = ended ?? _clock.Now;
        _state.PutJob(new JobRow { Id = id, Command = "dotnet test", Cwd = Plane, State = JobState.Succeeded, LogPath = "l", Timeout = TimeSpan.FromMinutes(1),
            StartedAt = DateTimeOffset.UnixEpoch, Flight = "TIA7", Leg = leg, Kind = kind, Owner = owner, EndedAt = at, Told = told, ToldAt = told ? at : null, ToldWay = way });
    }

    private async Task StopOnce()
    {
        // A first stop the gate records as the previous one: the turn starts here.
        FlyAsOwner(false, null);
        (await Decide(Plane)).ShouldBeNull();
        _clock.Now += TimeSpan.FromSeconds(5);
    }

    private void Stray() => File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(false, null, true)]
    [InlineData(true, "relayed", false)]
    [InlineData(true, "relayed", true)]
    [InlineData(true, "replaced-to", false)]
    [InlineData(true, "replaced-to", true)]
    public async Task AJobOfTheLegThatEndedThisTurnWithItsEndRelayedUntoldOrReplacedToTheSessionLetsADirtyStopThrough(bool told, string? way, bool active)
    {
        await StopOnce();
        Stray();
        var owner = way == "replaced-to" ? "other123" : Me;
        PutEndedJob("j1", owner, told, way == "replaced-to" ? "replaced-to " + Me : way);

        (await Decide(Plane, active)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task TheDir378SequenceEachRelayedEndPassesAndAStopWithNothingNewIsNudgedThenRung()
    {
        await StopOnce();
        Stray();
        PutEndedJob("j1", Me, true, SayWays.Relayed);
        (await Decide(Plane)).ShouldBeNull();
        _clock.Now += TimeSpan.FromSeconds(5);

        PutEndedJob("j2", Me, true, SayWays.Relayed);
        (await Decide(Plane)).ShouldBeNull();
        _clock.Now += TimeSpan.FromSeconds(5);

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    public enum Stale { EndedBeforePreviousStop, OtherLeg, OtherSession, Resumed, OwnerEnded, Check }

    [Theory]
    [InlineData(Stale.EndedBeforePreviousStop)]
    [InlineData(Stale.OtherLeg)]
    [InlineData(Stale.OtherSession)]
    [InlineData(Stale.Resumed)]
    [InlineData(Stale.OwnerEnded)]
    [InlineData(Stale.Check)]
    public async Task AJobThatDoesNotQualifyKeepsTodaysNudgeThenRing(Stale kind)
    {
        var started = _clock.Now;
        await StopOnce();
        Stray();
        switch (kind)
        {
            case Stale.EndedBeforePreviousStop: PutEndedJob("j1", Me, true, SayWays.Relayed, ended: started + TimeSpan.FromSeconds(-1)); break;
            case Stale.OtherLeg: PutEndedJob("j1", Me, true, SayWays.Relayed, leg: "other"); break;
            case Stale.OtherSession: PutEndedJob("j1", "zzzzzzzz", true, SayWays.Relayed); break;
            case Stale.Resumed: PutEndedJob("j1", Me, true, "resumed"); break;
            case Stale.OwnerEnded: PutEndedJob("j1", Me, true, "owner-ended"); break;
            case Stale.Check: PutEndedJob("j1", null, false, null, kind: JobKind.Check); break;
        }

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFirstStopWithARelayedJobThatEndedBeforeTheGateStartedIsNudgedThenRung()
    {
        FlyAsOwner(false, null);
        Stray();
        PutEndedJob("j1", Me, true, SayWays.Relayed, ended: _clock.Now - TimeSpan.FromHours(1));

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task AFirstStopWithARelayedJobThatEndedAfterTheGateStartedIsLetThrough()
    {
        FlyAsOwner(false, null);
        Stray();
        _clock.Now += TimeSpan.FromSeconds(3);
        PutEndedJob("j1", Me, true, SayWays.Relayed);

        (await Decide(Plane)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnOpenCardStaysOpenAndUnrungThroughAPendingTellStopAndClosesOnTheNextCleanStop()
    {
        FlyAsOwner(false, null);
        Stray();
        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
        _clock.Now += TimeSpan.FromSeconds(5);

        PutEndedJob("j1", Me, true, SayWays.Relayed);
        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem().RungAgainAt.ShouldBeNull();

        _repos.Run(Plane, "add", ".");
        _repos.Run(Plane, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "stray");
        _clock.Now += TimeSpan.FromSeconds(5);
        (await Decide(Plane)).ShouldBeNull();
        Rings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ANonCurrentSessionWithNoLiveWorkerAndNoJobOfTheFlyingLegKeepsTodaysBehaviour()
    {
        FlyWithWorker(OtherJob, SessionState.Ended);
        // A job of another leg does not count.
        _state.PutJob(new JobRow { Id = "j2", Command = "x", Cwd = Plane, State = JobState.Running, LogPath = "l", Timeout = TimeSpan.FromMinutes(1), StartedAt = DateTimeOffset.UnixEpoch, Flight = "TIA7", Leg = "other" });
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("stray.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        Rings().ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")] // A real node on a socket and the hook command talking to it, with a 30 s patience: not a unit.
    public async Task TheHookPrintsTheNodesDecisionAndNothingOnceLetThrough()
    {
        // The hook's 2 s is for a live session; on a loaded machine the node took longer and the test read no decision.
        var patient = TimeSpan.FromSeconds(30);
        await using var node = await NodeHarness.StartAsync(Ct, git: _repos.Git);
        Fly(Flight(), node.State);
        File.WriteAllText(Path.Combine(Plane, "stray.txt"), "left\n");

        // As Claude Code runs it: the Stop on stdin, the decision on stdout.
        var first = new StringWriter();
        (await HookCommands.HookAsync(node.SocketPath, new MemoryStream(Encoding.UTF8.GetBytes(StopJson(Plane))), first, patient)).ShouldBe(0);
        var decision = JsonDocument.Parse(first.ToString()).RootElement;
        decision.GetProperty("decision").GetString().ShouldBe("block");
        decision.GetProperty("reason").GetString().ShouldNotBeNull().ShouldContain("stray.txt");

        var second = new StringWriter();
        (await HookCommands.HookAsync(node.SocketPath, new MemoryStream(Encoding.UTF8.GetBytes(StopJson(Plane, active: true))), second, patient)).ShouldBe(0);
        second.ToString().ShouldBeEmpty();
        node.State.Cards(openOnly: true).ShouldContain(c => c.Kind == StopGate.Kind && c.Bin == CardBin.Ring);

        // Outside a plane the hook prints nothing, as for every other event.
        var outside = new StringWriter();
        (await HookCommands.HookAsync(node.SocketPath, new MemoryStream(Encoding.UTF8.GetBytes(StopJson(Repo))), outside, patient)).ShouldBe(0);
        outside.ToString().ShouldBeEmpty();
    }

    private bool _opensPr;

    private StopGate Gate(bool opensPr)
    {
        _opensPr = opensPr;
        return new StopGate(_state, _repos.Planes(), _clock) { OpensPrItself = code => code == "TIA7" && _opensPr };
    }

    private Task<string?> DecideWith(StopGate gate, bool active = false) =>
        gate.DecideAsync(JsonDocument.Parse(StopJson(Plane, active)).RootElement, Ct);

    private void EveryLegDone() =>
        _state.PutLeg(new LegRow { Flight = "TIA7", Name = "parser", Order = 1, Goal = "parse", DoneWhen = "it parses", State = LegState.Done });

    private static SessionRow NodeRow(string name) => Row(AgentRows.SessionA, SessionState.Idle) with { Name = name, Leg = "parser" };

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task ANodeStartedSessionOfADoneLegIsNeverNudgedOrRungWhateverTheNodeDoesNext(bool planner, bool opensPr)
    {
        // The COD127 sequence (pilot #2024): last leg done, no PR, the done leg's session stops, again with stop_hook_active, is told once more, stops twice more.
        // The row's shape is what makes it node-started: a leg's session (worker, validator, ticker) or the flight's planner, which has no leg.
        var gate = Gate(opensPr);
        EveryLegDone();
        _state.PutSession(planner
            ? Row(AgentRows.SessionA, SessionState.Idle) with { Name = "se1-tia7-plan", Role = SessionRole.Planner }
            : NodeRow("se1-tia7-parser"));
        PushPlane();
        CommitFile("a.txt");

        (await DecideWith(gate)).ShouldBeNull();
        (await DecideWith(gate, active: true)).ShouldBeNull();
        (await DecideWith(gate)).ShouldBeNull();
        (await DecideWith(gate, active: true)).ShouldBeNull();
        (await DecideWith(gate, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionWithNoRowIsLetThroughWhileTheNodeOpensThePrItself()
    {
        var gate = Gate(true);
        EveryLegDone();
        PushPlane();
        CommitFile("a.txt");

        (await DecideWith(gate)).ShouldBeNull();
        (await DecideWith(gate, active: true)).ShouldBeNull();
        UnpushedRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ASessionWithNoRowGetsTheFlightPrNudgeThenOneRingWhenTheNodeDoesNotOpenThePr()
    {
        var gate = Gate(false);
        EveryLegDone();
        PushPlane();
        CommitFile("a.txt");

        (await DecideWith(gate)).ShouldNotBeNull().ShouldContain("mcp__pilot__flight_pr TIA7");
        (await DecideWith(gate, active: true)).ShouldBeNull();

        var ring = UnpushedRings().ShouldHaveSingleItem();
        var choice = ring.Choices.ShouldHaveSingleItem();
        choice.Label.ShouldBe("Tell it once more");
        foreach (var text in new[] { choice.Label, ring.Summary.ShouldNotBeNull(), ring.Detail ?? "" })
        {
            text.ShouldNotContain("push", Case.Insensitive);
            text.ShouldNotContain("flight_pr");
        }
        // The answer is one ring: the tell restarts the turn, and the stops at the same commits are let through.
        (await DecideWith(gate)).ShouldBeNull();
        (await DecideWith(gate, active: true)).ShouldBeNull();
        UnpushedRings().ShouldHaveSingleItem().Id.ShouldBe(ring.Id);
    }

    [Fact]
    public async Task ASessionRungOnceIsLetThroughAtTheSameCommitsAndANewCommitStartsAFreshNudge()
    {
        // A known session that is not the flying leg's own, with the leg flying: nudged, rung once, then let through at the same commits.
        PushPlane();
        CommitFile("a.txt");
        FlyWithWorker(OtherJob, SessionState.Ended);

        (await Decide(Plane)).ShouldNotBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        var ring = UnpushedRings().ShouldHaveSingleItem();

        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldHaveSingleItem().Id.ShouldBe(ring.Id);

        CommitFile("b.txt");
        (await Decide(Plane)).ShouldNotBeNull().ShouldContain("add b.txt");
        (await Decide(Plane, active: true)).ShouldBeNull();
        // The new head was rung for (the card is one per flight, so it stays the same card), and is then let through at those commits like the first.
        UnpushedRings().ShouldHaveSingleItem().Id.ShouldBe(ring.Id);
        (await Decide(Plane)).ShouldBeNull();
        (await Decide(Plane, active: true)).ShouldBeNull();
        UnpushedRings().ShouldHaveSingleItem().Id.ShouldBe(ring.Id);
    }
}
