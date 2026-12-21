using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A failure in a test the PR does not touch is filed at once, from its first occurrence, as an investigation (PIL716): an issue of
/// priority high carrying the run, the test, its assertion message and the PRs it hit, a flight for it, and a For-you card. One
/// investigation per signature; a later occurrence comments on that issue. Nothing calls it chance. Run against the in-memory node
/// state and the fake GitHub; the live node's own run is the controller's.
/// </summary>
public sealed class FailureInvestigationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Test = "Pilot.Node.Tests.NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing";
    private const string Message = "(503, No answer within 10s) should be (409,";

    private static string Log(string test = Test) => $"""
        [xUnit.net 00:00:41.52]     {test} [FAIL]
        [xUnit.net 00:00:41.52]       Shouldly.ShouldAssertException : {Message} "a refused start says why")
          Failed {test} [10 s]
          Error Message:
           Shouldly.ShouldAssertException : {Message} "a refused start says why")
          Stack Trace:
             at {test}() in /_/src/Pilot.Node.Tests/NodePlanetaryTests.cs:line 88
        """;

    private readonly NodeState _state = new(new InMemoryJournal(), TimeProvider.System);
    private readonly FakeGitHub _github = new();
    private readonly List<CommandRequest> _flights = [];
    private readonly FailureInvestigations _failures;

    public FailureInvestigationTests()
    {
        _failures = new FailureInvestigations(_state, _github, new FailureLedger(), TimeProvider.System)
        {
            CreateFlight = (command, _) =>
            {
                _flights.Add(command);
                return Task.FromResult(new CommandResult { Seq = 0, Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = true, Made = $"TIA{900 + _flights.Count}" });
            },
        };
    }

    private PrChecks Checks() => new(_state, _github, TimeProvider.System) { Investigations = _failures };

    private void Flight(string code, int pr, string[]? armed = null)
    {
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = "tianwen", RepoPath = "/r/tianwen", Issue = int.Parse(code[3..], System.Globalization.CultureInfo.InvariantCulture), Branch = $"flight/{code.ToLowerInvariant()}",
            Worktree = "/r/plane", Base = "origin/main", State = FlightState.Flying, CreatedAt = DateTimeOffset.UtcNow,
            PullRequest = pr, PullRequestUrl = $"https://github.com/x/tianwen/pull/{pr}", MergeWhenGreen = armed,
        });
        _state.PutLeg(new LegRow { Flight = code, Name = "a", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Done });
    }

    private static string Head(char c) => new(c, 40);

    // The base's latest run failed the same test, the evidence that it is not the PR's own, unless the test says otherwise.
    private void FailedRun(int pr, bool queue, long id, string? log = null)
    {
        _github.FailedRuns[(pr, queue)] = new FailedRun(id, $"https://github.com/x/tianwen/actions/runs/{id}", ["build"], log ?? Log());
        _github.BaseAnswer = new BaseRun(9000, false, log ?? Log());
    }

    private void QueueRemoval(string head, string reason = "FAILED_CHECKS") =>
        _github.Queue = GhAnswers.MergeQueue("dropped", head, removedAt: DateTimeOffset.UtcNow.AddSeconds(-5), removedReason: reason);

    private (string Repo, string Title, string? Body) OneIssue() => _github.IssuesCreated.ShouldHaveSingleItem();

    private void OneInvestigation(string pr, long run)
    {
        var (repo, title, body) = OneIssue();
        repo.ShouldBe("/r/tianwen");
        title.ShouldContain("NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing");
        title.ShouldContain("cause unknown");
        title.ShouldNotContain("intermittent");
        body.ShouldNotBeNull().ShouldContain($"run {run}");
        body.ShouldContain(Test);
        body.ShouldContain(Message);
        body.ShouldContain(pr);
        _github.PrioritySets.ShouldHaveSingleItem().ShouldBe((1, IssuePriority.High));
        // The node's own write is noted, so the investigation's flight reads its Priority again at the next prime (#1403).
        _state.PriorityWrites("/r/tianwen", 1).ShouldBe(1);
        var flight = _flights.ShouldHaveSingleItem();
        (flight.Verb, flight.Target, flight.Args.ShouldNotBeNull()[0]).ShouldBe((Verbs.CreateFlight, "repo//r/tianwen", "1"));
        var card = _state.Cards().Where(c => c.Kind == FailureInvestigations.CardKind).ShouldHaveSingleItem();
        (card.Bin, card.Subject).ShouldBe((CardBin.ForYou, "flight/TIA901"));
        card.Title.ShouldContain("NodePlanetaryTests.ARefusedStartSaysWhyAndHoldsNothing");
        card.Title.ShouldContain("TIA901");
        card.Detail.ShouldNotBeNull().ShouldContain($"run {run}");
        card.Detail.ShouldContain(Message);
    }

    private static readonly ForceCancelledJob Forced = new("slow (windows-latest, m-to-z)", "Test (slow)",
        DateTimeOffset.Parse("2026-12-20T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse("2026-12-20T10:30:00Z", System.Globalization.CultureInfo.InvariantCulture));

    // The #1986 shape: the only log is the gate's exit 1, so no test and no error is named; the job was force-cancelled.
    private void ForceCancelledRun(int pr, bool queue, long id) =>
        _github.FailedRuns[(pr, queue)] = new FailedRun(id, $"https://github.com/x/tianwen/actions/runs/{id}", ["gate"], "gate\tRun\tslow: cancelled\nProcess completed with exit code 1.", "v2 (.NET)")
        {
            ForceCancelled = [Forced],
        };

    [Fact]
    public async Task AForceCancelledJobIsFiledAsACiFaultWithNoBaseRunAndNoNothingWasFiledLine()
    {
        Flight("TIA72", 72, armed: [Head('b'), "squash"]);
        _github.PrFiles[72] = ["README.md"];
        _github.Pr = GhAnswers.PullRequestByBranch(number: 72, head: Head('b'), url: "https://github.com/x/tianwen/pull/72");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", "https://github.com/x/tianwen/actions/runs/5050");
        ForceCancelledRun(72, queue: false, id: 5050);
        var said = new StringWriter();
        _failures.Error = said;

        await Checks().LookAsync(Ct);

        var (_, title, body) = OneIssue();
        title.ShouldContain("v2 (.NET) / slow (windows-latest, m-to-z) force-cancelled");
        title.ShouldContain("CI fault");
        body.ShouldNotBeNull().ShouldContain("run 5050");
        body.ShouldContain("Test (slow)");
        body.ShouldContain("10:00:00 UTC");
        body.ShouldContain("10:30:00 UTC");
        body.ShouldContain("after 30 minutes");
        body.ShouldContain("GitHub kept no log");
        body.ShouldContain("a rerun that passes does not settle it");
        body.ShouldNotContain("does not touch");
        var card = _state.Cards().Where(c => c.Kind == FailureInvestigations.CardKind).ShouldHaveSingleItem();
        (card.Bin, card.Subject).ShouldBe((CardBin.ForYou, "flight/TIA901"));
        card.Title.ShouldContain("CI fault");
        card.Title.ShouldNotContain("does not touch");
        card.Title.Length.ShouldBeLessThanOrEqualTo(LegFailure.ClipAt);
        card.Detail.ShouldNotBeNull().ShouldContain("a rerun that passes does not settle it");
        said.ToString().ShouldNotContain("nothing was filed");
        _failures.Ledger.All().ShouldHaveSingleItem().Signature.ShouldBe("ci-fault: v2 (.NET) / slow (windows-latest, m-to-z) force-cancelled");
    }

    [Fact]
    public async Task ASecondForceCancelOnAnotherPrCommentsOnTheSameIssue()
    {
        Flight("TIA71", 71);
        _github.PrFiles[71] = ["a.cs"];
        ForceCancelledRun(71, queue: true, id: 5051);
        QueueRemoval(Head('a'));
        await Checks().LookAsync(Ct);

        Flight("TIA74", 74, armed: [Head('d'), "squash"]);
        _github.Queue = null;
        _github.Pr = GhAnswers.PullRequestByBranch(number: 74, head: Head('d'), url: "https://github.com/x/tianwen/pull/74");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", null);
        _github.PrFiles[74] = ["b.cs"];
        ForceCancelledRun(74, queue: false, id: 5052);
        await Checks().LookAsync(Ct);

        _github.IssuesCreated.ShouldHaveSingleItem();
        _flights.ShouldHaveSingleItem();
        var comment = _github.IssueComments.ShouldHaveSingleItem();
        comment.Body.ShouldContain("tianwen#74 (TIA74)");
        comment.Body.ShouldContain("was cancelled while its step");
        comment.Body.ShouldNotContain("Assertion message");
    }

    [Fact]
    public async Task ARunACancelledByANewerPushFilesNothingAndALogThatNamesNothingStillFilesNothing()
    {
        Flight("TIA72", 72, armed: [Head('b'), "squash"]);
        _github.PrFiles[72] = ["README.md"];
        _github.Pr = GhAnswers.PullRequestByBranch(number: 72, head: Head('b'), url: "https://github.com/x/tianwen/pull/72");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", "https://github.com/x/tianwen/actions/runs/5053");
        // A superseded cancel reads as no force-cancelled job; the log names nothing.
        _github.FailedRuns[(72, false)] = new FailedRun(5053, "https://github.com/x/tianwen/actions/runs/5053", ["gate"], "gate\tRun\tslow: cancelled\nProcess completed with exit code 1.", "v2 (.NET)");
        var said = new StringWriter();
        _failures.Error = said;

        await Checks().LookAsync(Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == FailureInvestigations.CardKind);
        said.ToString().ShouldContain("names no failed test");
    }

    [Fact]
    public async Task AFirstFailureInATestThePrDoesNotTouchIsFiledAsOneInvestigationWithItsFlightAndCard()
    {
        // The merge queue took the PR out on its queue run's failed test: the whole investigation, from the first occurrence.
        Flight("TIA71", 71);
        _github.PrFiles[71] = ["src/Pilot.Node/Flights/PrChecks.cs"];
        FailedRun(71, queue: true, id: 5001);
        QueueRemoval(Head('a'));

        await Checks().LookAsync(Ct);

        OneInvestigation("tianwen#71 (TIA71)", 5001);
        _state.Cards().ShouldContain(c => c.Kind == FailureInvestigations.CardKind && c.Bin == CardBin.ForYou);
        var record = _failures.Ledger.All().ShouldHaveSingleItem();
        (record.Where, record.Pr, record.Flight, record.RunId, record.Test, record.Investigation, record.Issue).ShouldBe((FailureWhere.Queue, 71, "TIA71", 5001L, Test, "TIA901", 1));

        // The next looks add nothing: the removal is read once.
        await Checks().LookAsync(Ct);
        _github.IssuesCreated.Count.ShouldBe(1);
        _flights.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFailureInAPrsOwnChecksIsFiledTheSameWay()
    {
        Flight("TIA72", 72, armed: [Head('b'), "squash"]);
        _github.PrFiles[72] = ["README.md"];
        _github.Pr = GhAnswers.PullRequestByBranch(number: 72, head: Head('b'), url: "https://github.com/x/tianwen/pull/72");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", "https://github.com/x/tianwen/actions/runs/5002");
        FailedRun(72, queue: false, id: 5002);

        await Checks().LookAsync(Ct);

        OneInvestigation("tianwen#72 (TIA72)", 5002);
        _failures.Ledger.All().ShouldHaveSingleItem().Where.ShouldBe(FailureWhere.Ci);
    }

    [Fact]
    public async Task AFailureInALegsCheckIsFiledTheSameWay()
    {
        // Before the flight has a PR: the changed files are the plane's, given by the caller.
        var site = new FailureSite("tianwen", "/r/tianwen", null, "TIA73", Head('c'), FailureWhere.LegCheck);

        await _failures.LookAtCheckAsync(site, Log(), () => Task.FromResult<string[]>(["src/Pilot.Node/Flights/PrChecks.cs"]), Ct);

        var (_, _, body) = OneIssue();
        body.ShouldNotBeNull().ShouldContain(Test);
        body.ShouldContain(Message);
        body.ShouldContain("TIA73");
        _github.PrioritySets.ShouldHaveSingleItem().Level.ShouldBe(IssuePriority.High);
        _flights.ShouldHaveSingleItem();
        _state.Cards().Where(c => c.Kind == FailureInvestigations.CardKind).ShouldHaveSingleItem().Bin.ShouldBe(CardBin.ForYou);
        _failures.Ledger.All().ShouldHaveSingleItem().Where.ShouldBe(FailureWhere.LegCheck);
    }

    [Fact]
    public async Task ASecondOccurrenceOfTheSameSignatureInAnotherPrCommentsItsRunAndPrOnTheSameIssue()
    {
        Flight("TIA71", 71);
        _github.PrFiles[71] = ["a.cs"];
        _github.PrFiles[74] = ["b.cs"];
        FailedRun(71, queue: true, id: 5001);
        QueueRemoval(Head('a'));
        await Checks().LookAsync(Ct);
        _github.IssueComments.ShouldBeEmpty();

        // Another PR, another run, the same test with another timing in its message.
        Flight("TIA74", 74, armed: [Head('d'), "squash"]);
        _github.Queue = null;
        _github.Pr = GhAnswers.PullRequestByBranch(number: 74, head: Head('d'), url: "https://github.com/x/tianwen/pull/74");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", null);
        FailedRun(74, queue: false, id: 5003, Log().Replace("10s", "12s"));
        await Checks().LookAsync(Ct);

        _github.IssuesCreated.Count.ShouldBe(1);
        _flights.Count.ShouldBe(1);
        _state.Cards().Count(c => c.Kind == FailureInvestigations.CardKind).ShouldBe(1);
        var (number, comment) = _github.IssueComments.ShouldHaveSingleItem();
        number.ShouldBe(1);
        comment.ShouldContain("run 5003");
        comment.ShouldContain("tianwen#74 (TIA74)");
        _failures.Ledger.All().Select(r => (r.Pr, r.Issue, r.Investigation)).ShouldBe([(71, 1, "TIA901"), (74, 1, "TIA901")]);
    }

    // --log-failed of a run with two failed jobs: another test fails in the ubuntu job, the test of interest only in the windows one,
    // where a skipped test follows it (#931); the gate job fails on neither.
    private static string TwoJobs()
    {
        const string other = "Pilot.Node.Tests.JobTests3.AWorkerIdleWhileItsJobRunsIsNotNudged";
        static string Gh(string job, string[] lines) => string.Join('\n', lines.Select(l => $"{job}\tTest\t2026-11-09T09:00:00.0000000Z{l}"));
        return Gh("test (ubuntu-latest)",
            [$" [xUnit.net 00:00:41.52]     {other} [FAIL]", " [xUnit.net 00:00:41.52]       Shouldly.ShouldAssertException : nudged", $"   Passed {Test} [3 ms]"])
            + "\n" + Gh("test (windows-latest)",
            [$" [xUnit.net 00:00:41.52]     {Test} [FAIL]", $" [xUnit.net 00:00:41.52]       Shouldly.ShouldAssertException : {Message} \"a refused start says why\")",
             $"   Failed {Test} [10 s]", "   Error Message:", $"    Shouldly.ShouldAssertException : {Message} \"a refused start says why\")",
             "   Stack Trace:", $"      at {Test}() in /_/x.cs:line 88", "",
             "   Skipped Pilot.Node.Tests.StreamLiveTests.ATurnStreamsItsWordsAndEnds [1 ms]", "   Error Message:", "    Starts the real claude: set PILOT_LIVE_CLAUDE=1 to run it."]);
    }

    [Fact]
    public async Task AnIssuesSeenNamesOnlyTheJobsTheTestFailedInAndTheMessageIsItsOwn()
    {
        Flight("TIA71", 71);
        _github.PrFiles[71] = ["a.cs"];
        _github.FailedRuns[(71, true)] = new FailedRun(5001, "https://github.com/x/tianwen/actions/runs/5001", ["test (ubuntu-latest)", "test (windows-latest)", "gate"], TwoJobs());
        _github.BaseAnswer = new BaseRun(9000, false, TwoJobs());
        QueueRemoval(Head('a'));

        await Checks().LookAsync(Ct);

        var body = _github.IssuesCreated.Single(i => i.Title.Contains("NodePlanetaryTests")).Body.ShouldNotBeNull();
        body.ShouldContain("in test (windows-latest)");
        body.ShouldNotContain("ubuntu");
        body.ShouldNotContain("gate");
        body.ShouldContain(Message);
        body.ShouldNotContain("PILOT_LIVE_CLAUDE");
        _github.IssuesCreated.Single(i => i.Title.Contains("JobTests3")).Body.ShouldNotBeNull().ShouldContain("in test (ubuntu-latest)");

        // A later occurrence in another PR, failing in the ubuntu job only, comments that job alone.
        Flight("TIA74", 74, armed: [Head('d'), "squash"]);
        _github.Queue = null;
        _github.Pr = GhAnswers.PullRequestByBranch(number: 74, head: Head('d'), url: "https://github.com/x/tianwen/pull/74");
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 1, 2, "build", null);
        _github.PrFiles[74] = ["b.cs"];
        _github.FailedRuns[(74, false)] = new FailedRun(5003, "https://github.com/x/tianwen/actions/runs/5003", ["test (ubuntu-latest)", "gate"],
            Log().Replace("[xUnit.net 00:00:41.52]     ", "test (ubuntu-latest)\tTest\t2026-11-09T09:00:00.0000000Z [xUnit.net 00:00:41.52]     "));
        _github.BaseAnswer = new BaseRun(9001, false, Log());
        await Checks().LookAsync(Ct);

        _github.IssueComments.ShouldContain(c => c.Body.Contains("run 5003") && c.Body.Contains("in test (ubuntu-latest)") && !c.Body.Contains("gate") && !c.Body.Contains("windows"));
    }

    // PIL1325's PR #1328: five tests of one fixture class failed, all of code the PR changed, with main green (#1335).
    private static string MergeFixtureLog(int only = 0, string cls = "MergeFixtureCardTests", int count = 5)
    {
        var lines = new List<string>();
        foreach (var n in Enumerable.Range(1, count).Where(n => only == 0 || n == only))
        {
            var t = $"Pilot.Node.Tests.{cls}.ACardsMergeChoiceIsPending{n}";
            lines.Add($"  Failed {t} [10 ms]");
            lines.Add("  Error Message:");
            lines.Add($"   Shouldly.ShouldAssertException : card.Merge.Status should be pending but was unavailable ({n})");
            lines.Add("  Stack Trace:");
            lines.Add($"     at {t}() in /_/src/Pilot.Node.Tests/MergeFixtureCardTests.cs:line {10 * n}");
        }
        return string.Join('\n', lines);
    }

    private static FailureSite PilSite(int pr) => new("tianwen", "/r/tianwen", pr, $"TIA{pr}", Head('k'), FailureWhere.Ci);

    private void PilShape(int pr)
    {
        Flight($"TIA{pr}", pr);
        _github.PrFiles[pr] = ["src/Pilot.Node/Flights/LegCommander.Merge.cs", "src/Pilot.Node/ChoiceAvailability.cs"];
        _github.FailedRuns[(pr, false)] = new FailedRun(7001, "https://github.com/x/tianwen/actions/runs/7001", ["build"], MergeFixtureLog());
    }

    [Fact]
    public async Task FiveTestsOfAFixtureThePrChangedWhileTheBaseIsGreenAreThePrsOwnAndFileNothing()
    {
        PilShape(81);
        _github.BaseAnswer = new BaseRun(9000, true, "");

        var look = await _failures.LookAtRunAsync(PilSite(81), mergeGroup: false, Ct);

        look.Read.ShouldBeTrue();
        look.Untouched.ShouldBeEmpty();
        _github.BaseAsked.ShouldBe("main");
        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
        _failures.Ledger.All().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == FailureInvestigations.CardKind);
    }

    // pilot #1217: tianwen PR #2255's run, cut down (FailureSignatureTests.LongMtpLog). The base's run failed the same way, which stood as
    // proof that the failure was not the PR's.
    private void TianwenPr2255(string log)
    {
        Flight("TIA2255", 2255);
        _github.PrFiles[2255] = ["src/TianWen.Lib/Imaging/StarRemoval/CoreStars.cs", "src/TianWen.Lib.Tests/CoreStarsTests.cs"];
        FailedRun(2255, false, 44548948042, log);
    }

    [Fact]
    public async Task AFailureWhoseAssertionNamesAFileThePrChangesIsThePrsOwnThoughTheBaseFailedItToo()
    {
        TianwenPr2255(FailureSignatureTests.LongMtpLog());

        var look = await _failures.LookAtRunAsync(PilSite(2255), mergeGroup: false, Ct);

        look.Read.ShouldBeTrue();
        look.Own.ShouldBe([FailureSignatureTests.NobodySorts]);
        look.Untouched.ShouldBeEmpty();
        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
        _failures.Ledger.All().ShouldBeEmpty();
    }

    [Fact]
    public async Task ALogThatNamesNoTestAndNoErrorPastAStepsExitCodeFilesNothingAndSaysItCouldNotBeRead()
    {
        TianwenPr2255(FailureSignatureTests.LongMtpLog()[^20_000..]);
        var said = new StringWriter();
        _failures.Error = said;

        var look = await _failures.LookAtRunAsync(PilSite(2255), mergeGroup: false, Ct);

        look.Read.ShouldBeFalse();
        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
        said.ToString().ShouldContain("tianwen #2255: the failed run's log names no failed test and no error past a step's exit code, so it could not be read");
    }

    /// <summary>
    /// pilot #1258: PR #1255 changed the notifications page and its Dismiss, and a GUI capture row of that page failed. Its display name
    /// has no class, so no changed file could match it, and it was filed as another's failure with the base's run as proof.
    /// </summary>
    [Fact]
    public async Task ATestNamedWithNoClassIsNeverFiledAsAnothersAndSaysWhy()
    {
        const string row = "notifications | long | 500 wide | DPI 1.5 | 500 high(page: \"notifications\", state: \"long\", width: 500, dpi: 1.5, height: 500)";
        var log = $"""
              Failed {row} [15 ms]
              Error Message:
               notifications | long | 500 wide | DPI 1.5 | 500 high [1 faults] outside: 'Dismiss' (412.5,414.9 81.1x27.3) reaches past its scroll (91.5,324.3 396.5x163.7)
              Stack Trace:
                 at Pilot.Gui.Tests.TextOverlapTests.NoTextOverlaps(String page) in /_/src/Pilot.Gui.Tests/TextOverlapTests.cs:line 40
            """;
        Flight("TIA1255", 1255);
        _github.PrFiles[1255] = ["src/Pilot.Ui/NotificationsHost.cs", "src/Pilot.Ui/PilotChrome.cs"];
        FailedRun(1255, false, 44986609996, log);
        var said = new StringWriter();
        _failures.Error = said;

        var look = await _failures.LookAtRunAsync(PilSite(1255), mergeGroup: false, Ct);

        look.Read.ShouldBeTrue();
        look.Untouched.ShouldBeEmpty();
        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
        said.ToString().ShouldContain("named with no class, so whose it is cannot be told and nothing was filed for it");
    }

    [Fact]
    public async Task AMixedRunFilesTheBaseConfirmedFailureAndReportsTheOneTheBasePassedAsOwn()
    {
        const string own = "Pilot.Node.Tests.TheFlightsOwnTests.ThePrsOwnTestFails";
        Flight("TIA83", 83);
        _github.PrFiles[83] = ["src/Pilot.Node/Flights/PrChecks.cs"];
        _github.FailedRuns[(83, false)] = new FailedRun(7003, "https://github.com/x/tianwen/actions/runs/7003", ["build"], Log() + "\n" + Log(own));
        _github.BaseAnswer = new BaseRun(9000, false, Log());

        var look = await _failures.LookAtRunAsync(PilSite(83), mergeGroup: false, Ct);

        look.Read.ShouldBeTrue();
        look.Untouched.ShouldHaveSingleItem().Test.ShouldBe(Test);
        look.Own.ShouldBe([own]);
        OneIssue().Title.ShouldContain("NodePlanetaryTests");
    }

    [Fact]
    public async Task ATestThePrTouchesLandsInOwnBesideABaseConfirmedOne()
    {
        const string own = "Pilot.Node.Tests.TheFlightsOwnTests.ThePrsOwnTestFails";
        Flight("TIA84", 84);
        _github.PrFiles[84] = ["src/Pilot.Node.Tests/TheFlightsOwnTests.cs"];
        _github.FailedRuns[(84, false)] = new FailedRun(7004, "https://github.com/x/tianwen/actions/runs/7004", ["build"], Log() + "\n" + Log(own));
        _github.BaseAnswer = new BaseRun(9000, false, Log());

        var look = await _failures.LookAtRunAsync(PilSite(84), mergeGroup: false, Ct);

        look.Untouched.ShouldHaveSingleItem().Test.ShouldBe(Test);
        look.Own.ShouldBe([own]);
    }

    [Fact]
    public async Task TheSameFiveFailingOnTheBaseToo()
    {
        PilShape(82);
        _github.BaseAnswer = new BaseRun(9000, false, MergeFixtureLog());

        var look = await _failures.LookAtRunAsync(PilSite(82), mergeGroup: false, Ct);

        look.Read.ShouldBeTrue();
        // One cause for the class: one finding, one issue, one flight, one card; every test's signature kept under it.
        look.Untouched.ShouldHaveSingleItem();
        var (_, title, body) = OneIssue();
        title.ShouldBe("MergeFixtureCardTests: 5 tests failed in the PR's checks, cause unknown");
        foreach (var n in Enumerable.Range(1, 5))
        {
            body.ShouldNotBeNull().ShouldContain($"MergeFixtureCardTests.ACardsMergeChoiceIsPending{n}: ");
            _failures.Ledger.InvestigationOf("tianwen", $"test:Pilot.Node.Tests.MergeFixtureCardTests.ACardsMergeChoiceIsPending{n}").ShouldNotBeNull().Issue.ShouldBe(1);
        }
        _flights.ShouldHaveSingleItem();
        var card = _state.Cards().Where(c => c.Kind == FailureInvestigations.CardKind).ShouldHaveSingleItem();
        card.Title.ShouldContain("MergeFixtureCardTests");
        card.Title.ShouldContain("5");
        card.Title.Length.ShouldBeLessThanOrEqualTo(70);
        _failures.Ledger.All().Length.ShouldBe(5);
    }

    [Fact]
    public async Task ALongClassNameAndBigNumbersKeepTheGroupCardTitleUnder70Characters()
    {
        var cls = "AVeryLongFixtureClassNameForTheMergeChoiceAvailabilityCardTests";
        Flight("TIA12345", 12345);
        _github.PrFiles[12345] = ["src/Pilot.Node/Flights/LegCommander.Merge.cs"];
        _github.FailedRuns[(12345, false)] = new FailedRun(7101, "https://github.com/x/tianwen/actions/runs/7101", ["build"], MergeFixtureLog(0, cls, 12));
        _github.BaseAnswer = new BaseRun(9000, false, MergeFixtureLog(0, cls, 12));

        await _failures.LookAtRunAsync(PilSite(12345), mergeGroup: false, Ct);

        var card = _state.Cards().Where(c => c.Kind == FailureInvestigations.CardKind).ShouldHaveSingleItem();
        card.Title.Length.ShouldBeLessThanOrEqualTo(70);
        card.Title.ShouldContain("12 tests");
        card.Title.ShouldContain("investigates");
    }

    [Fact]
    public async Task ALaterRunInAnotherPrFailingADifferentTestOfTheClassCommentsOnTheSameIssue()
    {
        PilShape(87);
        _github.BaseAnswer = new BaseRun(9000, false, MergeFixtureLog());
        await _failures.LookAtRunAsync(PilSite(87), mergeGroup: false, Ct);

        PilShape(88);
        _github.FailedRuns[(88, false)] = new FailedRun(7002, "https://github.com/x/tianwen/actions/runs/7002", ["build"], MergeFixtureLog(3));
        _github.BaseAnswer = null;
        var look = await _failures.LookAtRunAsync(PilSite(88), mergeGroup: false, Ct);

        look.Untouched.ShouldHaveSingleItem().Issue.ShouldBe(1);
        _github.IssuesCreated.ShouldHaveSingleItem();
        _flights.ShouldHaveSingleItem();
        var (number, body) = _github.IssueComments.ShouldHaveSingleItem();
        number.ShouldBe(1);
        body.ShouldContain("ACardsMergeChoiceIsPending3");
    }

    [Fact]
    public async Task ATestTheLedgerHasNeverSeenFilesItsOwnEvenWhenItsClassHasAnInvestigation()
    {
        PilShape(89);
        _github.FailedRuns[(89, false)] = new FailedRun(7003, "https://github.com/x/tianwen/actions/runs/7003", ["build"], MergeFixtureLog(1));
        _github.BaseAnswer = new BaseRun(9000, false, MergeFixtureLog());
        await _failures.LookAtRunAsync(PilSite(89), mergeGroup: false, Ct);

        PilShape(90);
        _github.FailedRuns[(90, false)] = new FailedRun(7004, "https://github.com/x/tianwen/actions/runs/7004", ["build"], MergeFixtureLog(5));
        await _failures.LookAtRunAsync(PilSite(90), mergeGroup: false, Ct);

        _github.IssuesCreated.Count.ShouldBe(2);
        _github.IssueComments.ShouldBeEmpty();
    }

    [Fact]
    public async Task MoreThanFiveTestsOfOneClassAreOneInvestigationNamingThemAll()
    {
        PilShape(92);
        var log = MergeFixtureLog(0, "MergeFixtureCardTests", 8);
        _github.FailedRuns[(92, false)] = new FailedRun(7006, "https://github.com/x/tianwen/actions/runs/7006", ["build"], log);
        _github.BaseAnswer = new BaseRun(9000, false, log);

        var look = await _failures.LookAtRunAsync(PilSite(92), mergeGroup: false, Ct);

        look.Untouched.ShouldHaveSingleItem();
        var (_, title, body) = OneIssue();
        title.ShouldContain("8 tests");
        foreach (var n in Enumerable.Range(1, 8))
        {
            body.ShouldNotBeNull().ShouldContain($"ACardsMergeChoiceIsPending{n}: ");
        }
        _flights.ShouldHaveSingleItem();
        _failures.Ledger.All().Length.ShouldBe(8);
    }

    [Fact]
    public async Task SixFailingClassesInOneRunFileFiveInvestigations()
    {
        PilShape(93);
        var log = string.Join('\n', Enumerable.Range(1, 6).Select(i => MergeFixtureLog(1, $"Fixture{i}Tests")));
        _github.FailedRuns[(93, false)] = new FailedRun(7007, "https://github.com/x/tianwen/actions/runs/7007", ["build"], log);
        _github.BaseAnswer = new BaseRun(9000, false, log);

        var look = await _failures.LookAtRunAsync(PilSite(93), mergeGroup: false, Ct);

        look.Untouched.Count.ShouldBe(5);
        _github.IssuesCreated.Count.ShouldBe(5);
        _flights.Count.ShouldBe(5);
    }

    [Fact]
    public async Task TwoFailingClassesInOneRunFileTwoInvestigations()
    {
        PilShape(91);
        var log = MergeFixtureLog() + "\n" + MergeFixtureLog(2, "OtherFixtureTests");
        _github.FailedRuns[(91, false)] = new FailedRun(7005, "https://github.com/x/tianwen/actions/runs/7005", ["build"], log);
        _github.BaseAnswer = new BaseRun(9000, false, log);

        var look = await _failures.LookAtRunAsync(PilSite(91), mergeGroup: false, Ct);

        look.Untouched.Count.ShouldBe(2);
        _github.IssuesCreated.Count.ShouldBe(2);
        _flights.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AFailureTheBasesRedRunDoesNotNameIsThePrsOwn()
    {
        PilShape(83);
        _github.BaseAnswer = new BaseRun(9000, false, Log());

        (await _failures.LookAtRunAsync(PilSite(83), mergeGroup: false, Ct)).Untouched.ShouldBeEmpty();

        _github.IssuesCreated.ShouldBeEmpty();
    }

    [Fact]
    public async Task ABaseThatCannotBeReadFilesNothingAndSaysSo()
    {
        PilShape(84);
        _github.BaseAnswer = null;
        var error = new StringWriter();
        _failures.Error = error;

        var look = await _failures.LookAtRunAsync(PilSite(84), mergeGroup: false, Ct);

        look.ShouldBe(FailureLook.Nothing);
        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
        error.ToString().ShouldContain("base branch's run could not be read");
    }

    [Fact]
    public async Task AFailureTheLedgerHoldsFromAnotherPrNeedsNoBaseRun()
    {
        PilShape(85);
        _github.BaseAnswer = new BaseRun(9000, false, MergeFixtureLog());
        await _failures.LookAtRunAsync(PilSite(85), mergeGroup: false, Ct);
        _github.IssuesCreated.Count.ShouldBe(1);

        PilShape(86);
        _github.BaseAnswer = null;
        var look = await _failures.LookAtRunAsync(PilSite(86), mergeGroup: false, Ct);

        look.Untouched.ShouldHaveSingleItem();
        _github.IssuesCreated.Count.ShouldBe(1);
    }

    [Fact]
    public async Task AFailureInATestFileThePrChangesFilesNothing()
    {
        Flight("TIA75", 75);
        _github.PrFiles[75] = ["src/Pilot.Node.Tests/NodePlanetaryTests.cs"];
        FailedRun(75, queue: true, id: 5004);
        QueueRemoval(Head('e'));

        await Checks().LookAsync(Ct);

        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
        _failures.Ledger.All().ShouldBeEmpty();
        _state.Cards().ShouldNotContain(c => c.Kind == FailureInvestigations.CardKind);
    }

    [Fact]
    public async Task AFailureReadThatFailsFilesNothingAndStopsNoLook()
    {
        Flight("TIA76", 76);
        _github.PrFiles[76] = ["a.cs"];
        FailedRun(76, queue: true, id: 5005);
        _github.FailedRunFails = true;
        QueueRemoval(Head('f'));

        // The run cannot be read: nothing is filed, and the look still cards the removal as it did.
        await Checks().LookAsync(Ct);
        _github.IssuesCreated.ShouldBeEmpty();
        _state.Cards().ShouldContain(c => c.Kind == PrChecks.QueueDropped);

        // The PR's files cannot be read: not known to be another's test, so nothing is filed.
        _github.FailedRunFails = false;
        _github.PrFilesFail.Add(76);
        await _failures.LookAtRunAsync(new FailureSite("tianwen", "/r/tianwen", 76, "TIA76", Head('f'), FailureWhere.Ci), mergeGroup: true, Ct);
        _github.IssuesCreated.ShouldBeEmpty();
        _flights.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARefusedIssueFilesNothingAndIsTriedAgainAtTheNextLook()
    {
        _github.CreateIssueFails = "offline";
        var site = new FailureSite("tianwen", "/r/tianwen", 77, "TIA77", Head('g'), FailureWhere.Queue);
        FailedRun(77, queue: true, id: 5006);
        _github.PrFiles[77] = ["a.cs"];

        await _failures.LookAtRunAsync(site, mergeGroup: true, Ct);
        _failures.Ledger.All().ShouldBeEmpty();
        _flights.ShouldBeEmpty();

        _github.CreateIssueFails = null;
        await _failures.LookAtRunAsync(site, mergeGroup: true, Ct);
        _github.IssuesCreated.Count.ShouldBe(1);
        _flights.Count.ShouldBe(1);
    }

    [Fact]
    public async Task ABuildTheOnesOwnPrBrokeIsNoInvestigation()
    {
        var site = new FailureSite("tianwen", "/r/tianwen", 78, "TIA78", Head('h'), FailureWhere.Ci);

        await _failures.LookAtCheckAsync(site, "src/A.cs(10,5): error CS0234: The namespace 'Diagnostics' does not exist", () => Task.FromResult<string[]>([]), Ct);

        _github.IssuesCreated.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFailureWithNoTestInItIsFiledByItsNormalisedErrorLine()
    {
        var site = new FailureSite("tianwen", "/r/tianwen", 79, "TIA79", Head('i'), FailureWhere.Ci);
        var log = "##[error]fatal: unable to access 'https://github.com/x/y/': Could not resolve host after 3 tries";

        _github.BaseAnswer = new BaseRun(9000, false, log);
        await _failures.LookAtCheckAsync(site, log, () => Task.FromResult<string[]>(["a.cs"]), Ct);
        await _failures.LookAtCheckAsync(site with { Pr = 80, Flight = "TIA80", Head = Head('j') }, log.Replace("3 tries", "9 tries"), () => Task.FromResult<string[]>(["b.cs"]), Ct);

        _github.IssuesCreated.Count.ShouldBe(1);
        _github.IssueComments.ShouldHaveSingleItem();
    }

    [Fact]
    public void TheLedgerIsKeptAcrossARestart()
    {
        var file = Path.Combine(Path.GetTempPath(), "failures-" + Guid.NewGuid().ToString("N")[..8], "failures.json");
        try
        {
            var record = new FailureRecord("tianwen", 71, "TIA71", Head('a'), FailureWhere.Queue, 5001, Test, "No answer within 10s", "test:" + Test, "TIA901", 1, DateTimeOffset.Parse("2026-11-05T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
            new FailureLedger(file).Add(record);

            var again = new FailureLedger(file);
            again.All().ShouldBe([record]);
            again.InvestigationOf("TIANWEN", "test:" + Test).ShouldBe(record);
            again.Has("tianwen", 71, "TIA71", Head('a'), FailureWhere.Queue, "test:" + Test).ShouldBeTrue();
        }
        finally
        {
            TestDirs.DeleteTree(Path.GetDirectoryName(file).ShouldNotBeNull());
        }
    }

    [Fact]
    [Trait("Category", "Invariant")]
    public void NoCardOrLineTheNodeWritesCallsAFailureAFlakeOrByChance()
    {
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Pilot.slnx")) && !File.Exists(Path.Combine(root, "src", "Pilot.slnx")))
        {
            root = Path.GetDirectoryName(root);
        }
        root.ShouldNotBeNull();
        var node = Path.Combine(File.Exists(Path.Combine(root, "Pilot.slnx")) ? root : Path.Combine(root, "src"), "Pilot.Node");
        var wording = new Regex(@"\bflak(?:e|es|y|iness)\b|by chance", RegexOptions.IgnoreCase);
        var found = Directory.EnumerateFiles(node, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: Path.GetFileName(f), Line: i + 1, Text: line.Trim())))
            // The words a person reads are in string literals; a comment may name the history of a test.
            .Where(l => !l.Text.StartsWith("//", StringComparison.Ordinal) && l.Text.Contains('"') && wording.IsMatch(l.Text))
            .Select(l => $"{l.File}:{l.Line}: {l.Text}")
            .ToList();

        found.ShouldBeEmpty(string.Join('\n', found));
    }
}
