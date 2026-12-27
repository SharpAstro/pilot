using System.Globalization;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The tower's alert follows its investigation (pilot #2151): it names a flight only while the node has its row, and an investigation
/// that was withdrawn, landed or had its issue closed releases the holds and closes the alert. A failure that comes again alerts on the
/// new investigation. Run against the in-memory node state, the real withdraw-flight command and the fake GitHub, on a manual clock.
/// </summary>
public sealed class AlertOverTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Test = "Pilot.Node.Tests.NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing";

    private static string Log => $"""
        [xUnit.net 00:00:41.52]     {Test} [FAIL]
          Failed {Test} [10 s]
          Error Message:
           Shouldly.ShouldAssertException : 503 should be 409
          Stack Trace:
             at {Test}() in /_/src/Pilot.Node.Tests/NodePlanetaryTests.cs:line 88
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2ao-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualTime _time = new(DateTimeOffset.Parse("2026-12-20T10:00:00Z", CultureInfo.InvariantCulture));
    private readonly NodeState _state;
    private readonly FakeRepoGit _git;
    private readonly FakeGitHub _github = new() { Queues = true };
    private readonly FailureLedger _ledger = new();
    private readonly FailureInvestigations _failures;
    private readonly List<string> _legChecks = [];
    private readonly FailureAlerts _alerts;
    private readonly FlightCommander _flights;
    private readonly PrChecks _checks;
    private int _made;

    public AlertOverTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        _failures = new FailureInvestigations(_state, _github, _ledger, _time)
        {
            CreateFlight = (command, _) => Task.FromResult(FakeCreate.Flight(_state, command, $"TIA{900 + ++_made}")),
        };
        _alerts = Alerts();
        _git = new FakeRepoGit(_root);
        var planes = new Planes(_git);
        var workers = new FakeWorkers();
        _flights = new FlightCommander(_state, planes, _time, workers, _github) { Withdrawn = (repo, code, issue) => _ledger.End(repo, code, issue, _time.GetUtcNow()) };
        var legs = new LegCommander(_state, workers, new FakeChecks(), _github, _git, planes, _flights,
            new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1"), _time)
        {
            Alerts = _alerts,
        };
        _alerts.Legs = legs;
        _checks = new PrChecks(_state, _github, _time, _flights, legs) { RerunFirst = true, Investigations = _failures, Alerts = _alerts };
    }

    public void Dispose()
    {
        _git.Release();
        TestDirs.DeleteTree(_root);
    }

    private FailureAlerts Alerts(string? file = null) => new(_state, _github, _failures, _time, file)
    {
        RerunLegCheck = (code, _) =>
        {
            _legChecks.Add(code);
            return Task.FromResult("its check was run again");
        },
    };

    private static string Head(char c) => new(c, 40);

    // Its review passed at the head `read`: what is queued again without a look is only that.
    private void Flight(string code, int pr, string[]? armed = null, LegState leg = LegState.Done, char? read = null)
    {
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = "tianwen", RepoPath = "/r/tianwen", Issue = int.Parse(code[3..], CultureInfo.InvariantCulture), Branch = $"flight/{code.ToLowerInvariant()}",
            Worktree = Path.Combine(_root, "plane", code), Base = "origin/main", State = FlightState.Flying, CreatedAt = _time.GetUtcNow(),
            PullRequest = pr, PullRequestUrl = $"https://github.com/x/tianwen/pull/{pr}", MergeWhenGreen = armed,
            Review = read is { } head ? new ReviewRow { State = ReviewState.Passed, Reviewer = "du1-review", StartedAt = _time.GetUtcNow(), ReviewedHead = Head(head) } : null,
        });
        _state.PutLeg(new LegRow { Flight = code, Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = leg, Check = "dotnet test" });
    }

    private Task<FailureDecision> LegCheck(string code, int pr, char head, FailureAlerts? alerts = null)
    {
        Flight(code, pr, leg: LegState.Failed);
        return (alerts ?? _alerts).LookAtCheckAsync(new FailureSite("tianwen", "/r/tianwen", pr, code, Head(head), FailureWhere.LegCheck, $"https://github.com/x/tianwen/pull/{pr}"),
            Log, () => Task.FromResult<string[]>(["src/Pilot.Node/Flights/PrChecks.cs"]), Ct);
    }

    // Two flights fail the same leg check: the second puts the tower on alert for TIA901 (issue 1) and both are held.
    private async Task Alerted()
    {
        await LegCheck("TIA71", 71, 'a');
        (await LegCheck("TIA74", 74, 'd')).Answer.ShouldBe(FailureAnswer.Held);
        _alerts.Open().ShouldHaveSingleItem().Investigation.ShouldBe("TIA901");
    }

    private async Task Withdraw(string code)
    {
        var result = await _flights.RunAsync(new CommandRequest { Verb = Verbs.WithdrawFlight, Target = Verbs.FlightTarget(code), Args = ["mistake"], Who = "owner" }, Ct);
        result.Ok.ShouldBeTrue(result.Error);
    }

    private FlightRow Row(string code) => _state.Flights().Single(f => f.Code == code);

    private void Move(string code) =>
        _state.PutFlight(Row(code) with { State = FlightState.Landed, LandedAt = _time.GetUtcNow(), MovedTo = new FlightMovedTo { To = "DE1", At = _time.GetUtcNow() } });

    private void IssueOpen(int issue) => _github.IssueClosures[issue] = new IssueClosure(false, null, []);

    private void IssueClosed(int issue) => _github.IssueClosures[issue] = new IssueClosure(true, "NOT_PLANNED", [], _time.GetUtcNow());

    private CardRow[] OpenAlerts() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == FailureAlerts.AlertKind)];

    private CardRow[] Released() => [.. _state.Cards().Where(c => c.Kind == FailureAlerts.ReleasedKind)];

    [Fact]
    public async Task WithdrawingAnInvestigationReleasesEveryHoldAtTheNextLookAndSaysWithdrawnNotLanded()
    {
        // One hold of each: a queue removal, a failed CI run and a leg check.
        Flight("TIA71", 71, read: 'a');
        _github.PrFiles[71] = ["src/Pilot.Node/Flights/PrChecks.cs"];
        _github.PrOf["flight/tia71"] = GhAnswers.PullRequestByBranch(number: 71, head: Head('a'), url: "https://github.com/x/tianwen/pull/71");
        _github.FailedRuns[(71, true)] = new FailedRun(5001, "https://github.com/x/tianwen/actions/runs/5001", ["build"], Log);
        _github.BaseAnswer = new BaseRun(1, false, Log);
        _github.Queue = GhAnswers.MergeQueue("dropped", Head('a'), removedAt: _time.GetUtcNow().AddSeconds(-5), removedReason: "FAILED_CHECKS");
        await _checks.LookAsync(Ct);
        _github.Queue = null;

        Flight("TIA74", 74, armed: [Head('d'), "squash", LegCommander.ArmedByRules]);
        _github.PrFiles[74] = ["src/Pilot.Node/Flights/PrChecks.cs"];
        _github.PrOf["flight/tia74"] = GhAnswers.PullRequestByBranch(number: 74, head: Head('d'), url: "https://github.com/x/tianwen/pull/74");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", "https://github.com/x/tianwen/actions/runs/5003");
        _github.Merge = GhAnswers.MergeState(MergeKinds.Blocked, 1, 2, failedName: "build");
        _github.FailedRuns[(74, false)] = new FailedRun(5003, "https://github.com/x/tianwen/actions/runs/5003", ["build"], Log);
        await _checks.LookAsync(Ct);
        await LegCheck("TIA77", 77, 'g');
        _alerts.Open().ShouldHaveSingleItem().Holds.Select(h => h.Flight).ShouldBe(["TIA71", "TIA74", "TIA77"], ignoreOrder: true);

        await Withdraw("TIA901");
        _github.Reruns.Clear();
        await _checks.LookAsync(Ct);

        _alerts.Open().ShouldBeEmpty();
        OpenAlerts().ShouldBeEmpty();
        var lines = Released();
        lines.Length.ShouldBe(3);
        lines.ShouldAllBe(c => c.Title.Contains("the investigation of tianwen#1 was withdrawn") && !c.Title.Contains("landed"));
        lines.Single(c => c.Subject == "flight/TIA71").Title.ShouldContain("#71 is queued again");
        lines.Single(c => c.Subject == "flight/TIA74").Title.ShouldContain("#74's failed checks run again");
        lines.Single(c => c.Subject == "flight/TIA77").Title.ShouldContain("its check was run again");
        _github.Merged.Count.ShouldBe(2);
        _github.Reruns.ShouldContain(74);
        _legChecks.ShouldBe(["TIA77"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAlertWrittenBeforeWithNoFlightRowIsReleasedOrRenamedAtTheFirstLook(bool closed)
    {
        Flight("TIA71", 71);
        var stale = _state.RaiseCard(CardBin.Ring, FailureAlerts.AlertKind, "flight/TIA2931", "x fails again: the tower is on alert, TIA2931 investigates", "old");
        var file = Path.Combine(_root, "data", "failure-alerts.json");
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        var at = _time.GetUtcNow().ToString("o", CultureInfo.InvariantCulture);
        File.WriteAllText(file, $$"""
            {"alerts":[{"repo":"tianwen","signature":"test:{{Test}}","test":"{{Test}}","message":"nope","investigation":"TIA2931","issue":2931,"at":"{{at}}","card":"{{stale.Id}}",
              "holds":[{"flight":"TIA71","pr":71,"where":"leg check","head":"{{Head('a')}}","reason":"held for TIA2931: x","at":"{{at}}"}]}]}
            """);
        if (closed)
        {
            IssueClosed(2931);
        }
        else
        {
            IssueOpen(2931);
        }
        var alerts = Alerts(file);

        await alerts.ReleaseLandedAsync(Ct);

        _state.Cards().Single(c => c.Id == stale.Id).State.ShouldBe(CardState.Closed);
        if (closed)
        {
            alerts.Open().ShouldBeEmpty();
            alerts.HoldOf("TIA71").ShouldBeNull();
            OpenAlerts().ShouldBeEmpty();
            Released().ShouldHaveSingleItem().Title.ShouldContain("tianwen#2931 was closed");
            return;
        }
        alerts.HoldOf("TIA71").ShouldNotBeNull().Reason.ShouldStartWith("held for tianwen#2931:");
        var card = OpenAlerts().ShouldHaveSingleItem();
        card.Subject.ShouldBe("repo//r/tianwen");
        card.Title.ShouldContain("tianwen#2931 investigates");
        card.Choices.ShouldBeEmpty();
        card.Detail.ShouldNotBeNull().ShouldNotContain("TIA2931");
    }

    [Fact]
    public async Task AnInvestigationOnAnotherNodeKeepsItsHoldsNamedByItsIssueAndAsksGitHubAtMostOnceInTenMinutes()
    {
        await Alerted();
        Move("TIA901");
        IssueOpen(1);
        var reads = _github.IssueClosureReads;

        await _alerts.ReleaseLandedAsync(Ct);
        _time.Advance(TimeSpan.FromMinutes(5));
        await _alerts.ReleaseLandedAsync(Ct);
        await _alerts.ReleaseLandedAsync(Ct);

        (_github.IssueClosureReads - reads).ShouldBe(1);
        _alerts.Open().ShouldHaveSingleItem().Holds.Count.ShouldBe(2);
        _alerts.HoldOf("TIA71").ShouldNotBeNull().Reason.ShouldStartWith("held for tianwen#1 on DE1:");
        var card = OpenAlerts().ShouldHaveSingleItem();
        card.Subject.ShouldBe("repo//r/tianwen");
        card.Title.ShouldContain("tianwen#1 on DE1 investigates");
        card.Title.ShouldNotContain("TIA901");
        card.Choices.ShouldBeEmpty();

        _time.Advance(TimeSpan.FromMinutes(6));
        await _alerts.ReleaseLandedAsync(Ct);
        (_github.IssueClosureReads - reads).ShouldBe(2);
    }

    [Fact]
    public async Task TwoAlertsNamedByIssuesShareOneCardAndReleasingOneKeepsTheOthers()
    {
        const string other = "Pilot.Node.Tests.OtherTests.AnotherThingFails";
        await Alerted();
        foreach (var (code, pr, head) in new[] { ("TIA81", 81, 'h'), ("TIA84", 84, 'i') })
        {
            Flight(code, pr, leg: LegState.Failed);
            await _alerts.LookAtCheckAsync(new FailureSite("tianwen", "/r/tianwen", pr, code, Head(head), FailureWhere.LegCheck),
                Log.Replace(Test, other), () => Task.FromResult<string[]>(["src/Pilot.Node/Flights/PrChecks.cs"]), Ct);
        }
        OpenAlerts().Length.ShouldBe(2);
        Move("TIA901");
        Move("TIA902");
        IssueOpen(1);
        IssueOpen(2);

        await _alerts.ReleaseLandedAsync(Ct);

        var shared = OpenAlerts().ShouldHaveSingleItem();
        shared.Subject.ShouldBe("repo//r/tianwen");
        shared.Title.ShouldStartWith("2 failures have the tower on alert: tianwen#1 on DE1, tianwen#2 on DE1 investigate, 4 flights held");

        IssueClosed(1);
        _time.Advance(TimeSpan.FromMinutes(11));
        await _alerts.ReleaseLandedAsync(Ct);

        var left = OpenAlerts().ShouldHaveSingleItem();
        left.Id.ShouldBe(shared.Id);
        left.Title.ShouldContain("tianwen#2 on DE1 investigates, 2 flights held");
        _alerts.HoldOf("TIA71").ShouldBeNull();
        _alerts.HoldOf("TIA81").ShouldNotBeNull();
    }

    [Fact]
    public async Task AReleasedAlertLeavesTheCardRaisedAgainAfterAPersonDismissedIt()
    {
        const string other = "Pilot.Node.Tests.OtherTests.AnotherThingFails";
        await Alerted();
        Task<FailureDecision> Other(string code, int pr, char head)
        {
            Flight(code, pr, leg: LegState.Failed);
            return _alerts.LookAtCheckAsync(new FailureSite("tianwen", "/r/tianwen", pr, code, Head(head), FailureWhere.LegCheck),
                Log.Replace(Test, other), () => Task.FromResult<string[]>(["src/Pilot.Node/Flights/PrChecks.cs"]), Ct);
        }
        await Other("TIA81", 81, 'h');
        await Other("TIA84", 84, 'i');
        Move("TIA901");
        Move("TIA902");
        IssueOpen(1);
        IssueOpen(2);
        await _alerts.ReleaseLandedAsync(Ct);
        _state.CloseCard(OpenAlerts().ShouldHaveSingleItem().Id, "dismissed", "owner");
        await Other("TIA85", 85, 'j');
        OpenAlerts().ShouldHaveSingleItem().Title.ShouldStartWith("2 failures");

        IssueClosed(1);
        _time.Advance(TimeSpan.FromMinutes(11));
        await _alerts.ReleaseLandedAsync(Ct);

        OpenAlerts().ShouldHaveSingleItem().Title.ShouldContain("tianwen#2 on DE1 investigates, 3 flights held");
    }

    [Fact]
    public async Task WithdrawingTheFlightAnInvestigationWasFoldedIntoReleasesTheHoldsAndARepeatGetsALiveFlight()
    {
        await Alerted();
        var row = Row("TIA901");
        _state.PutFlight(row with { Code = "TIA909", Issue = 9, Branch = "flight/tia909", Worktree = Path.Combine(_root, "plane", "TIA909") });
        _state.PutFlight(row with { State = FlightState.Landed, LandedAt = _time.GetUtcNow(), FoldedInto = "TIA909" });
        _github.Issues[1] = "the failing test";

        await Withdraw("TIA909");
        await _alerts.ReleaseLandedAsync(Ct);

        _alerts.Open().ShouldBeEmpty();
        _alerts.HoldOf("TIA71").ShouldBeNull();
        Released().ShouldAllBe(c => c.Title.Contains("was withdrawn"));
        await LegCheck("TIA75", 75, 'e');
        await LegCheck("TIA76", 76, 'f');
        var alert = _alerts.Open().ShouldHaveSingleItem();
        Row(alert.Investigation).State.ShouldBe(FlightState.Flying);
        alert.Holds.Select(h => h.Flight).ShouldBe(["TIA75", "TIA76"], ignoreOrder: true);
    }

    [Fact]
    public async Task GitHubNotAnsweringKeepsTheHolds()
    {
        await Alerted();
        Move("TIA901");

        await _alerts.ReleaseLandedAsync(Ct);

        _alerts.HoldOf("TIA71").ShouldNotBeNull();
        _alerts.HoldOf("TIA74").ShouldNotBeNull();
        Released().ShouldBeEmpty();
    }

    [Fact]
    public async Task AMovedInvestigationIsReadAsLandedOnlyOnceItsIssueClosedByAPullRequest()
    {
        await Alerted();
        Move("TIA901");
        _github.IssueClosures[1] = new IssueClosure(true, "COMPLETED", [new IssueCloser("SharpAstro", "tianwen", 80)], _time.GetUtcNow());

        await _alerts.ReleaseLandedAsync(Ct);

        _alerts.Open().ShouldBeEmpty();
        Released().ShouldAllBe(c => c.Title.Contains("tianwen#1 on DE1 landed"));
        OpenAlerts().ShouldBeEmpty();
    }

    [Fact]
    public async Task AFoldedInvestigationFollowsTheFlightItWentInto()
    {
        await Alerted();
        var row = Row("TIA901");
        _state.PutFlight(row with { Code = "TIA909", Issue = 9, Branch = "flight/tia909" });
        _state.PutFlight(row with { State = FlightState.Landed, LandedAt = _time.GetUtcNow(), FoldedInto = "TIA909" });
        var reads = _github.IssueClosureReads;

        await _alerts.ReleaseLandedAsync(Ct);

        _github.IssueClosureReads.ShouldBe(reads);
        _alerts.HoldOf("TIA71").ShouldNotBeNull().Reason.ShouldStartWith("held for TIA909:");
        var card = OpenAlerts().ShouldHaveSingleItem();
        card.Subject.ShouldBe("flight/TIA909");
        card.Choices.ShouldHaveSingleItem().Target.ShouldBe("flight/TIA909");

        _state.PutFlight(Row("TIA909") with { State = FlightState.Landed, LandedAt = _time.GetUtcNow() });
        await _alerts.ReleaseLandedAsync(Ct);

        _alerts.Open().ShouldBeEmpty();
        Released().ShouldAllBe(c => c.Title.Contains("TIA909 landed"));
    }

    [Fact]
    public async Task AFailureThatComesAgainAfterAWithdrawalAlertsOnTheNewInvestigationOnly()
    {
        await Alerted();
        await Withdraw("TIA901");
        await _alerts.ReleaseLandedAsync(Ct);
        _alerts.Open().ShouldBeEmpty();

        await LegCheck("TIA75", 75, 'e');
        await LegCheck("TIA76", 76, 'f');

        var alert = _alerts.Open().ShouldHaveSingleItem();
        alert.Investigation.ShouldBe("TIA902");
        alert.Holds.Select(h => h.Flight).ShouldBe(["TIA75", "TIA76"], ignoreOrder: true);
        _alerts.HoldOf("TIA75").ShouldNotBeNull().Reason.ShouldStartWith("held for TIA902:");
        OpenAlerts().ShouldHaveSingleItem().Subject.ShouldBe("flight/TIA902");
    }

    [Fact]
    public async Task AnAlertNotYetReleasedMovesToTheNewInvestigationWithItsHolds()
    {
        await Alerted();
        var old = OpenAlerts().ShouldHaveSingleItem();
        Move("TIA901");
        IssueClosed(1);
        // The fake numbers a new issue past the highest one listed, so an unrelated open one keeps the closed number from being handed out.
        _github.Issues[10] = "unrelated";
        _github.Issues.TryRemove(1, out _);

        (await LegCheck("TIA75", 75, 'e')).Answer.ShouldBe(FailureAnswer.Held);

        var alert = _alerts.Open().ShouldHaveSingleItem();
        (alert.Investigation, alert.Issue).ShouldBe(("TIA902", 11));
        alert.Holds.Select(h => h.Flight).ShouldBe(["TIA71", "TIA74", "TIA75"], ignoreOrder: true);
        alert.Holds.ShouldAllBe(h => h.Reason.StartsWith("held for TIA902:", StringComparison.Ordinal));
        var closed = _state.Cards().Single(c => c.Id == old.Id);
        closed.State.ShouldBe(CardState.Closed);
        closed.Outcome.ShouldNotBeNull().ShouldContain("TIA902 investigates it now");
        OpenAlerts().ShouldHaveSingleItem().Subject.ShouldBe("flight/TIA902");
    }
}
