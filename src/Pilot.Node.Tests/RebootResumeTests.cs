using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A reboot request saves each session and puts back what it held (#916): every session of a flight gets a file of its own, a file is taken as in
/// only with text and a finished turn, the save puts a leg, a validation, a review back with nothing spent, the work a session left is said on
/// its status line, a machine that booted after the request is not told anything, and cancel or done lets each start again once. In memory: fake
/// launcher, fake clock; nothing here starts a process or waits on the wall clock.
/// </summary>
public sealed class RebootResumeTests : LegCommanderTestsBase
{
    private static readonly DateTimeOffset At = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _clockAt = new(At);
    private readonly RebootHold _hold = new();
    private readonly List<string> _ended = [];
    private readonly List<string> _legacyEnded = [];
    private readonly List<bool> _maintenance = [];
    private string Folder => RebootPrep.FolderIn(Path.Combine(_root, "data"));

    public RebootResumeTests() => _legs.Gate = new StartGate(_state, _clockAt) { Reboot = _hold };

    private RebootPrep Prep(Func<SessionRow, CancellationToken, Task<string?>>? work = null, Func<DateTimeOffset, DateTimeOffset?>? booted = null) => new(_state, _clockAt, Folder, _hold)
    {
        Say = (_, _, _) => Task.FromResult(true),
        EndKeepingJobs = (id, why, _) => { _ended.Add($"{id}: {why}"); return Task.CompletedTask; },
        End = (id, _, _) => { _legacyEnded.Add(id); return Task.CompletedTask; },
        Restore = async (row, file, ct) =>
        {
            await _legs.RebootSavedAsync(row, file, ct);
        },
        SetMaintenance = _maintenance.Add,
        WorkOf = work,
        BootedAfter = booted,
    };

    private SessionRow Session(string id, string name, SessionRole role, string? flight, string? reason, SessionState state = SessionState.Working, int? pr = null, string? repo = null)
    {
        var row = new SessionRow
        {
            Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = name, Kind = SessionKind.Background, Cwd = _root, Role = role, Flight = flight, Pr = pr, Repo = repo,
            ContextTokens = 0, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = At.AddHours(-1), StartReason = reason,
        };
        _state.PutSession(row);
        return row;
    }

    private void Idle(string id) => _state.PutSession(_state.Sessions().Single(s => s.Id == id) with { State = SessionState.Idle });

    private async Task<(string Worker, SessionRow Row)> FlyingParser()
    {
        var flight = await FlightWithTwoLegs();
        var leg = L("parser");
        var worker = _legs.WorkerName(flight, leg);
        _state.PutLeg(leg with { State = LegState.Flying, Worker = worker, WorkerJob = "w1", TickerJob = "k1", GoArounds = 2, StartedAt = At });
        return (worker, Session("w1", worker, SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch));
    }

    [Fact]
    public void TwoSessionsOfOneFlightGetTwoFilesAndEveryKindItsOwnName()
    {
        var worker = Session("w1", "se1-tia1-parser", SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch);
        var planner = Session("p1", "se1-tia1-plan", SessionRole.Planner, "TIA1", SessionStartReasons.Planner);
        var validator = Session("v1", "se1-tia1-parser-validator", SessionRole.Worker, "TIA1", SessionStartReasons.LegValidator);
        var reviewer = Session("r1", "se1-tia1-review", SessionRole.Reviewer, "TIA1", SessionStartReasons.FlightReview);
        var prReviewer = Session("pr1", "se1-review-pilot-12", SessionRole.Reviewer, null, SessionStartReasons.PrReview, pr: 12, repo: "pilot");
        var fixer = Session("f1", "se1-fix-pilot-12", SessionRole.Fixer, null, SessionStartReasons.PrFix, pr: 12, repo: "pilot");
        var lonePr = Session("pr2", "se1-fix-pilot-13", SessionRole.Fixer, null, SessionStartReasons.PrFix, pr: 13, repo: "pilot");
        var tower = Session("t1", "se1-watchtower", SessionRole.Watchtower, null, SessionStartReasons.WatchtowerStart);
        SessionRow[] live = [worker, planner, validator, reviewer, prReviewer, fixer, lonePr, tower];

        var names = live.Select(s => RebootPrep.FileName(s, "20261218-0900", live)).ToArray();

        names.ShouldBe([
            "flight-TIA1-reboot-20261218-0900.md", "flight-TIA1-planner-reboot-20261218-0900.md", "flight-TIA1-validator-reboot-20261218-0900.md",
            "flight-TIA1-reviewer-reboot-20261218-0900.md", "pr-pilot-12-reviewer-reboot-20261218-0900.md", "pr-pilot-12-fixer-reboot-20261218-0900.md",
            "pr-pilot-13-reboot-20261218-0900.md", "watchtower-reboot-20261218-0900.md"]);
        names.Distinct().Count().ShouldBe(names.Length);
    }

    [Fact]
    public async Task TheOldAndTheNewFileNamesAreBothReadAndMoveToReadOnce()
    {
        Directory.CreateDirectory(Folder);
        foreach (var (name, text) in new[] { ("flight-TIA1-reboot-20261217-1000.md", "old name"), ("flight-TIA1-planner-reboot-20261218-0900.md", "planner text") })
        {
            File.WriteAllText(Path.Combine(Folder, name), text);
            RebootFiles.Take(Path.Combine(Folder, name));
        }
        await Task.CompletedTask;

        RebootPrep.FileFor(Folder, "TIA1").ShouldNotBeNull().Text.ShouldBe("old name");
        var planner = RebootPrep.FileForKey(Folder, RebootPrep.FlightKey("TIA1", "planner")).ShouldNotBeNull();
        planner.Text.ShouldBe("planner text");
        RebootPrep.MarkRead(planner.File);

        RebootPrep.FileForKey(Folder, RebootPrep.FlightKey("TIA1", "planner")).ShouldBeNull();
        RebootPrep.FileFor(Folder, "TIA1").ShouldNotBeNull("the worker's file is not the planner's");
    }

    [Fact]
    public async Task AnEmptyFileDoesNotEndItsSessionAndAFileWithTextWaitsForTheTurnToEnd()
    {
        Session("w1", "se1-tia1-parser", SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch);
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        var file = prep.Sessions.Single().File;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(file, "  \n");

        await prep.TickAsync(Ct);
        _ended.ShouldBeEmpty("an empty file is no state");

        File.WriteAllText(file, "# stopped at the parser");
        await prep.TickAsync(Ct);
        _ended.ShouldBeEmpty("its turn is not over yet");

        Idle("w1");
        await prep.TickAsync(Ct);

        _ended.Count.ShouldBe(1);
        _ended[0].ShouldContain(SessionEndReasons.RebootPrep);
        _legacyEnded.ShouldBeEmpty("a session is ended without cancelling its jobs");
        prep.Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task AnEmptyFileAtTheBoundGetsTheNodesOwnFile()
    {
        Session("w1", "se1-tia1-parser", SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch);
        var prep = Prep();
        prep.Bound = TimeSpan.FromMinutes(5);
        await prep.RequestAsync("seb", "", Ct);
        var file = prep.Sessions.Single().File;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(file, "");

        _clockAt.Advance(TimeSpan.FromMinutes(6));
        await prep.TickAsync(Ct);

        File.ReadAllText(file).ShouldContain("written by the node");
        _ended.Count.ShouldBe(1);
    }

    [Fact]
    public async Task UncommittedAndUnpushedWorkIsSaidOnTheStatusLineAndInTheFileAndHoldsNothingUp()
    {
        Session("w1", "se1-tia1-parser", SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch, SessionState.Idle);
        var prep = Prep(work: (_, _) => Task.FromResult<string?>("2 commits not pushed, 3 uncommitted files"));
        await prep.RequestAsync("seb", "", Ct);
        var file = prep.Sessions.Single().File;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(file, "# state");

        await prep.TickAsync(Ct);

        prep.Ready.ShouldBeTrue();
        prep.Status().ShouldContain("2 commits not pushed");
        File.ReadAllText(file).ShouldContain("2 commits not pushed");
    }

    [Fact]
    public async Task ASavedWorkersLegGoesBackToPlannedWithNothingSpentAndCancelStartsItOnceFromItsFile()
    {
        var (worker, _) = await FlyingParser();
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        var file = prep.Sessions.Single().File;
        Directory.CreateDirectory(Folder);
        File.WriteAllText(file, "Next step: run the parser tests.");
        Idle("w1");

        await prep.TickAsync(Ct);

        var leg = L("parser");
        leg.State.ShouldBe(LegState.Planned);
        leg.Worker.ShouldBe(worker);
        leg.WorkerJob.ShouldBeNull();
        leg.TickerJob.ShouldBeNull();
        leg.GoArounds.ShouldBe(2);
        leg.Report.ShouldNotBeNull().ShouldStartWith("resumed:");

        prep.Cancel("seb");
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();

        _workers.Started.Count.ShouldBe(1);
        _workers.Started[0].Brief.ShouldContain("Next step: run the parser tests.");
        _workers.Started[0].Brief.ShouldContain(RebootPrep.ReadPathOf(file));
        File.Exists(RebootPrep.ReadPathOf(file)).ShouldBeTrue();
        L("parser").GoArounds.ShouldBe(2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ALegWhoseFinishRerunsItsCheckIsFinishedByItNotPlannedAgain(bool madeAgain)
    {
        await FlightWithTwoLegs();
        (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        await Leg(Verbs.Check, "flight/TIA1/parser", "1");
        await Leg(Verbs.Check, "flight/TIA1/parser", "2");
        var leg = L("parser");
        Session(leg.WorkerJob.ShouldNotBeNull(), leg.Worker.ShouldNotBeNull(), SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch, SessionState.Idle);
        var running = new TaskCompletionSource();
        var check = new TaskCompletionSource();
        _checks.OnRun = () => { running.TrySetResult(); return check.Task; };
        var finish = Leg(Verbs.FinishLeg, "flight/TIA1/parser", "done", "parser in");
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        L("parser").Recheck.ShouldNotBeNull().By.ShouldBe("tests");

        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        var file = prep.Sessions.Single().File;
        File.WriteAllText(file, "Waiting on my finish.");
        await prep.TickAsync(Ct);

        _ended.Count.ShouldBe(1);
        (L("parser").State, L("parser").WorkerJob).ShouldBe((LegState.Flying, leg.WorkerJob));

        if (madeAgain)
        {
            // The finish of the node that went down never ended: the next node runs it, once the request is done.
            var next = new NodeState(_journal, _clockAt);
            var hold = new RebootHold();
            var gate = new StartGate(next, _clockAt) { Reboot = hold };
            var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
            var legs = new LegCommander(next, _workers, new FakeChecks(), _github, _git, new Planes(_git), new FlightCommander(next, new Planes(_git), _clockAt), options, _clockAt) { Gate = gate };
            var watch = new LegWatch(next, legs.RunAsync, _clockAt) { Gate = gate };
            var after = new RebootPrep(next, _clockAt, Folder, hold);
            LegRow Parser() => next.Legs("TIA1").Single(l => l.Name == "parser");
            await watch.LookAsync(Ct);
            Parser().State.ShouldBe(LegState.Flying, "not while the request stands");
            after.Done("seb").Error.ShouldBeNull();
            for (var i = 0; i < 500 && Parser().State == LegState.Flying; i++)
            {
                await watch.LookAsync(Ct);
                await Task.Delay(10, Ct);
            }
            (Parser().State, Parser().Report).ShouldBe((LegState.Done, "parser in"));
            // The first node is down: its check never answers it, so its finish writes nothing over what the next node recorded.
            finish.IsCompleted.ShouldBeFalse();
            // The next node's finish runs by itself, and spends the file after it recorded the leg.
            for (var i = 0; i < 500 && RebootPrep.FileFor(Folder, "TIA1") is not null; i++)
            {
                await Task.Delay(10, Ct);
            }
        }
        else
        {
            check.TrySetResult();
            (await finish).Ok.ShouldBeTrue();
            (L("parser").State, L("parser").Report).ShouldBe((LegState.Done, "parser in"));
        }
        RebootPrep.FileFor(Folder, "TIA1").ShouldBeNull("the next leg's worker is not briefed from a spent file");
    }

    [Fact]
    public async Task ASavedValidatorIsAskedAgainAndASavedFlightReviewIsClearedWithItsRoundsKept()
    {
        await FlightWithTwoLegs();
        var leg = L("render");
        _state.PutLeg(leg with { Validation = LegValidation.Pending, Validator = "se1-tia1-render-validator", ValidatorJob = "v1" });
        var flight = _state.Flights().Single();
        _state.PutFlight(flight with { Review = new ReviewRow { State = ReviewState.Reviewing, Reviewer = "se1-tia1-review", ReviewerJob = "r1", StartedAt = At } });
        var validator = Session("v1", "se1-tia1-render-validator", SessionRole.Worker, "TIA1", SessionStartReasons.LegValidator);
        var reviewer = Session("r1", "se1-tia1-review", SessionRole.Reviewer, "TIA1", SessionStartReasons.FlightReview);
        var rounds = _state.Flights().Single().ReviewRounds;

        await _legs.RebootSavedAsync(validator, "v.md", Ct);
        await _legs.RebootSavedAsync(reviewer, "r.md", Ct);

        L("render").Validation.ShouldBe(LegValidation.None);
        L("render").Validator.ShouldBeNull();
        _state.Flights().Single().Review.ShouldBeNull();
        _state.Flights().Single().ReviewRounds.ShouldBe(rounds);
    }

    [Fact]
    public async Task AMachineThatBootedAfterTheRequestIsToldNothingAndTheCardOffersResume()
    {
        Session("w1", "se1-tia1-parser", SessionRole.Worker, "TIA1", SessionStartReasons.LegLaunch);
        var booted = (DateTimeOffset?)null;
        var prep = Prep(booted: _ => booted);
        await prep.RequestAsync("seb", "", Ct);
        booted = At.AddHours(1);
        _clockAt.Advance(TimeSpan.FromHours(2));

        await prep.TickAsync(Ct);

        prep.Rebooted.ShouldBeTrue();
        _ended.ShouldBeEmpty();
        prep.Status().ShouldContain("Rebooted");
        var card = _state.Cards(openOnly: true).Single(c => c.Kind == RebootPrep.ReadyKind);
        card.Choices.ShouldContain(c => c.Label == "Resume sessions" && c.Args != null && c.Args.SequenceEqual(new[] { "done" }));

        prep.Done("seb").Error.ShouldBeNull();
        prep.Requested.ShouldBeFalse();
        _maintenance.Last().ShouldBeFalse();
    }

    [Fact]
    public async Task TheSaveBoundIsASettingWithAFiveMinuteDefault()
    {
        new RoleModels(new NodeSettings()).RebootBound.ShouldBe(TimeSpan.FromMinutes(5));
        var set = NodeSettings.With(new NodeSettings(), "reboot-bound", ["10m"]).Settings.ShouldNotBeNull();
        new RoleModels(set).RebootBound.ShouldBe(TimeSpan.FromMinutes(10));
        NodeSettings.With(new NodeSettings(), "reboot-bound", ["30s"]).Error.ShouldNotBeNull();
        var prep = Prep();
        prep.BoundSetting = () => TimeSpan.FromMinutes(7);
        prep.Bound.ShouldBe(TimeSpan.FromMinutes(7));
        await Task.CompletedTask;
    }
}
