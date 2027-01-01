using System.Collections.Concurrent;
using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Reviews applied by the node, and phase 3's done-when: two flights, one connected to the other, flown and landed by
/// the node's own machinery (fresh workers, the review, the cards) with no per-flight pilot session anywhere.
/// </summary>
public abstract class ReviewTestsBase : IDisposable
{
    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected readonly string _root = Path.Combine(Path.GetTempPath(), "p2r-" + Guid.NewGuid().ToString("N")[..8]);
    private protected readonly NodeState _state;
    private protected readonly FakeWorkers _workers = new();
    private protected readonly FakeGitHub _github = new();
    private protected readonly FakeChecks _checks = new();
    private protected readonly FlightCommander _flights;
    private protected readonly LegCommander _legs;

    /// <summary>The commander's clock: the system's, moved on by what a test advances it (the outside review's reset, PIL1283).</summary>
    private protected readonly ShiftedClock _clock = new();

    /// <summary>The git every commander of the test runs: <see cref="FakeRepoGit"/>, or <see cref="GitCli"/> for a class that is about git itself.</summary>
    private protected readonly IGit _git;

    private protected readonly TestGit _testGit;

    /// <summary>
    /// Real git's cost is the reason these tests were slow (#813): a git run is 100 to 400 ms on Windows and a flight's lifecycle makes
    /// about 50, so a class of a few dozen flights took minutes there. Tests that check what the node decides run on <see cref="FakeRepoGit"/>;
    /// a class that checks what git does (a rebase, a conflict a person resolves) passes <paramref name="realGit"/>. See <see cref="TestGit"/>.
    /// </summary>
    /// <param name="oneClock">The state reads <see cref="_clock"/> too, for a test that reads how long a leg flew; else it reads the system's.</param>
    protected ReviewTestsBase(bool realGit = false, bool oneClock = false)
    {
        _state = new(new InMemoryJournal(), oneClock ? _clock : TimeProvider.System);
        // Real: a repo with a bare origin, so a flight's push is a real one: the seed, built once a run and copied.
        _git = _testGit = new TestGit(_root, realGit, () => SeedRepo.Make(_root));
        _flights = new FlightCommander(_state, new Planes(_git), TimeProvider.System, _workers, _github);
        var options = new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), MachinePrefix: "DU1");
        _legs = new LegCommander(_state, _workers, _checks, _github, _git, new Planes(_git), _flights, options, _clock)
        {
            SelfFinishGrace = TimeSpan.FromMilliseconds(1),
        };
    }

    // A clone of owner/name under another repo root than the flight's org folder, as SharpAstro/DIR.Lib sits beside a drawboard flight's repo (pilot #1783, cause 2).
    private protected string CloneUnderOtherRoot(string name, string origin)
    {
        var root = Path.Combine(_root, "other-root");
        var clone = Path.Combine(root, name);
        FlyingRepo(clone);
        // Written by hand, after the model's commit: the catalog reads the origin from the file, and git in the model has no remote to fetch from.
        File.WriteAllText(Path.Combine(clone, ".git", "config"), $"[remote \"origin\"]\n\turl = {origin}\n");
        _flights.Repos = new RepoCatalog(_state, new NodeOptions(Path.Combine(_root, "node.sock"), Path.Combine(_root, "data"), RepoRootsGiven: [root]));
        return clone;
    }

    // Sibling clones of the flight's repo that fly: a follow-up there gets the framework label and a flight, where one without PILOT.md does not (#2089).
    private protected void FlyingSiblings(params string[] names)
    {
        foreach (var name in names)
        {
            FlyingRepo(Path.Combine(_root, name));
        }
    }

    private static void FlyingRepo(string path)
    {
        Directory.CreateDirectory(path);
        Git(path, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(path, PilotMd.FileName), "rules\n");
        Git(path, "add", ".");
        Git(path, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
    }

    private protected string Repo => Path.Combine(_root, "tianwen");

    /// <summary>Gives the test's commander a running node's models, so a flight goes on by itself once a leg is done (it plans the
    /// review-notes leg at a pass with notes, sends a findings round, merges a passed flight), as every real node does.</summary>
    private protected void NodeAdvances() =>
        _legs.Models = new RoleModels(new NodeSettings());

    /// <summary>
    /// Runs this test on git itself: for a test, or a case of a theory, that checks what git does (a rebase, a conflict, a clone) in a
    /// class that otherwise checks what the node decides. Called first, before the test has used the repo: the model's folders are
    /// replaced by the seed repo and its origin.
    /// </summary>
    private protected void RealGit() => _testGit.UseReal();

    public void Dispose()
    {
        if (_testGit.IsReal)
        {
            try
            {
                Git(Repo, "worktree", "prune");
            }
            catch (InvalidOperationException)
            {
            }
        }
        _testGit.Release();
        TestDirs.DeleteTree(_root);
        // A command the model could not answer may have been swallowed by the node's own catch: the test still fails.
        _testGit.Verify();
    }

    private protected static string Git(string cwd, params string[] args)
    {
        if (TestGit.Answer(cwd, args) is { } answered)
        {
            return answered;
        }
        return HelperGit.Run(cwd, args);
    }

    private protected async Task<CommandResult> Run(string verb, string target, string who, params string[] args)
    {
        if (verb is Verbs.CreateFlight or Verbs.Connect or Verbs.Land)
        {
            return await _flights.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct);
        }
        var result = await _legs.RunAsync(new CommandRequest { Verb = verb, Target = target, Args = args, Who = who }, Ct);
        if (verb == Verbs.OpenPr && result.Ok)
        {
            await Started(_legs, target[(target.IndexOf('/') + 1)..]);
        }
        return result;
    }

    /// <summary>
    /// Waits until the flight's sessions the command began are recorded: open-pr answers "started" once its reviewer is reserved, and
    /// the review is on the flight only after the reviewer is up, which a loaded machine does not do within the command.
    /// </summary>
    private protected static async Task Started(LegCommander legs, string code)
    {
        // Git and the plane's setup run inside the start; the commander says when the reservation is gone, so a saturated machine only makes it later.
        await legs.WhenNotStartingAsync(code, TimeSpan.FromMinutes(5), Ct);
    }

    private protected void MainMoves()
    {
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");
    }

    /// <summary>
    /// <see cref="FakeGitHub"/> gives each PR a made-up head origin never holds, and failed checks send nothing round for a head the
    /// branch has moved past (pilot #2155): a test of red CI sets the PR's head to the one the plane pushed.
    /// </summary>
    private protected void PrHeadAsPushed(FlightRow flight) =>
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = Git(flight.Worktree, "rev-parse", "HEAD").Trim() };

    /// <summary>As if the review had read what the plane pushed by now: the PR shows that head, and it is the one the passed review is of.</summary>
    private protected void ReadAsPushed(FlightRow flight)
    {
        PrHeadAsPushed(flight);
        _state.UpdateFlight(flight.Code, f => f with { Review = f.Review is { } review ? review with { ReviewedHead = _github.PrOrThrow.Head } : null });
    }

    /// <summary>
    /// Whether <see cref="Passed"/> and <see cref="ArmedPassedFlight"/> call <see cref="PrHeadAsPushed"/>, as GitHub shows a push: the node
    /// merges a flight's PR at the head its review read and no other. False in a class where the head shown stays made up.
    /// </summary>
    private protected virtual bool ShowsThePush => true;

    private protected FlightRow F(string code) => _state.Flights().Single(f => f.Code == code);

    private protected CardRow[] Open() => _state.Cards(openOnly: true);

    private protected async Task<FlightRow> NewFlight(string issue, string leg)
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", issue, "Flight " + issue)).Ok.ShouldBeTrue();
        var flight = _state.Flights().OrderByDescending(f => f.CreatedAt).First();
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", $"name={leg}", "goal=Do it", "done-when=It is done", "item=The step")).Ok.ShouldBeTrue();
        return flight;
    }

    /// <summary>A leg flown as a worker flies it: started by the node, a commit in the plane, its step ticked, finished by the worker.</summary>
    private protected async Task Fly(FlightRow flight, string leg, int lines = 1, string report = "did it")
    {
        var start = await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, leg), "controller");
        start.Error.ShouldBeNull();
        // start-leg answers "started" after StartAnswerWithin; the worker is on the leg only once its launch is done, which a loaded machine does later.
        await Started(_legs, flight.Code);
        var worker = _state.Legs(flight.Code).Single(l => l.Name == leg).Worker.ShouldNotBeNull();
        File.WriteAllText(Path.Combine(flight.Worktree, $"{leg}-{Guid.NewGuid():N}.txt"), string.Concat(Enumerable.Repeat("work\n", lines)));
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", $"{leg} work");
        (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, leg), worker, "1")).Ok.ShouldBeTrue();
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, leg), worker, "done", report)).Error.ShouldBeNull();
    }

    /// <summary>The fix round the node sent itself after a changes verdict, finished by the leg's worker: <see cref="FixRounds.FinishAsync"/>.</summary>
    private protected Task FixRound(string code, params string[] files) =>
        FixRounds.FinishAsync(_legs, _state, code, files, Git, Ct);

    /// <summary>The table a re-review opens with, answering every earlier point addressed (pilot #1107); empty before any round.</summary>
    private protected string Answered(string code) =>
        ReviewPoints.Number(F(code).ReviewRounds ?? []) is { Count: > 0 } points
            ? "## Earlier points\n" + string.Join("\n", points.Select(p => $"| {p.Id} | addressed | fix.txt:1 |")) + "\n\n"
            : "";

    private protected string Reviewer(string code) => $"du1-{code.ToLowerInvariant()}-review";

    private protected void Usage(double fiveHour, double sevenDay = 10) =>
        _state.PutUsage(new UsageRow
        {
            ReadAt = DateTimeOffset.UtcNow,
            FiveHour = new UsageWindow { UsedPercent = fiveHour, ResetsAt = DateTimeOffset.UtcNow.AddHours(2) },
            SevenDay = new UsageWindow { UsedPercent = sevenDay, ResetsAt = DateTimeOffset.UtcNow.AddDays(3) },
        });

    private protected async Task<WorkerStart> Review(string issue, int lines, double fiveHour, bool priority = false, Dictionary<string, string>? roles = null)
    {
        Usage(fiveHour);
        var flight = await NewFlight(issue, "parser");
        _legs.Models = new RoleModels(new NodeSettings { PriorityRepos = priority ? [flight.Repo] : null, Roles = roles });
        await Fly(flight, "parser", lines);
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        return _workers.Started.Last();
    }

    private protected static string[] PilotLabels(ConcurrentDictionary<string, byte>? labels) => [.. (labels?.Keys ?? []).Where(l => l.StartsWith("pilot: ", StringComparison.Ordinal))];

    /// <summary>A flight whose done leg's PR passed its review, so its marks are set and its ready card open.</summary>
    /// <param name="headAsPushed">Overrides <see cref="ShowsThePush"/>: false for a test where GitHub has yet to show the push.</param>
    private protected async Task<(FlightRow Flight, int Pr)> Passed(string issue, bool? headAsPushed = null)
    {
        var flight = await NewFlight(issue, "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        if (headAsPushed ?? ShowsThePush)
        {
            PrHeadAsPushed(flight);
        }
        (await Run(Verbs.Review, $"flight/{flight.Code}", Reviewer(flight.Code), "pass", "fine")).Ok.ShouldBeTrue();
        return (F(flight.Code), _github.Pr.ShouldNotBeNull().Number);
    }

    private protected void Window(double used, TimeSpan resetsIn) =>
        _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = DateTimeOffset.UtcNow + resetsIn } });

    // A flight with its PR passed and ready, then armed natively on its head while the checks run.
    private protected async Task<(FlightRow Flight, PullRequest Pr, PrChecks Checks)> ArmedPassedFlight(string issue, string leg = "parser")
    {
        var flight = await NewFlight(issue, leg);
        await Fly(flight, leg);
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        if (ShowsThePush)
        {
            PrHeadAsPushed(flight);
        }
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "fine")).Ok.ShouldBeTrue();
        var pr = _github.Pr.ShouldNotBeNull();
        _github.AutoMergeAllowed = true;
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);
        (await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", pr.Head)).Error.ShouldBeNull();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull().ShouldContain(LegCommander.ArmedByGitHub);
        _github.AutoMergeArmed.ShouldHaveSingleItem();
        return (F(flight.Code), pr, new PrChecks(_state, _github, TimeProvider.System, legs: _legs));
    }
}

/// <summary>Part 1 of ReviewTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class ReviewTests1 : ReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task HighUsageMakesALightReviewSaidInItsBriefAndOnThePrReadyCard()
    {
        var start = await Review("1", lines: 600, fiveHour: 88, roles: new() { ["reviewer-range"] = "opus-high" });

        start.Brief.ShouldContain("Depth: light (usage at 88%).");
        start.Brief.ShouldContain("Review lightly: one pass, no subagents.");
        start.Brief.ShouldNotContain("no subagents, or one at most");
        (start.Model, start.Effort).ShouldBe(("opus", "medium"));
        F("TIA1").Review.ShouldNotBeNull().Depth.ShouldBe(ReviewDepth.Light);

        (await Run(Verbs.Review, "flight/TIA1", Reviewer("TIA1"), "pass", "read it")).Ok.ShouldBeTrue();
        Open().Single(c => c.Kind == LegCommander.PrReady).Detail.ShouldNotBeNull().ShouldContain("Reviewed lightly, usage at 88%: read it.");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APriorityRepoIsNeverReviewedLightly()
    {
        var start = await Review("1", lines: 1, fiveHour: 88, priority: true);

        start.Brief.ShouldContain("Depth: standard (priority repo, usage at 88%).");
        start.Brief.ShouldContain("no subagents, or one at most");
        F("TIA1").Review.ShouldNotBeNull().Depth.ShouldBe(ReviewDepth.Standard);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task HeadroomAndALargeDiffMakeADeepReviewOnTheStrongerModelWithUpToThreeSubagents()
    {
        var start = await Review("1", lines: 500, fiveHour: 20, roles: new() { ["reviewer-range"] = "sonnet-medium..opus-high" });

        start.Brief.ShouldContain("Depth: deep (usage at 20%, 500 lines in 1 file).");
        start.Brief.ShouldContain("up to 3");
        (start.Model, start.Effort).ShouldBe(("opus", "high"));
        (await Run(Verbs.Review, "flight/TIA1", Reviewer("TIA1"), "pass", "checked the claims")).Ok.ShouldBeTrue();
        Open().Single(c => c.Kind == LegCommander.PrReady).Detail.ShouldNotBeNull().ShouldContain("Reviewed deeply, usage at 20%, 500 lines in 1 file: checked the claims.");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ASmallDiffOrLittleHeadroomIsAStandardReviewOnTheReviewersOwnModel()
    {
        var small = await Review("1", lines: 5, fiveHour: 20, roles: new() { ["reviewer-range"] = "opus..opus-high" });
        small.Brief.ShouldContain("Depth: standard (usage at 20%).");
        (small.Model, small.Effort).ShouldBe(("opus", null));

        var tight = await Review("2", lines: 500, fiveHour: 60);
        tight.Brief.ShouldContain("Depth: standard (usage at 60%).");
    }

    [Theory]
    [InlineData(88, 10, false, 1, 1, ReviewDepth.Light, "usage at 88%")]
    [InlineData(79, 95, false, 1, 1, ReviewDepth.Light, "7-day usage at 95%")]
    [InlineData(95, 10, true, 1, 1, ReviewDepth.Standard, "priority repo, usage at 95%")]
    [InlineData(20, 95, true, 900, 30, ReviewDepth.Standard, "priority repo, 7-day usage at 95%")]
    [InlineData(20, 10, false, 399, 14, ReviewDepth.Standard, "usage at 20%")]
    [InlineData(20, 10, false, 400, 3, ReviewDepth.Deep, "usage at 20%, 400 lines in 3 files")]
    [InlineData(20, 10, false, 30, 15, ReviewDepth.Deep, "usage at 20%, 30 lines in 15 files")]
    [InlineData(20, 10, false, 200, 3, ReviewDepth.Standard, "usage at 20%")]
    [InlineData(20, 10, true, 200, 3, ReviewDepth.Deep, "usage at 20%, 200 lines in 3 files")]
    [InlineData(50, 10, false, 900, 30, ReviewDepth.Standard, "usage at 50%")]
    [InlineData(20, 70, false, 900, 30, ReviewDepth.Standard, "usage at 20%")]
    public void TheDepthFollowsUsagePriorityAndTheDiff(double five, double seven, bool priority, int lines, int files, ReviewDepth depth, string why)
    {
        var now = DateTimeOffset.UtcNow;
        var usage = new UsageRow { ReadAt = now, FiveHour = new UsageWindow { UsedPercent = five }, SevenDay = new UsageWindow { UsedPercent = seven } };

        ReviewPlan.Choose(usage, priority, (lines, files), now).ShouldBe(new ReviewPlan(depth, why));
    }

    [Fact]
    public void StaleFiguresASpentWindowOrNoDiffMeasureNeverMakeAReviewLightOrDeep()
    {
        var now = DateTimeOffset.UtcNow;
        var stale = new UsageRow { ReadAt = now - ReviewPlan.FreshFor - TimeSpan.FromMinutes(1), FiveHour = new UsageWindow { UsedPercent = 95 } };
        var reset = new UsageRow { ReadAt = now, FiveHour = new UsageWindow { UsedPercent = 95, ResetsAt = now.AddMinutes(-1) } };
        var low = new UsageRow { ReadAt = now, FiveHour = new UsageWindow { UsedPercent = 10 } };

        ReviewPlan.Choose(stale, false, (900, 30), now).ShouldBe(new ReviewPlan(ReviewDepth.Standard, "no fresh usage figures"));
        ReviewPlan.Choose(null, false, (900, 30), now).Depth.ShouldBe(ReviewDepth.Standard);
        ReviewPlan.Choose(reset, false, (1, 1), now).Depth.ShouldBe(ReviewDepth.Standard);
        ReviewPlan.Choose(low, false, null, now).ShouldBe(new ReviewPlan(ReviewDepth.Standard, "usage at 10%"));
    }

    [Fact]
    public void NumstatCountsLinesAndFilesAndABinaryFileIsAFileOnly()
    {
        ReviewPlan.ParseNumstat("10\t2\ta.cs\n-\t-\timg.png\n3\t0\tb with space.cs\n").ShouldBe((15, 3));
        ReviewPlan.ParseNumstat("").ShouldBeNull();
    }

    [Fact]
    public void AReviewerRunsOneEffortStepBelowItsDefaultAndADeepReviewOnItsMax()
    {
        var own = new RoleModels(new NodeSettings { Roles = new Dictionary<string, string> { ["reviewer-range"] = "opus-low..opus-medium" } });
        (own.ReviewerEffort(ReviewDepth.Light), own.ReviewerEffort(ReviewDepth.Standard), own.ReviewerEffort(ReviewDepth.Deep)).ShouldBe(("low", "low", "medium"));

        var deep = new RoleModels(new NodeSettings { Roles = new Dictionary<string, string> { ["reviewer-range"] = "sonnet-medium..opus-xhigh" } });
        (deep.ReviewerModel(ReviewDepth.Deep), deep.ReviewerModel(ReviewDepth.Light), deep.ReviewerEffort(ReviewDepth.Deep), deep.ReviewerEffort(ReviewDepth.Light)).ShouldBe(("opus", "sonnet", "xhigh", "low"));
        (RoleModels.Unset.ReviewerModel(ReviewDepth.Deep), RoleModels.Unset.ReviewerEffort(ReviewDepth.Standard), RoleModels.Unset.ReviewerEffort(ReviewDepth.Deep)).ShouldBe((null, null, null));
    }

    /// <summary>The flight's page draws the report as Markdown (PIL383), so the reviewer is asked to write it as that.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheReviewersBriefAsksForItsReportAsMarkdownOneListItemPerFinding()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA1"), "controller")).Error.ShouldBeNull();

        var verdict = _workers.Started.Last().Brief.Split("## Your verdict")[1];

        verdict.ShouldContain("as Markdown: one list item per finding");
        verdict.ShouldContain("short first line that says what is wrong, then the detail");
        verdict.ShouldContain("Put every code name, path");
        verdict.ShouldContain("in backticks");
        verdict.ShouldContain("\"Show all\"");
        // The template's own double quotes would eat the backticks: it says how to pass the report instead.
        verdict.ShouldContain("Pass the Markdown report intact");
        verdict.ShouldContain("<<'EOF'");
        verdict.ShouldContain("single-quoted here-string");
        verdict.ShouldContain("Never put it between plain double quotes");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrOpensAFreshReviewerAndOnlyItsPassOffersTheMerge()
    {
        var flight = await NewFlight("1", "parser");
        await Fly(flight, "parser");

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA1"), "controller")).Error.ShouldBeNull();

        var review = F("TIA1").Review.ShouldNotBeNull();
        (review.State, review.Reviewer).ShouldBe((ReviewState.Reviewing, Reviewer("TIA1")));
        var start = _workers.Started.Last();
        (start.Name, start.Plane).ShouldBe((Reviewer("TIA1"), "tia1"));
        start.Brief.ShouldContain("- parser: Do it Done when: It is done");
        start.Brief.ShouldContain("no subagents, or one at most");
        start.Brief.ShouldContain("review pass");
        Open().ShouldBeEmpty();
        (await Run(Verbs.Merge, "flight/TIA1", "controller", "cafe0000")).Error.ShouldBe("TIA1's review is still in progress");

        // Only the reviewer gives the verdict; the controller may not pass a review still on.
        (await Run(Verbs.Review, "flight/TIA1", "controller", "pass", "looks fine")).Error.ShouldNotBeNull().ShouldStartWith($"only {Reviewer("TIA1")} gives");
        (await Run(Verbs.Review, "flight/TIA1", Reviewer("TIA1"), "pass", "the step is in; it is done")).Ok.ShouldBeTrue();

        var card = Open().ShouldHaveSingleItem();
        (card.Kind, card.Title).ShouldBe((LegCommander.PrReady, "TIA1's PR #71 is ready to merge"));
        card.Detail.ShouldNotBeNull().ShouldContain("Reviewed at standard depth, no fresh usage figures: the step is in; it is done.");
        card.Link.ShouldBe("https://github.com/x/tianwen/pull/71");

        // The Merge choice says where the PR's checks stand, as they change, and nothing else about the card does.
        var checks = new PrChecks(_state, _github, TimeProvider.System);
        _github.Checks = ChoiceStatus.Pending;
        await checks.LookAsync(Ct);
        Open().Single().Choices.Single().Status.ShouldBe(ChoiceStatus.Pending);
        _github.Checks = ChoiceStatus.Passing;
        await checks.LookAsync(Ct);
        var green = Open().Single();
        (green.Id, green.Choices.Single().Status, green.Choices.Single().Args.Single()).ShouldBe((card.Id, ChoiceStatus.Passing, card.Choices.Single().Args.Single()));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrMergedOnGitHubItselfClosesItsCardAndLandsItsFlight()
    {
        var flight = await NewFlight("3", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA3"), "controller");
        (await Run(Verbs.Review, "flight/TIA3", Reviewer("TIA3"), "pass", "fine")).Ok.ShouldBeTrue();
        var card = Open().ShouldHaveSingleItem();

        // Merged by a person on GitHub, not through the card: the next look sees it and lands the flight (TIA1658's #1780).
        _github.Pr = _github.Pr.ShouldNotBeNull() with { State = "MERGED" };
        await new PrChecks(_state, _github, TimeProvider.System, _flights).LookAsync(Ct);

        // Landing needs no one: a Handled line, so nothing is left open.
        Open().ShouldBeEmpty();
        _state.Cards().Single(c => c.Kind == "landed").Title.ShouldBe("TIA3 landed");
        _state.Cards().Single(c => c.Id == card.Id).Outcome.ShouldBe("merged on GitHub as #71");
        F("TIA3").State.ShouldBe(FlightState.Landed);
        _github.Merged.ShouldBeEmpty();
        // Its issue is closed with it, whatever GitHub made of the PR's Closes line.
        _github.ClosedIssues.ShouldBe([(3, "Landed in #71 (TIA3).")]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrThatLeftTheMergeQueueUnmergedIsACardSayingWhyWithMergeAgain()
    {
        var flight = await NewFlight("20", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA20"), "controller");
        (await Run(Verbs.Review, "flight/TIA20", Reviewer("TIA20"), "pass", "fine")).Ok.ShouldBeTrue();
        // Merged through the card, which closes then: on a base with a queue that only queued it.
        var ready = Open().ShouldHaveSingleItem();
        _state.CloseCard(ready.Id, "done", "controller").ShouldBeTrue();
        var head = _github.Pr.ShouldNotBeNull().Head;
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights);

        // While it waits, the flight says where; nothing is carded.
        _github.Queue = GhAnswers.MergeQueue("queued", head, 2);
        await checks.LookAsync(Ct);
        F("TIA20").MergeQueue.ShouldBe("in the merge queue, position 2");
        Open().ShouldBeEmpty();

        // The queue's checks failed: out of the queue, still open, and a card says so with the merge again.
        _github.Queue = GhAnswers.MergeQueue("dropped", head, removedAt: DateTimeOffset.UtcNow.AddSeconds(-5), removedReason: "FAILED_CHECKS");
        await checks.LookAsync(Ct);
        F("TIA20").MergeQueue.ShouldBeNull();
        var card = Open().ShouldHaveSingleItem();
        (card.Kind, card.Bin, card.Title).ShouldBe((PrChecks.QueueDropped, CardBin.ForYou, "TIA20's PR #71 left the merge queue unmerged"));
        card.Detail.ShouldNotBeNull().ShouldContain("FAILED_CHECKS");
        card.Link.ShouldBe("https://github.com/x/tianwen/pull/71");
        var merge = card.Choices.ShouldHaveSingleItem();
        (merge.Verb, merge.Target, merge.Args.Single()).ShouldBe((Verbs.Merge, "flight/TIA20", head));

        // Once a removal: the next look, or a dismissal, raises it no second time.
        await checks.LookAsync(Ct);
        Open().ShouldHaveSingleItem().Id.ShouldBe(card.Id);
        _state.CloseCard(card.Id, "dismissed", "gui").ShouldBeTrue();
        await checks.LookAsync(Ct);
        Open().ShouldBeEmpty();

        // Queued again and dropped again: a new removal, a new card, closed by itself once it is back in the queue.
        _github.Queue = GhAnswers.MergeQueue("dropped", head, removedAt: DateTimeOffset.UtcNow.AddSeconds(1), removedReason: "MERGE_CONFLICT");
        await checks.LookAsync(Ct);
        var again = Open().ShouldHaveSingleItem();
        again.Detail.ShouldNotBeNull().ShouldContain("MERGE_CONFLICT");
        _github.Queue = GhAnswers.MergeQueue("queued", head, 1);
        await checks.LookAsync(Ct);
        Open().ShouldBeEmpty();
        _state.Cards().Single(c => c.Id == again.Id).Outcome.ShouldBe("queued again");
        F("TIA20").MergeQueue.ShouldBe("in the merge queue, position 1");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodeMergesAPassedFlightItselfOnceItsChecksAreNotFailingAndOnlyOnce()
    {
        // The watchtower may never merge, so the night's passed PRs sat for seven hours with the node not merging (SE1, 2026-10-26).
        var (flight, pr) = await Passed("30");
        var ready = Open().Single(c => c.Kind == LegCommander.PrReady);
        _github.Checks = ChoiceStatus.Passing;
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        // The node merges it from its card, closes the card and says so.
        await checks.LookAsync(Ct);
        _github.Merged.ShouldHaveSingleItem().Item1.ShouldBe(pr);
        Open().ShouldNotContain(c => c.Id == ready.Id);
        _state.Cards().ShouldContain(c => c.Kind == CardKinds.NodeRan && c.Subject == $"flight/{flight.Code}");

        // Once a head, not every look.
        await checks.LookAsync(Ct);
        _github.Merged.Count.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailingPrIsNotMerged()
    {
        var (_, _) = await Passed("31");
        _github.Checks = ChoiceStatus.Failing;
        _legs.Models = new RoleModels(new NodeSettings());

        await new PrChecks(_state, _github, TimeProvider.System, _flights, _legs).LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task FailedChecksRunAgainOnceAHeadBeforeTheLegIsSentRound()
    {
        // A test that fails by chance is not a go-around: the node runs the failed runs again first (2026-10-27).
        var (flight, pr) = await Passed("33");
        _github.Checks = ChoiceStatus.Pending;
        _legs.Models = new RoleModels(new NodeSettings());
        var time = new ManualTime(DateTimeOffset.UtcNow);
        var checks = new PrChecks(_state, _github, time, _flights, _legs) { RerunFirst = true };
        await checks.LookAsync(Ct);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();

        _github.Checks = ChoiceStatus.Failing;
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        // Run again once, the merge still armed, the review still passed, a Handled line saying so.
        _github.Reruns.ShouldBe([pr]);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        _state.Cards().ShouldContain(c => c.Kind == "checks-rerun" && c.Bin == CardBin.Handled);

        // Still failing once the runs had their time: now the leg is sent round, and nothing is run again.
        time.Advance(checks.RerunGrace + TimeSpan.FromMinutes(1));
        await checks.LookAsync(Ct);
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        _github.Reruns.ShouldBe([pr]);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFailedCheckUnderGitHubsAutoMergeRunsAgainWithTheAutoMergeLeftArmed()
    {
        // Armed through GitHub's own auto-merge: the rerun leaves it armed, so a check green on its second run merges.
        var (flight, pr) = await Passed("34");
        _github.AutoMergeAllowed = true;
        _github.Checks = ChoiceStatus.Pending;
        _legs.Models = new RoleModels(new NodeSettings());
        var checks = new PrChecks(_state, _github, new ManualTime(DateTimeOffset.UtcNow), _flights, _legs) { RerunFirst = true };
        await checks.LookAsync(Ct);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();

        _github.Checks = ChoiceStatus.Failing;
        await checks.LookAsync(Ct);

        _github.Reruns.ShouldBe([pr]);
        _github.AutoMergeDisarmed.ShouldBeEmpty();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeTheNodeArmedWhoseChecksThenFailSendsTheLegBackAsChangesNotOntoAForYouCard()
    {
        // A failing PR is sent back from its PR-ready card; the merge the node armed itself must go round the same way.
        var (flight, pr) = await Passed("32");
        _github.Checks = ChoiceStatus.Pending;
        _legs.Models = new RoleModels(new NodeSettings());
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        // Armed by the node: its PR-ready card closes and the merge waits for the checks.
        await checks.LookAsync(Ct);
        _github.Merged.ShouldBeEmpty();
        var armed = F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        (armed[0], armed[^1]).ShouldBe((_github.Pr.ShouldNotBeNull().Head, LegCommander.ArmedByRules));
        Open().ShouldNotContain(c => c.Kind == LegCommander.PrReady);

        _github.Checks = ChoiceStatus.Failing;
        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        _github.DraftCalls.ShouldContain((pr, true));
        _state.Cards().ShouldNotContain(c => c.Kind == PrChecks.MergeDropped);
        // The node sends the last leg round itself (PIL270): a Handled line, no ring.
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.NodeFixRoundKind || c.Kind == LegCommander.NodeFixRoundWaitingKind);
        F(flight.Code).Review.ShouldNotBeNull().Report.ShouldNotBeNull().ShouldStartWith("the PR's checks failed on ");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeThePersonPressedWhileChecksRanStillDropsOntoAForYouCardWhenTheyFail()
    {
        var (flight, _) = await Passed("33");
        _github.Checks = ChoiceStatus.Pending;
        _legs.Models = new RoleModels(new NodeSettings());
        (await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8])).Ok.ShouldBeTrue();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull().ShouldNotContain(LegCommander.ArmedByRules);
        // Choosing Merge on the card closes it.
        _state.CloseCard(Open().Single(c => c.Kind == LegCommander.PrReady).Id, "chose Merge", "controller").ShouldBeTrue();

        _github.Checks = ChoiceStatus.Failing;
        await new PrChecks(_state, _github, TimeProvider.System, _flights, _legs).LookAsync(Ct);

        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        Open().ShouldContain(c => c.Kind == PrChecks.MergeDropped && c.Bin == CardBin.ForYou);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodesMergeRefusedRingsOnceAndItsCardClosesWhenTheBaseIsMergedInAndItsPassCarriedOver()
    {
        var (flight, _) = await Passed("34");
        var ready = Open().Single(c => c.Kind == LegCommander.PrReady);
        _github.Checks = ChoiceStatus.Passing;
        _legs.Models = new RoleModels(new NodeSettings());
        // GitHub refuses the merge in words only a person can clear (a head that moved is the node's own wait now, and rings nothing: PIL864).
        _github.MergeAnswers = "GraphQL: Merging is not currently allowed (mergePullRequest)";
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Open().Where(c => c.Kind == PrChecks.NodeMergeRefused).ShouldHaveSingleItem().Subject.ShouldBe($"flight/{flight.Code}");
        Open().ShouldContain(c => c.Id == ready.Id);

        // Main moved: the base is merged into the flight (a clean merge alone keeps its pass), and the refused merge's card, with its
        // stale head, goes with the old PR-ready card, which is raised again for the new head.
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "CONFLICTING" };
        await checks.LookAsync(Ct);

        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        Open().ShouldNotContain(c => c.Id == ready.Id || c.Kind == PrChecks.NodeMergeRefused);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrDroppedFromTheQueueOnAConflictHasTheBaseMergedInKeepsItsPassAndStartsNoReview()
    {
        // PIL207's #238 left the queue on merge_conflict and its card offered Merge, which could only be refused again (SE1, 2026-10-25).
        var flight = await NewFlight("21", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA21"), "controller");
        (await Run(Verbs.Review, "flight/TIA21", Reviewer("TIA21"), "pass", "fine")).Ok.ShouldBeTrue();
        _state.CloseCard(Open().ShouldHaveSingleItem().Id, "done", "controller").ShouldBeTrue();
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        var startedBefore = _workers.Started.Count;
        _github.Queue = GhAnswers.MergeQueue("dropped", _github.Pr.ShouldNotBeNull().Head, removedAt: DateTimeOffset.UtcNow.AddSeconds(-5), removedReason: "MERGE_CONFLICT");
        await checks.LookAsync(Ct);

        // The Handled card is the update's success: a failed update rings with a card of the same words in a different bin and kind.
        var handled = _state.Cards().Where(c => c.Kind == PrChecks.QueueDropped && c.Subject == "flight/TIA21").ShouldHaveSingleItem();
        handled.Bin.ShouldBe(CardBin.Handled);
        // The base is merged in: only a clean merge moved the head, so the pass goes with it, no review leg starts, and the Merge on
        // the PR-ready card offers the new head.
        Git(F("TIA21").Worktree, "merge-base", "--is-ancestor", "origin/main", "HEAD");
        var merged = Git(F("TIA21").Worktree, "rev-parse", "HEAD");
        (F("TIA21").Review.ShouldNotBeNull().State, F("TIA21").Review?.ReviewedHead).ShouldBe((ReviewState.Passed, merged));
        Open().Single(c => c.Kind == LegCommander.PrReady).Choices.Single(ch => ch.Verb == Verbs.Merge).Args[0].ShouldBe(merged);
        _workers.Started.Count.ShouldBe(startedBefore);
        // Once a removal, as for any other: the update count, not only the card count, holds still.
        await checks.LookAsync(Ct);
        _workers.Started.Count.ShouldBe(startedBefore);
        _state.Cards().Count(c => c.Kind == PrChecks.QueueDropped && c.Subject == "flight/TIA21").ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AQueuedPrIsLabelledQueuedAndItsRefusedLabelIsSetAtTheNextLookClosingItsCardThenPassedAgainOnceItLeaves()
    {
        var (flight, number) = await Passed("31");
        _state.CloseCard(Open().Single(c => c.Kind == LegCommander.PrReady).Id, "done", "controller").ShouldBeTrue();
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: passed"]);

        // Joining the queue is a label, and GitHub refusing it is a card, not a failed look.
        _github.Queue = GhAnswers.MergeQueue("queued", _github.Pr.ShouldNotBeNull().Head, 2);
        _github.LabelFails = "GitHub refused the label: rate limited";
        await checks.LookAsync(Ct);
        var refused = _state.Cards().Single(c => c.Kind == PrMarks.RefusedKind);
        refused.Detail.ShouldNotBeNull().ShouldContain("pilot: queued");
        F(flight.Code).Review.ShouldNotBeNull().LabelOverride.ShouldBe("pilot: queued");
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: passed"]);

        // Still refused: tried again at the look, not carded twice.
        await checks.LookAsync(Ct);
        _state.Cards().Count(c => c.Kind == PrMarks.RefusedKind).ShouldBe(1);

        _github.LabelFails = null;
        await checks.LookAsync(Ct);
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: queued"]);
        Open().ShouldNotContain(c => c.Kind == PrMarks.RefusedKind);
        F(flight.Code).Review.ShouldNotBeNull().MarksWhy.ShouldBeNull();
        _github.Statuses.Last().State.ShouldBe("success");

        // Out of the queue (dropped, and carded for that): the review's own label again.
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Pr.ShouldNotBeNull().Head);
        await checks.LookAsync(Ct);
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: passed"]);
        F(flight.Code).Review.ShouldNotBeNull().LabelOverride.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AConflictingPrIsLabelledConflictsWhateverItsReviewSaidAndPassedAgainOnceGitHubSaysItMerges()
    {
        var flight = await NewFlight("32", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA32"), "controller");
        (await Run(Verbs.Review, "flight/TIA32", Reviewer("TIA32"), "pass", "fine")).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        var number = _github.Pr.ShouldNotBeNull().Number;
        _github.Pr = _github.Pr with { Mergeable = "CONFLICTING" };
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        await checks.LookAsync(Ct);

        // Put to a worker for the conflict (the last leg goes round, which turns the passed review to changes as for any go-around), and the label says the conflict.
        F("TIA32").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: conflicts"]);

        // GitHub working it out again after a push does not lift it; its saying MERGEABLE does.
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "UNKNOWN" };
        await checks.LookAsync(Ct);
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: conflicts"]);
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "MERGEABLE" };
        await checks.LookAsync(Ct);
        PilotLabels(_github.Labels[number]).ShouldNotContain("pilot: conflicts");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheLookKeepsTheHeadAndPilotLabelGitHubHasOnTheFlightAndWhereTheyDisagreeWithTheNode()
    {
        var (flight, number) = await Passed("33", headAsPushed: false);
        // What the look keeps is the matter here: from its open card the node would merge the flight at the first one.
        _state.CloseCard(Open().Single(c => c.Kind == LegCommander.PrReady).Id, "not now", "controller").ShouldBeTrue();
        var reviewed = F(flight.Code).Review.ShouldNotBeNull().ReviewedHead.ShouldNotBeNull();
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        // GitHub has caught up with the push: the head the reviewer read in the plane.
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = reviewed };

        await checks.LookAsync(Ct);

        var agreed = F(flight.Code);
        (agreed.GitHubHead, agreed.GitHubLabel, agreed.GitHubDisagrees).ShouldBe((reviewed, "pilot: passed", null));

        // The label taken off by hand, and the branch pushed to since the reviewer read it.
        _github.Labels[number].TryRemove("pilot: passed", out _);
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = "beef1111beef1111" };
        await checks.LookAsync(Ct);

        // The label is set back at the look (PIL795); the head is the author's to move, so it is only recorded.
        var drifted = F(flight.Code);
        (drifted.GitHubHead, drifted.GitHubLabel).ShouldBe(("beef1111beef1111", "pilot: passed"));
        drifted.GitHubDisagrees.ShouldBe($"the head moved to beef1111b since the review read {reviewed[..9]}");
        (drifted.Review.ShouldNotBeNull().Label, drifted.Review.StatusState).ShouldBe(("pilot: passed", "success"));
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: passed"]);
        _github.LabelCalls.Count(c => c.Number == number).ShouldBe(3);

        // Changed by hand to another pilot: label, and the branch back: the label is set back and they agree again.
        _github.Labels[number].TryAdd("pilot: changes", 0);
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = reviewed };
        await checks.LookAsync(Ct);
        var again = F(flight.Code);
        (again.GitHubHead, again.GitHubLabel, again.GitHubDisagrees).ShouldBe((reviewed, "pilot: passed", null));
        PilotLabels(_github.Labels[number]).ShouldBe(["pilot: passed"]);
        _github.LabelCalls.Count(c => c.Number == number).ShouldBe(4);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheLookKeepsWhetherGitHubHasThePrAsADraftOnTheFlight()
    {
        var (flight, _) = await Passed("35");
        // Checks still pending: a passed flight with passing checks is merged at its first look, and the draft mark is what is looked at.
        _github.Checks = ChoiceStatus.Pending;
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);

        _github.Pr = _github.Pr.ShouldNotBeNull() with { Draft = true };
        await checks.LookAsync(Ct);
        F(flight.Code).GitHubDraft.ShouldBe(true);

        // Made ready for review (by the node on a pass, or by hand): the next look says so.
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Draft = false };
        await checks.LookAsync(Ct);
        F(flight.Code).GitHubDraft.ShouldBe(false);
    }
}

/// <summary>Part 2 of ReviewTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class ReviewTests2 : ReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrThatIsNotOpenIsNotNoted()
    {
        var (flight, _) = await Passed("34");
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        _github.Pr = _github.Pr.ShouldNotBeNull() with { State = "CLOSED" };
        _github.Labels[_github.Pr.Number].Clear();

        await checks.LookAsync(Ct);

        (F(flight.Code).GitHubHead, F(flight.Code).GitHubLabel, F(flight.Code).GitHubDisagrees).ShouldBe((null, null, null));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrWithItsReadyCardStillOpenOrABaseWithNoQueueIsNoQueueCard()
    {
        var flight = await NewFlight("21", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA21"), "controller");
        (await Run(Verbs.Review, "flight/TIA21", Reviewer("TIA21"), "pass", "fine")).Ok.ShouldBeTrue();
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights);

        // Taken out of the queue while its PR-ready card is open: that card offers the merge already.
        _github.Queue = GhAnswers.MergeQueue("dropped", _github.Pr.ShouldNotBeNull().Head, removedAt: DateTimeOffset.UtcNow, removedReason: "MANUALLY_REMOVED");
        await checks.LookAsync(Ct);
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.PrReady);

        // A base with no queue: nothing to say, and the flight says no queue.
        _github.Queue = null;
        _state.CloseCard(Open().Single().Id, "done", "controller").ShouldBeTrue();
        await checks.LookAsync(Ct);
        Open().ShouldBeEmpty();
        F("TIA21").MergeQueue.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhosePrMergedWithNoCardOpenLandsAllTheSame()
    {
        var flight = await NewFlight("5", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA5"), "controller");
        (await Run(Verbs.Review, "flight/TIA5", Reviewer("TIA5"), "pass", "fine")).Ok.ShouldBeTrue();
        // Its card dismissed after a rebase by hand moved its head, then merged on GitHub.
        (await Run(Verbs.Dismiss, $"card/{Open().ShouldHaveSingleItem().Id}", "controller", "rebased by hand")).Ok.ShouldBeTrue();
        _github.Pr = _github.Pr.ShouldNotBeNull() with { State = "MERGED" };
        _github.CloseIssueFails = "HTTP 403";

        await new PrChecks(_state, _github, TimeProvider.System, _flights).LookAsync(Ct);

        F("TIA5").State.ShouldBe(FlightState.Landed);
        // An issue gh would not close is the person's, said once; the flight lands all the same.
        Open().Select(c => c.Title).ShouldBe(["TIA5 landed, but issue #5 is still open"]);
        _state.Cards().ShouldContain(c => c.Kind == "landed" && c.Title == "TIA5 landed");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhosePrWasClosedWithNothingOfItsOwnLeftLandsAndOneWithWorkRings()
    {
        // PIL274: its work went in through another PR, a rebase left its branch empty, its PR was closed, and it stayed
        // flying while reviewers were started on the empty PR.
        var empty = await NewFlight("6", "parser");
        await Fly(empty, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA6"), "controller");
        Git(empty.Worktree, "reset", "-q", "--hard", "origin/main");
        _github.Pr = _github.Pr.ShouldNotBeNull() with { State = "CLOSED" };
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights);

        await checks.LookAsync(Ct);

        F("TIA6").State.ShouldBe(FlightState.Landed);
        _state.Cards().ShouldContain(c => c.Kind == PrChecks.ClosedLanded && c.Subject == "flight/TIA6");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhosePrWasClosedWithWorkOfItsOwnRingsOnceAndStaysFlying()
    {
        var flight = await NewFlight("7", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA7"), "controller");
        _github.Pr = _github.Pr.ShouldNotBeNull() with { State = "CLOSED" };
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights);

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        F("TIA7").State.ShouldBe(FlightState.Flying);
        var ring = Open().Where(c => c.Kind == PrChecks.ClosedWithWork).ShouldHaveSingleItem();
        ring.Title.ShouldBe($"TIA7's PR #{F("TIA7").PullRequest} was closed without a merge");
        ring.Detail.ShouldNotBeNull().ShouldContain("not in its base");

        // Dismissed, it is the person's answer: the next look does not ring it again.
        _state.CloseCard(ring.Id, "known", "controller").ShouldBeTrue();
        await checks.LookAsync(Ct);
        Open().ShouldNotContain(c => c.Kind == PrChecks.ClosedWithWork);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneIsCutFromTheRemotesDefaultEvenWithoutOriginHeadOrOnAFeatureBranch()
    {
        // The clone has no origin/HEAD and its checkout is on a feature branch: the plane still comes from origin/main.
        Git(Repo, "remote", "set-head", "origin", "--delete");
        Git(Repo, "switch", "-q", "-c", "feat/elsewhere");
        var flight = await NewFlight("4", "parser");

        flight.Base.ShouldBe("origin/main");
        Git(Repo, "symbolic-ref", "--short", "refs/remotes/origin/HEAD").Trim().ShouldBe("origin/main");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightWhoseBaseIsNoBranchOnTheRemoteHasItsDefaultMergedInWhenItsPrOpens()
    {
        // Cut, as PIL126 was, from a feature branch that has since landed on main and gone from the remote.
        Git(Repo, "switch", "-q", "-c", "feat/landed");
        File.WriteAllText(Path.Combine(Repo, "feature.txt"), "landed\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the feature");
        Git(Repo, "switch", "-q", "main");
        Git(Repo, "cherry-pick", "feat/landed");
        Git(Repo, "push", "-q", "origin", "main");
        var flight = await NewFlight("5", "parser");
        Git(flight.Worktree, "reset", "-q", "--hard", "feat/landed");
        _state.PutFlight(F("TIA5") with { Base = "feat/landed" });
        await Fly(F("TIA5"), "parser");

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA5"), "controller")).Error.ShouldBeNull();

        F("TIA5").Base.ShouldBe("origin/main");
        _github.Created.Last().Base.ShouldBe("main");
        // The feature is on main already, so the PR's diff holds only the leg's own work.
        Git(F("TIA5").Worktree, "merge-base", "--is-ancestor", "origin/main", "HEAD");
        Git(F("TIA5").Worktree, "diff", "--name-only", "origin/main", "HEAD").ShouldNotContain("feature.txt");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheDefaultMergedInWhenTheBaseIsNoBranchOnTheRemoteIsPushedPlainOnTopOfTheOldHead()
    {
        Git(Repo, "switch", "-q", "-c", "feat/landed");
        File.WriteAllText(Path.Combine(Repo, "feature.txt"), "landed\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the feature");
        Git(Repo, "switch", "-q", "main");
        Git(Repo, "cherry-pick", "feat/landed");
        Git(Repo, "push", "-q", "origin", "main");
        var flight = await NewFlight("19", "parser");
        Git(flight.Worktree, "reset", "-q", "--hard", "feat/landed");
        _state.PutFlight(F("TIA19") with { Base = "feat/landed" });
        await Fly(F("TIA19"), "parser");
        // The branch is on the remote with the commits of the base that has since landed on main.
        var branch = F("TIA19").Branch;
        Git(F("TIA19").Worktree, "push", "-q", "-u", "origin", branch);

        (await _legs.BringUpToDateAsync("TIA19", Ct)).ShouldBeNull();

        var wt = F("TIA19").Worktree;
        var head = Git(wt, "rev-parse", "HEAD").Trim();
        F("TIA19").Base.ShouldBe("origin/main");
        Git(wt, "rev-parse", $"origin/{branch}").Trim().ShouldBe(head);
        Git(wt, "merge-base", "--is-ancestor", "origin/main", head);
        Git(wt, "diff", "--name-only", "origin/main", "HEAD").ShouldNotContain("feature.txt");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassedPrWhoseBaseMovedOnHasTheBaseMergedInAndKeepsItsPass()
    {
        var flight = await NewFlight("6", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA6"), "controller");
        (await Run(Verbs.Review, "flight/TIA6", Reviewer("TIA6"), "pass", "fine")).Ok.ShouldBeTrue();
        // main moves on after the review.
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");

        (await _legs.BringUpToDateAsync("TIA6", Ct)).ShouldBeNull();

        Git(F("TIA6").Worktree, "merge-base", "--is-ancestor", "origin/main", "HEAD");
        // A clean merge of the base alone: the pass goes with the head, and the PR-ready card offers the merge at it.
        F("TIA6").Review.ShouldNotBeNull().ShouldSatisfyAllConditions(r => r.State.ShouldBe(ReviewState.Passed), r => r.ReviewedHead.ShouldBe(Git(F("TIA6").Worktree, "rev-parse", "HEAD")));
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodesOwnBaseMergeIntoAnArmedPrLetsGoOfTheMergeAndGitHubsAutoMergeAndRaisesNoDroppedMergeCard()
    {
        var flight = await NewFlight("16", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA16"), "controller");
        (await Run(Verbs.Review, "flight/TIA16", Reviewer("TIA16"), "pass", "fine")).Ok.ShouldBeTrue();
        var pr = _github.Pr.ShouldNotBeNull();
        // Whether the merge was let go of is the matter here: the node's own next one would hide it.
        _legs.Models = new RoleModels(new NodeSettings { NoAutoMergeRepos = ["tianwen"] });
        // Armed natively on the reviewed head, then main moves on.
        _state.PutFlight(F("TIA16") with { MergeWhenGreen = [pr.Head, "rebase", LegCommander.ArmedByGitHub] });
        _github.AutoMergeArmed.Enqueue((pr.Number, pr.Head, "rebase"));
        File.WriteAllText(Path.Combine(Repo, "later16.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");

        (await _legs.BringUpToDateAsync("TIA16", Ct)).ShouldBeNull();
        _github.Pr = pr with { Head = Git(F("TIA16").Worktree, "rev-parse", "HEAD") };
        await new PrChecks(_state, _github, TimeProvider.System, legs: _legs).LookAsync(Ct);

        F("TIA16").MergeWhenGreen.ShouldBeNull();
        _github.AutoMergeDisarmed.ShouldBe([pr.Number]);
        _state.Cards().Where(c => c.Kind == PrChecks.MergeDropped || c.Kind == LegCommander.MergeFailed).ShouldBeEmpty();
        // A clean merge of the base alone: its pass goes with the head.
        F("TIA16").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        _github.Merged.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewerThatDoesNotStartRaisesAReviewAgainCardThatSendsNothingRound()
    {
        // The review of #453: this card said "found things to fix" when no review had run.
        var flight = await NewFlight("71", "parser");
        await Fly(flight, "parser");
        _workers.Fail = new FlightException("claude --bg did not start: folder not trusted");

        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA71"), "controller");

        var card = Open().Single(c => c.Kind == LegCommander.ReviewChanges);
        card.Title.ShouldBe("TIA71's review did not start");
        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([("Start the review again", Verbs.StartReview)]);
        card.Summary.ShouldBe("Run the review of TIA71 again. The reviewer of TIA71/parser did not start, so nothing was reviewed.");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassedPrWhoseChecksFailIsSentBackAsChangesOnceAHeadSoItsDoneLegGoesAround()
    {
        var flight = await NewFlight("7", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA7"), "controller");
        (await Run(Verbs.Review, "flight/TIA7", Reviewer("TIA7"), "pass", "fine")).Ok.ShouldBeTrue();
        PrHeadAsPushed(flight);
        _github.Checks = ChoiceStatus.Failing;
        var checks = new PrChecks(_state, _github, TimeProvider.System, legs: _legs);

        await checks.LookAsync(Ct);
        await checks.LookAsync(Ct);

        F("TIA7").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        _github.DraftCalls.ShouldContain((_github.Pr.ShouldNotBeNull().Number, true));
        // The node sends the done leg round itself (PIL270), once a head: a Handled line, no ring.
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.NodeFixRoundKind || c.Kind == LegCommander.NodeFixRoundWaitingKind);
        F("TIA7").Review.ShouldNotBeNull().Report.ShouldNotBeNull().ShouldStartWith("the PR's checks failed on ");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PastThreeReviewGoAroundsTheWatchtowerMayNotSendTheLegRoundAgainButThePersonMay()
    {
        // TIA1241 went round six times overnight on review findings the worker could not act on (SE1, 2026-10-26).
        var flight = await NewFlight("40", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA40"), "controller");
        var leg = _state.Legs("TIA40").Single();
        _state.PutLeg(leg with { GoArounds = LegCommander.MaxReviewGoArounds, ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        (await Run(Verbs.Review, "flight/TIA40", Reviewer("TIA40"), "changes", "the PR's body closes the round's issue")).Ok.ShouldBeTrue();

        var card = Open().Single(c => c.Kind == LegCommander.ReviewChanges);
        card.Detail.ShouldNotBeNull().ShouldContain("this is yours to decide");
        // What the review asks comes first, where a card cut to its first lines still shows it (PIL294's #357).
        card.Detail.ShouldStartWith("the PR's body closes the round's issue");

        // The note is for the person: the go-around's args become the next worker's brief, which is told what the review asked.
        card.Choices.Single(c => c.Verb == Verbs.GoAround).Args.ShouldNotBeNull().ShouldAllBe(a => !a.Contains("yours to decide"));

        (await Run(Verbs.GoAround, "flight/TIA40/parser", "du1-watchtower", "the review asked for changes")).Error.ShouldNotBeNull().ShouldContain("the person's call");
        // Nor the node's own, as on a conflict (PIL338 went round seven times).
        (await Run(Verbs.GoAround, "flight/TIA40/parser", LegWatch.Who, "the PR conflicts with its base")).Error.ShouldNotBeNull().ShouldContain("the person's call");
        // "Ready anyway" is the same way round the person, so the watchtower may not take it either.
        (await Run(Verbs.Review, "flight/TIA40", "du1-watchtower", "pass", "ready anyway")).Error.ShouldNotBeNull().ShouldContain("the person's call");
        F("TIA40").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        (await Run(Verbs.GoAround, "flight/TIA40/parser", "controller", "once more, with the PR edited")).Error.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PastThreeReviewGoAroundsThePersonMayPassTheReviewReadyAnyway()
    {
        var flight = await NewFlight("41", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA41"), "controller");
        var leg = _state.Legs("TIA41").Single();
        _state.PutLeg(leg with { GoArounds = LegCommander.MaxReviewGoArounds, ReviewGoArounds = LegCommander.MaxReviewGoArounds });
        (await Run(Verbs.Review, "flight/TIA41", Reviewer("TIA41"), "changes", "the PR's body closes the round's issue")).Ok.ShouldBeTrue();

        (await Run(Verbs.Review, "flight/TIA41", "controller", "pass", "ready anyway")).Error.ShouldBeNull();

        F("TIA41").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task GoAroundsOfALegThatFailedOrStalledDoNotCountTowardsTheReviewCap()
    {
        var flight = await NewFlight("42", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA42"), "controller");
        // Three go-arounds, none of them on the review: the leg went round for its own failures before it was done.
        var leg = _state.Legs("TIA42").Single();
        _state.PutLeg(leg with { GoArounds = 3, ReviewGoArounds = 0 });
        (await Run(Verbs.Review, "flight/TIA42", Reviewer("TIA42"), "changes", "a test is missing")).Ok.ShouldBeTrue();

        // Under the cap, so the node sent the round itself: the leg flies again, counted once on the review, with no card to decide.
        var gone = _state.Legs("TIA42").Single();
        (gone.State, gone.ReviewGoArounds).ShouldBe((LegState.Flying, 1));
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGoAroundOnAReviewsChangesIsCountedApartFromOneOnAFailedLeg()
    {
        var flight = await NewFlight("43", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA43"), "controller");
        (await Run(Verbs.Review, "flight/TIA43", Reviewer("TIA43"), "changes", "a test is missing")).Ok.ShouldBeTrue();

        // The node sent the findings round itself.
        var gone = _state.Legs("TIA43").Single();
        (gone.GoArounds, gone.ReviewGoArounds).ShouldBe((1, 1));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewerOverASpentWindowWaitsSaysUntilWhenAndStartsByItselfOnceItHasReset()
    {
        var flight = await NewFlight("8", "parser");
        await Fly(flight, "parser");
        // Set once the leg is done: with the node's own advance on, finishing it would open the PR before the window is spent.
        _legs.Models = new RoleModels(null);
        Window(95, TimeSpan.FromHours(1));

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA8"), "controller")).Error.ShouldBeNull();

        // The PR is open, and no reviewer yet: the review is kept as none, so nothing reads as reviewed.
        var startedBefore = _workers.Started.Count;
        F("TIA8").PullRequest.ShouldNotBeNull();
        F("TIA8").Review.ShouldBeNull();
        var waits = _state.Cards().Where(c => c.Kind == LegCommander.NextStepKind).ShouldHaveSingleItem();
        (waits.Bin, waits.Subject).ShouldBe((CardBin.Handled, "flight/TIA8"));
        waits.Title.ShouldStartWith("TIA8 waits to start its reviewer: the 5-hour window is 95 % spent");
        (await Run(Verbs.Merge, "flight/TIA8", "controller", "cafe0000")).Error.ShouldBe("TIA8 has not been reviewed; open its PR with the node (flight pr), which starts the review");

        // The sweep says nothing more while it holds.
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(startedBefore);
        _state.Cards().Count(c => c.Kind == LegCommander.NextStepKind).ShouldBe(1);

        Window(4, TimeSpan.FromHours(6));
        await _legs.AdvanceAllAsync(Ct);

        var review = F("TIA8").Review.ShouldNotBeNull();
        (review.State, review.Reviewer).ShouldBe((ReviewState.Reviewing, Reviewer("TIA8")));
        _workers.Started.Last().Name.ShouldBe(Reviewer("TIA8"));
        _workers.Started.Count.ShouldBe(startedBefore + 1);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewerStartedAfterTheWindowLetGoAndHeldAgainInTheSameWindowSaysItsNewWait()
    {
        var flight = await NewFlight("11", "parser");
        await Fly(flight, "parser");
        _legs.Models = new RoleModels(null);
        // One window, one reset, for the whole test: a flicker of the pace under the limit lets the start go, a later round holds it again.
        var resets = DateTimeOffset.UtcNow + TimeSpan.FromHours(1);
        void Read(double used) => _state.PutUsage(new UsageRow { ReadAt = DateTimeOffset.UtcNow, FiveHour = new UsageWindow { UsedPercent = used, ResetsAt = resets } }, authoritative: true);
        Read(95);

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA11"), "controller")).Error.ShouldBeNull();
        _state.Cards().Count(c => c.Kind == LegCommander.NextStepKind).ShouldBe(1);

        // The window lets the reviewer go (a pace that dropped), and it starts.
        Read(50);
        await _legs.AdvanceAllAsync(Ct);
        F("TIA11").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);

        // A later round in the same window is held again: its own card, not the silence of the first line.
        Read(95);
        (await Run(Verbs.StartReview, Verbs.FlightTarget("TIA11"), "controller")).Error.ShouldBeNull();
        F("TIA11").Review.ShouldBeNull();
        _state.Cards().Count(c => c.Kind == LegCommander.NextStepKind && c.Title.Contains("waits to start its reviewer")).ShouldBe(2);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewerOfAPriorityReposFlightUsesItsOwnLimit()
    {
        var flight = await NewFlight("9", "parser");
        await Fly(flight, "parser");
        _legs.Models = new RoleModels(NodeSettings.With(new NodeSettings(), "priority-repos", [flight.Repo]).Settings);
        Window(95, TimeSpan.FromHours(1));

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA9"), "controller")).Error.ShouldBeNull();

        F("TIA9").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        Window(99, TimeSpan.FromHours(1));
        (await Run(Verbs.StartReview, Verbs.FlightTarget("TIA9"), "controller")).Error.ShouldBeNull();
        F("TIA9").Review.ShouldBeNull();
    }
}

/// <summary>Part 3 of ReviewTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class ReviewTests3 : ReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassedPrWithTheBaseMergedInOverASpentWindowKeepsItsPassAndStartsNoReview()
    {
        var flight = await NewFlight("10", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA10"), "controller");
        (await Run(Verbs.Review, "flight/TIA10", Reviewer("TIA10"), "pass", "fine")).Ok.ShouldBeTrue();
        _legs.Models = new RoleModels(null);
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");
        Window(95, TimeSpan.FromHours(1));
        var startedBefore = _workers.Started.Count;

        (await _legs.BringUpToDateAsync("TIA10", Ct)).ShouldBeNull();

        // Only a clean merge of the base moved the head: its pass goes with it, so a spent window leaves it reviewed and starts no review.
        Git(F("TIA10").Worktree, "merge-base", "--is-ancestor", "origin/main", "HEAD");
        var review = F("TIA10").Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Passed);
        review.ReviewedHead.ShouldBe(Git(F("TIA10").Worktree, "rev-parse", "HEAD").Trim());
        _workers.Started.Count.ShouldBe(startedBefore);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABaseMergeThatConflictsIsAbortedAndSaysSo()
    {
        var flight = await NewFlight("7", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");

        (await _legs.BringUpToDateAsync("TIA7", Ct)).ShouldNotBeNull().ShouldContain("conflicts");

        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(head);
        Git(flight.Worktree, "status", "--porcelain").ShouldBeEmpty();
    }

    // A merge that conflicts exits non-zero, and leaves the conflict in the tree for the test to resolve.
    private static void MergeLeavingConflict(string cwd, string other)
    {
        try
        {
            Git(cwd, "-c", "user.email=t@example.com", "-c", "user.name=t", "merge", "-q", "--no-commit", other);
        }
        catch (InvalidOperationException)
        {
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APlaneBehindItsBranchPushedFromElsewhereWithTheConflictResolvedTakesItAndRaisesNoConflict()
    {
        // A second clone and a conflict a person resolves: git's own.
        RealGit();
        var flight = await NewFlight("17", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA17"), "controller");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        // The controller resolves the conflict on another clone and pushes the branch (#344): the plane is behind it.
        var branch = F("TIA17").Branch;
        var elsewhere = Path.Combine(_root, "elsewhere");
        Git(_root, "clone", "-q", Git(Repo, "remote", "get-url", "origin").Trim(), elsewhere);
        Git(elsewhere, "checkout", "-q", branch);
        MergeLeavingConflict(elsewhere, "origin/main");
        File.WriteAllText(Path.Combine(elsewhere, "README.md"), "resolved\n");
        Git(elsewhere, "add", ".");
        Git(elsewhere, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "resolve");
        Git(elsewhere, "push", "-q", "origin", $"HEAD:{branch}");
        var resolved = Git(elsewhere, "rev-parse", "HEAD").Trim();

        (await _legs.BringUpToDateAsync("TIA17", Ct)).ShouldBeNull();

        Git(F("TIA17").Worktree, "rev-parse", "HEAD").Trim().ShouldBe(resolved);
        File.ReadAllText(Path.Combine(F("TIA17").Worktree, "README.md")).Trim().ShouldBe("resolved");
        Open().ShouldNotContain(c => c.Kind == LegCommander.MergeFailed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ABranchThatAlreadyHoldsItsBaseIsPushedWithNoRebase()
    {
        var flight = await NewFlight("18", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        // The base is merged into the branch with the conflict resolved: a rebase of its commits would conflict again.
        var wt = F("TIA18").Worktree;
        Git(wt, "fetch", "-q", "origin");
        MergeLeavingConflict(wt, "origin/main");
        File.WriteAllText(Path.Combine(wt, "README.md"), "resolved\n");
        Git(wt, "add", ".");
        Git(wt, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "merge main");
        var head = Git(wt, "rev-parse", "HEAD").Trim();

        (await _legs.BringUpToDateAsync("TIA18", Ct)).ShouldBeNull();

        Git(wt, "rev-parse", "HEAD").Trim().ShouldBe(head);
        Git(wt, "rev-parse", $"origin/{F("TIA18").Branch}").Trim().ShouldBe(head);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightBehindMainIsMergedUpToDateAndPushedPlainNeverRebased()
    {
        var flight = await NewFlight("11", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA11"), "controller");
        var oldHead = Git(flight.Worktree, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");

        (await _legs.BringUpToDateAsync("TIA11", Ct)).ShouldBeNull();

        var newHead = Git(flight.Worktree, "rev-parse", "HEAD");
        newHead.ShouldNotBe(oldHead);
        // Merged, not rebased: the old head is an ancestor of the new one, so a plain push took it up.
        Git(flight.Worktree, "merge-base", "--is-ancestor", oldHead, newHead);
        Git(flight.Worktree, "merge-base", "--is-ancestor", "origin/main", newHead);
        Git(flight.Worktree, "rev-list", "--parents", "-n", "1", "HEAD").Split(' ').Length.ShouldBe(3);
        Git(flight.Worktree, "ls-remote", "origin", "flight/tia11").ShouldStartWith(newHead);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AFlightAlreadyPushedWhoseBaseNeedsRepairHasTheBaseMergedInAndIsPushedPlainAndReviewedAfreshWithNoGoAround()
    {
        // As PIL126: cut from a feature branch that has landed on main and is no branch on the remote.
        Git(Repo, "switch", "-q", "-c", "feat/landed");
        File.WriteAllText(Path.Combine(Repo, "feature.txt"), "landed\n");
        Git(Repo, "add", ".");
        Git(Repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the feature");
        Git(Repo, "switch", "-q", "main");
        Git(Repo, "cherry-pick", "feat/landed");
        Git(Repo, "push", "-q", "origin", "main");
        var flight = await NewFlight("19", "parser");
        Git(flight.Worktree, "reset", "-q", "--hard", "feat/landed");
        _state.PutFlight(F("TIA19") with { Base = "feat/landed" });
        await Fly(F("TIA19"), "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA19"), "controller")).Error.ShouldBeNull();
        // The PR is open and pushed; the plane then holds history that is not the pushed one and a base that needs repair again.
        Git(flight.Worktree, "reset", "-q", "--hard", "feat/landed");
        File.WriteAllText(Path.Combine(flight.Worktree, "more.txt"), "more\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "more work");
        _state.PutFlight(F("TIA19") with { Base = "feat/landed" });

        (await _legs.BringUpToDateAsync("TIA19", Ct)).ShouldBeNull();

        F("TIA19").Base.ShouldBe("origin/main");
        Git(flight.Worktree, "ls-remote", "origin", "flight/tia19").ShouldStartWith(Git(flight.Worktree, "rev-parse", "HEAD").Trim());
        F("TIA19").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        Open().ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeThatConflictsIsAbortedAndTheLastLegGoesRoundWithTheBriefAndNoCard()
    {
        var flight = await NewFlight("13", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA13"), "controller");
        (await Run(Verbs.Review, "flight/TIA13", Reviewer("TIA13"), "pass", "fine")).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        var started = _workers.Started.Count;
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "CONFLICTING" };
        var checks = new PrChecks(_state, _github, TimeProvider.System, legs: _legs);

        await checks.LookAsync(Ct);

        // Aborted: the plane is clean at the head it had, no merge under way, and nothing was pushed over the remote's.
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(head);
        Git(flight.Worktree, "status", "--porcelain").ShouldBeEmpty();
        File.Exists(Path.Combine(flight.Worktree, ".git", "MERGE_HEAD")).ShouldBeFalse();
        // The node sends no card: the last leg goes round, not counted as a review round, told the conflicting file and the rule.
        Open().ShouldNotContain(c => c.Bin == CardBin.Ring);
        var leg = _state.Legs("TIA13").ShouldHaveSingleItem();
        leg.State.ShouldBe(LegState.Flying);
        (leg.GoArounds, leg.ReviewGoArounds).ShouldBe((1, 0));
        _workers.Started.Count.ShouldBe(started + 1);
        var brief = _workers.Started.Last().Brief;
        brief.ShouldContain("README.md");
        brief.ShouldContain("git merge --no-edit");
        brief.ShouldContain("never a rebase");
        brief.ShouldContain("never --force");
        // Once a head: the next look sends no second worker.
        await checks.LookAsync(Ct);
        _workers.Started.Count.ShouldBe(started + 1);
        _state.Legs("TIA13").ShouldHaveSingleItem().GoArounds.ShouldBe(1);
    }

    [Theory]
    [InlineData("14")]
    [InlineData("15")]
    [Trait("Category", "Slow")]
    public async Task APrOpenedFromAPlaneBehindMainIsBroughtUpToDateBeforeItIsPushed(string number)
    {
        var flight = await NewFlight(number, "parser");
        await Fly(flight, "parser");
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA" + number), "controller")).Error.ShouldBeNull();

        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        Git(Repo, "fetch", "-q", "origin");
        Git(Repo, "ls-remote", "origin", "flight/tia" + number).ShouldStartWith(head);
        Git(flight.Worktree, "merge-base", "--is-ancestor", "origin/main", head);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGoAroundsPushBehindMainIsBroughtUpToDateFirstAndOneThatConflictsIsRefusedLeavingTheLegFlying()
    {
        var flight = await NewFlight("16", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA16"), "controller");
        (await Run(Verbs.Review, "flight/TIA16", Reviewer("TIA16"), "changes", "naming")).Ok.ShouldBeTrue();
        // The node sent the findings round itself, so the leg is flying again with no card to press.
        _workers.Started.Last().Brief.ShouldContain("merge origin/<base> into the plane");
        var worker = _state.Legs("TIA16").Single().Worker.ShouldNotBeNull();

        // Main moves on a file the flight also changed: its finish is refused, the plane undone and the leg still flying.
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        (await Run(Verbs.FinishLeg, Verbs.LegTarget("TIA16", "parser"), worker, "done", "fixed")).Error.ShouldNotBeNull().ShouldContain("conflicts");
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(head);
        Git(flight.Worktree, "status", "--porcelain").ShouldBeEmpty();
        _state.Legs("TIA16").Single().State.ShouldBe(LegState.Flying);

        // Main moves on a file of its own: the finish brings the branch up to date, then pushes it.
        Git(flight.Worktree, "merge", "--no-edit", "-X", "theirs", "origin/main");
        File.WriteAllText(Path.Combine(Repo, "later.txt"), "later\n");
        Git(Repo, "add", ".");
        Git(Repo, "commit", "-q", "-m", "later on main");
        Git(Repo, "push", "-q", "origin", "main");
        (await Run(Verbs.FinishLeg, Verbs.LegTarget("TIA16", "parser"), worker, "done", "fixed")).Error.ShouldBeNull();

        var pushed = Git(flight.Worktree, "rev-parse", "HEAD");
        Git(flight.Worktree, "merge-base", "--is-ancestor", "origin/main", pushed);
        Git(flight.Worktree, "ls-remote", "origin", "flight/tia16").ShouldStartWith(pushed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGoAroundsLegFailedWithItsFixPushedIsFinishedByTheNodeAndReviewedAfresh()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", "20", "Flight 20")).Ok.ShouldBeTrue();
        var flight = _state.Flights().OrderByDescending(f => f.CreatedAt).First();
        (await Run(Verbs.PlanLeg, Verbs.FlightTarget(flight.Code), "controller", "name=parser", "goal=Do it", "done-when=Its check passes",
            "check=dotnet test --filter A", "item=The step")).Ok.ShouldBeTrue();
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller");
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "naming")).Ok.ShouldBeTrue();
        // The node sent the findings round itself, so the leg is flying again with no card to press.
        var leg = _state.Legs(flight.Code).Single();
        var worker = leg.Worker.ShouldNotBeNull();
        var started = _workers.Started.Count;

        // The worker made the fix and pushed it itself, then lost its way at the end and said it failed.
        File.WriteAllText(Path.Combine(flight.Worktree, "fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "the fix");
        Git(flight.Worktree, "push", "-q", "origin", $"HEAD:{flight.Branch}");
        for (var step = 1; step <= leg.Checklist.Count(); step++)
        {
            (await Run(Verbs.Check, Verbs.LegTarget(flight.Code, "parser"), worker, $"{step}")).Ok.ShouldBeTrue();
        }

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "parser"), worker, "failed", "lost my way")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);

        _state.Legs(flight.Code).Single().State.ShouldBe(LegState.Done);
        Open().ShouldNotContain(c => c.Kind == "leg-failed");
        _state.Cards().ShouldContain(c => c.Kind == LegCommander.SelfFinishedKind);
        _workers.Started.Skip(started).Select(w => w.Name).ShouldContain(Reviewer(flight.Code));
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
    }

    [Theory]
    [InlineData("18")]
    [InlineData("19")]
    [Trait("Category", "Slow")]
    public async Task ACommitPushedToTheBranchFromElsewhereDuringAGoAroundIsTakenInNotLost(string number)
    {
        // A second clone pushing to the branch: git's own.
        RealGit();
        var flight = await NewFlight(number, "parser");
        var code = $"TIA{number}";
        var branch = $"flight/tia{number}";
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget(code), "controller");
        (await Run(Verbs.Review, $"flight/{code}", Reviewer(code), "changes", "naming")).Ok.ShouldBeTrue();
        // The node sent the findings round itself, so the leg is flying again with no card to press.
        var worker = _state.Legs(code).Single().Worker.ShouldNotBeNull();

        // GitHub's "Update branch", a committed suggestion or the controller's resolution: a push the node did not make.
        var other = Path.Combine(_root, $"other{number}");
        Git(_root, "clone", "-q", Git(Repo, "remote", "get-url", "origin"), other);
        Git(other, "checkout", "-q", branch);
        File.WriteAllText(Path.Combine(other, "elsewhere.txt"), "elsewhere\n");
        Git(other, "add", ".");
        Git(other, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "pushed from elsewhere");
        Git(other, "push", "-q", "origin", branch);
        var theirs = Git(other, "rev-parse", "HEAD");
        MainMoves();

        var result = await Run(Verbs.FinishLeg, Verbs.LegTarget(code, "parser"), worker, "done", "fixed");

        // Taken in before the update, so the push that follows carries it and no lease or fast-forward rule refuses it.
        result.Error.ShouldBeNull();
        var pushed = Git(flight.Worktree, "ls-remote", "origin", branch).Split('	')[0];
        // A rebase replays the foreign commit under a new id: its file is what shows it was kept.
        Git(flight.Worktree, "cat-file", "-e", $"{pushed}:elsewhere.txt");
        Git(flight.Worktree, "merge-base", "--is-ancestor", "origin/main", pushed);
        File.Exists(Path.Combine(flight.Worktree, "elsewhere.txt")).ShouldBeTrue();
    }

}

/// <summary>Part 4 of ReviewTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class ReviewTests4 : ReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOnAPrBehindMainUpdatesItKeepsItsPassedReviewAndDoesNotCallMerge()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("14");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        MainMoves();

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8]);

        result.Error.ShouldNotBeNull().ShouldContain("is behind its base");
        result.Error.ShouldContain("merge is offered again");
        _github.Merged.ShouldBeEmpty();
        _github.AutoMergeArmed.ShouldBeEmpty();
        var newHead = Git(flight.Worktree, "rev-parse", "HEAD");
        newHead.ShouldNotBe(head);
        Git(flight.Worktree, "merge-base", "--is-ancestor", "origin/main", newHead);
        Git(flight.Worktree, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}").ShouldStartWith(newHead);
        // A clean merge of the base alone: the pass goes to the new head, and the merge waits in the queue for GitHub to show it.
        var review = F(flight.Code).Review.ShouldNotBeNull();
        review.State.ShouldBe(ReviewState.Passed);
        review.ReviewedHead.ShouldBe(newHead.Trim());
        _state.Merges().ShouldHaveSingleItem().State.ShouldBe(MergeEntryState.Checks);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOnAPrBehindMainIntoABaseWithAMergeQueueJoinsTheQueueWithoutMergingMainIn()
    {
        // pilot #507 and #509, 2026-10-30: main merged into each waiting PR at every landing, its checks run again before it joined
        // the queue, which builds it on the latest main anyway.
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("39");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Queue = GhAnswers.MergeQueue("idle", _github.Pr.ShouldNotBeNull().Head);
        MainMoves();

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8]);

        result.Error.ShouldBeNull();
        _github.Merged.ShouldHaveSingleItem();
        // Nothing merged in or pushed: the head reviewed is the head queued (the plane went with the landing, so the remote says).
        // Since PIL1101 the landing also deletes the landed branch on origin once it sits at the merged head, so the remote holds
        // either that head or, when the delete ran, no branch at all; a tip other than the head would be a merge or a push.
        var remote = Git(Repo, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}");
        (remote.Length == 0 || remote.StartsWith(head, StringComparison.Ordinal)).ShouldBeTrue(remote);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOnAnUpToDatePrWithGreenChecksIsQueuedAsBefore()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("15");

        (await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8])).Error.ShouldBeNull();

        _github.Merged.ShouldHaveSingleItem();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnUpdatedHeadWithPendingChecksIsNotQueuedByTheMergeOfferedAgain()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending, 1, 3);
        var (flight, _) = await Passed("16");
        MainMoves();
        (await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8])).Error.ShouldNotBeNull().ShouldContain("is behind its base");

        // The update is pushed and its pass goes to the new head; GitHub shows it, and the merge is offered again.
        var newHead = Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Head = newHead };
        (await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", newHead[..8])).Error.ShouldBeNull();

        // Its checks still run on the new head: armed to merge when they pass, not sent to the queue.
        _github.Merged.ShouldBeEmpty();
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull().ShouldContain(newHead);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOnABehindPrWhosePlaneHoldsAnUncommittedFileIsRefusedWithThatSaidAndNoLegGoesRound()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("38");
        File.WriteAllText(Path.Combine(flight.Worktree, "scratch.txt"), "not committed");
        MainMoves();

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8]);

        result.Error.ShouldNotBeNull().ShouldContain("not committed");
        result.Error.ShouldNotContain("goes around");
        _github.Merged.ShouldBeEmpty();
        _state.Legs(flight.Code).ShouldAllBe(l => l.State == LegState.Done);
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeOnAPrAlreadyInTheQueueIsNotUpdatedWhenMainMovedOn()
    {
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        var (flight, _) = await Passed("37");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        _github.Merge = GhAnswers.MergeState(MergeKinds.Queued, position: 1);
        // A PR GitHub has queued is one whose base has a merge queue, as GitHub reads both.
        _github.Queue = GhAnswers.MergeQueue("queued", _github.Pr.ShouldNotBeNull().Head, 1);
        MainMoves();

        var result = await Run(Verbs.Merge, $"flight/{flight.Code}", "controller", _github.Pr.ShouldNotBeNull().Head[..8]);

        // Still queued, and not pushed: an update would drop it from the queue.
        result.Error.ShouldBeNull();
        _github.Merged.ShouldBeEmpty();
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(head);
        Git(flight.Worktree, "ls-remote", "origin", $"flight/{flight.Code.ToLowerInvariant()}").ShouldStartWith(head);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AMergeWayPushOfRewrittenPushedHistoryTakesTheRemotesCommitsInInsteadOfBeingRefused()
    {
        var flight = await NewFlight("38", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA38"), "controller");
        (await Run(Verbs.Review, "flight/TIA38", Reviewer("TIA38"), "changes", "naming")).Ok.ShouldBeTrue();
        // The node sent the findings round itself, so the leg is flying again with no card to press.
        var worker = _state.Legs("TIA38").Single().Worker.ShouldNotBeNull();

        // The worker amends a commit that is already pushed: the remote's old commit is merged in, so the plain push still goes up.
        var old = Git(flight.Worktree, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(flight.Worktree, "amended.txt"), "amended\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "--amend", "-m", "amended");

        (await Run(Verbs.FinishLeg, Verbs.LegTarget("TIA38", "parser"), worker, "done", "fixed")).Error.ShouldBeNull();
        var pushed = Git(flight.Worktree, "ls-remote", "origin", "flight/tia38").Split('	')[0];
        Git(flight.Worktree, "merge-base", "--is-ancestor", old, pushed);
        File.Exists(Path.Combine(flight.Worktree, "amended.txt")).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APushStillBehindItsBaseAfterTheUpdateIsRefused()
    {
        // A post-merge hook is git's own.
        RealGit();
        var flight = await NewFlight("39", "parser");
        await Fly(flight, "parser");
        MainMoves();
        // A post-merge hook that undoes the merge: the update claims to have run and the branch is still behind.
        var hooks = Path.Combine(Git(flight.Worktree, "rev-parse", "--git-common-dir").Trim(), "hooks");
        Directory.CreateDirectory(hooks);
        var hook = Path.Combine(hooks, "post-merge");
        File.WriteAllText(hook, "#!/bin/sh\ngit reset -q --hard ORIG_HEAD\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        (await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA39"), "controller")).Error.ShouldNotBeNull().ShouldContain("still behind");

        Git(flight.Worktree, "ls-remote", "origin", "flight/tia39").ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheNodesMergeOfAPrBehindMainUpdatesItAndLeavesNoRefusalCard()
    {
        var (flight, _) = await Passed("35");
        _github.Checks = ChoiceStatus.Passing;
        _legs.Models = new RoleModels(new NodeSettings());
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        MainMoves();

        await new PrChecks(_state, _github, TimeProvider.System, _flights, _legs).LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldNotBe(head);
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrChecks.NodeMergeRefused || c.Kind == PrChecks.MergeDropped);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AnArmedMergeAtGreenOnAPrBehindMainUpdatesItAndDropsNoMerge()
    {
        var (flight, _) = await Passed("36");
        _github.Checks = ChoiceStatus.Pending;
        _legs.Models = new RoleModels(new NodeSettings());
        var checks = new PrChecks(_state, _github, TimeProvider.System, _flights, _legs);
        await checks.LookAsync(Ct);
        F(flight.Code).MergeWhenGreen.ShouldNotBeNull();
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        MainMoves();

        _github.Checks = ChoiceStatus.Passing;
        await checks.LookAsync(Ct);

        _github.Merged.ShouldBeEmpty();
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldNotBe(head);
        F(flight.Code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Passed);
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == PrChecks.NodeMergeRefused || c.Kind == PrChecks.MergeDropped);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassedPrWhoseBaseMergeConflictsSendsTheLastLegRoundAndRingsNoOne()
    {
        var flight = await NewFlight("8", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA8"), "controller");
        (await Run(Verbs.Review, "flight/TIA8", Reviewer("TIA8"), "pass", "fine")).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "CONFLICTING" };

        await new PrChecks(_state, _github, TimeProvider.System, legs: _legs).LookAsync(Ct);

        // A passed review under a PR that conflicts is turned to changes as for any done leg sent round; the worker is told the conflict,
        // not "the review asked" (the review of #453), and the round is no review's.
        F("TIA8").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        var leg = _state.Legs("TIA8").ShouldHaveSingleItem();
        leg.State.ShouldBe(LegState.Flying);
        (leg.GoArounds, leg.ReviewGoArounds).ShouldBe((1, 0));
        _workers.Started.Last().Brief.ShouldContain("the PR conflicts with its base");
        Open().ShouldNotContain(c => c.Bin == CardBin.Ring);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APrThatConflictsUnderAReviewAskingForChangesSendsTheLastLegRoundOnceAHead()
    {
        var flight = await NewFlight("9", "parser");
        File.WriteAllText(Path.Combine(flight.Worktree, "README.md"), "theirs\n");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA9"), "controller");
        (await Run(Verbs.Review, "flight/TIA9", Reviewer("TIA9"), "changes", "the parser drops the last line")).Ok.ShouldBeTrue();
        File.WriteAllText(Path.Combine(Repo, "README.md"), "ours\n");
        Git(Repo, "commit", "-qam", "README on main");
        Git(Repo, "push", "-q", "origin", "main");
        _github.Pr = _github.Pr.ShouldNotBeNull() with { Mergeable = "CONFLICTING" };
        var checks = new PrChecks(_state, _github, TimeProvider.System, legs: _legs);

        await checks.LookAsync(Ct);

        var leg = _state.Legs("TIA9").ShouldHaveSingleItem();
        leg.State.ShouldBe(LegState.Flying);
        // The node sent the findings round when the verdict came; the conflict adds none.
        (leg.GoArounds, leg.ReviewGoArounds).ShouldBe((1, 1));
        // Once a head: the same conflicting head looked at again sends no second worker and raises no card.
        var started = _workers.Started.Count;
        await checks.LookAsync(Ct);
        _workers.Started.Count.ShouldBe(started);
        Open().ShouldNotContain(c => c.Bin == CardBin.Ring);
    }

}

/// <summary>Part 5 of ReviewTests: the class is split so its tests run side by side, not one after another.</summary>
public sealed class ReviewTests5 : ReviewTestsBase
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewAskingForChangesOfALegGoneAroundTwiceOffersToFixItsFindingsNamingRound3AndOpus()
    {
        var flight = await NewFlight("2", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA2"), "controller");
        _state.PutLeg(_state.Legs("TIA2").Single() with { GoArounds = 2 });

        (await Run(Verbs.Review, "flight/TIA2", Reviewer("TIA2"), "changes", "the parser drops the last line")).Ok.ShouldBeTrue();

        // The node sent the round itself, a third go-around: the work is kept (the owner, 2026-10-29), the worker runs on Opus at xhigh.
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
        var leg = _state.Legs("TIA2").Single();
        (leg.State, leg.GoArounds).ShouldBe((LegState.Flying, 3));
        var start = _workers.Started.Last();
        (start.Model, start.Effort).ShouldBe(("opus", "xhigh"));
        start.Brief.ShouldContain("the review asked for changes: the parser drops the last line");
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ChangesRingWithAGoAroundWhoseFinishIsReviewedAfreshOrReadyAnyway()
    {
        var flight = await NewFlight("2", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA2"), "controller");

        (await Run(Verbs.Review, "flight/TIA2", Reviewer("TIA2"), "changes", "the parser drops the last line")).Ok.ShouldBeTrue();

        // The node sent the round: the done leg is reopened with the review's words; its finish pushes and starts a fresh review.
        Open().ShouldNotContain(c => c.Kind == LegCommander.ReviewChanges);
        _workers.Started.Last().Brief.ShouldContain("the review asked for changes: the parser drops the last line");
        var reviewsBefore = _workers.Started.Count(s => s.Name == Reviewer("TIA2"));

        File.WriteAllText(Path.Combine(flight.Worktree, "fix.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "keep the last line");
        var worker = _state.Legs("TIA2").Single().Worker.ShouldNotBeNull();
        (await Run(Verbs.FinishLeg, "flight/TIA2/parser", worker, "done", "fixed")).Error.ShouldBeNull();

        _workers.Started.Count(s => s.Name == Reviewer("TIA2")).ShouldBe(reviewsBefore + 1);
        F("TIA2").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        Git(Repo, "ls-remote", "origin", "flight/tia2").ShouldContain(Git(flight.Worktree, "rev-parse", "HEAD"));

        // Asked for changes again, the controller may pass it anyway, from the command line only (#797: no card offers it).
        await Run(Verbs.Review, "flight/TIA2", Reviewer("TIA2"), "changes", Answered("TIA2") + "naming");
        (await Run(Verbs.Review, "flight/TIA2", "controller", "pass", "ready anyway")).Ok.ShouldBeTrue();
        var kept = F("TIA2").Review.ShouldNotBeNull().Report.ShouldNotBeNull();
        kept.ShouldStartWith("ready anyway (passed by controller over: ");
        kept.ShouldContain("naming");
        // The round stores who passed it, so the tail is read from that, never from prose that quotes one (#1140).
        var rounds = F("TIA2").ReviewRounds.ShouldNotBeNull();
        rounds[^1].PassedBy.ShouldBe("controller");
        rounds[^2].PassedBy.ShouldBeNull();
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AReviewThatAsksForChangesLeavesItsPrADraftAndAPassMakesItReadyBeforeTheMergeCard()
    {
        var flight = await NewFlight("4", "parser");
        await Fly(flight, "parser");

        // The PR opens ready, as the review runs on it: nothing is marked until a verdict.
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA4"), "controller");
        _github.DraftCalls.ShouldBeEmpty();

        await Run(Verbs.Review, "flight/TIA4", Reviewer("TIA4"), "changes", "the parser drops the last line");
        _github.DraftCalls.ShouldBe([(71, true)]);

        // A pass of a later round, or the controller's "ready anyway", makes it ready, and only then is the merge offered.
        await Run(Verbs.Review, "flight/TIA4", "controller", "pass", "ready anyway");
        _github.DraftCalls.ShouldBe([(71, true), (71, false)]);
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APassIsKeptOnlyOnceItsPrIsReady()
    {
        var flight = await NewFlight("5", "parser");
        await Fly(flight, "parser");
        await Run(Verbs.OpenPr, Verbs.FlightTarget("TIA5"), "controller");

        // gh could not say: the review stays on, no merge card is raised, and the reviewer may say it again.
        _github.DraftFails = "gh could not mark #71 ready for review: no network";
        (await Run(Verbs.Review, "flight/TIA5", Reviewer("TIA5"), "pass", "fine")).Error.ShouldNotBeNull().ShouldContain("no network");
        F("TIA5").Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        Open().ShouldBeEmpty();

        _github.DraftFails = null;
        (await Run(Verbs.Review, "flight/TIA5", Reviewer("TIA5"), "pass", "fine")).Ok.ShouldBeTrue();
        _github.DraftCalls.ShouldBe([(71, false)]);
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ALegCannotBeNamedReviewAndAReviewerIsNoWorker()
    {
        await NewFlight("3", "parser");
        (await Run(Verbs.PlanLeg, "flight/TIA3", "controller", "name=review", "goal=Do the work", "done-when=Its check passes")).Error.ShouldNotBeNull().ShouldStartWith("review names the flight's reviewer");
        Pilot.Node.Sessions.SessionRoles.Resolve("du1-tia3-review").ShouldBe(new Pilot.Node.Sessions.SessionRoleInfo(SessionRole.Reviewer, "TIA3", null, null));
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task TwoConnectedFlightsLandWithNoPilotOfTheirOwn()
    {
        var first = await NewFlight("10", "core");
        var second = await NewFlight("11", "ui");
        (await Run(Verbs.Connect, Verbs.FlightTarget(second.Code), "controller", first.Code)).Ok.ShouldBeTrue();
        F(second.Code).State.ShouldBe(FlightState.Held);
        (await Run(Verbs.StartLeg, Verbs.LegTarget(second.Code, "ui"), "controller")).Error.ShouldNotBeNull().ShouldContain("held");

        foreach (var (flight, leg) in new[] { (first, "core"), (second, "ui") })
        {
            F(flight.Code).State.ShouldBe(FlightState.Flying);
            await Fly(flight, leg);
            _github.Pr = null;
            (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
            PrHeadAsPushed(flight);
            (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "checked")).Ok.ShouldBeTrue();

            // The controller answers the PR-ready card: the merge, on the head reviewed, lands the flight.
            var card = Open().Single(c => c.Kind == LegCommander.PrReady);
            var merge = card.Choices.Single();
            (await Run(merge.Verb, merge.Target, "controller", merge.Args)).Error.ShouldBeNull();
            await _flights.LandAfterMergeAsync(flight.Code, merge.Args[0], Ct);
            F(flight.Code).State.ShouldBe(FlightState.Landed);
            // The landed card opens its PR, as the merge card did.
            _state.Cards().First(c => c.Kind == "landed" && c.Subject == Verbs.FlightTarget(flight.Code)).Link.ShouldNotBeNull().ShouldBe(F(flight.Code).PullRequestUrl);
        }

        // Landing stopped every session the flight had, so none still held its plane.
        _workers.Stopped.ShouldContain("job00001");
        _workers.Stopped.ShouldContain("job00002");

        // Every session the node started was a leg's worker or a flight's reviewer: no pilot per flight.
        _workers.Started.Select(s => s.Name).ShouldBe(["du1-tia10-core", Reviewer("TIA10"), "du1-tia11-ui", Reviewer("TIA11")]);
        _github.Merged.Count.ShouldBe(2);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGoAroundAnsweredFromTheMergeFailedCardIsPushedAndReviewedAfreshWhenItsLegIsDone()
    {
        var (flight, pr, checks) = await ArmedPassedFlight("31");
        var code = flight.Code;

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3, "build (linux)", "https://github.com/x/tianwen/actions/runs/1/job/2");
        await checks.LookAsync(Ct);
        var card = Open().ShouldHaveSingleItem();
        card.Kind.ShouldBe(LegCommander.MergeFailed);
        _github.AutoMergeDisarmed.ShouldBe([pr.Number]);

        var goAround = card.Choices.Single(c => c.Verb == Verbs.GoAround);
        (await Run(goAround.Verb, goAround.Target, "controller", goAround.Args)).Error.ShouldBeNull();

        // Sent back as the node's own sends are: the PR a draft, the review turned to Changes, no card left offering a stale merge.
        _github.DraftCalls.ShouldContain((pr.Number, true));
        F(code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Changes);
        Open().ShouldBeEmpty();
        _workers.Started.Last().Brief.ShouldContain("checks failed");

        File.WriteAllText(Path.Combine(flight.Worktree, "fix31.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "make the build pass");
        var reviewsBefore = _workers.Started.Count(s => s.Name == Reviewer(code));
        var worker = _state.Legs(code).Single().Worker.ShouldNotBeNull();
        (await Run(Verbs.FinishLeg, Verbs.LegTarget(code, "parser"), worker, "done", "fixed")).Error.ShouldBeNull();

        // The finished go-around went up, and a fresh review reads it: the flight is never left with every leg done and no card.
        Git(Repo, "ls-remote", "origin", "flight/tia31").ShouldContain(Git(flight.Worktree, "rev-parse", "HEAD"));
        _workers.Started.Count(s => s.Name == Reviewer(code)).ShouldBe(reviewsBefore + 1);
        F(code).Review.ShouldNotBeNull().State.ShouldBe(ReviewState.Reviewing);
        // The fix's push starts a fresh CI run on the new head: the failed checks were the old head's (a pass over red CI is refused, #1351).
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Pending);
        (await Run(Verbs.Review, Verbs.FlightTarget(code), Reviewer(code), "pass", "fine now")).Ok.ShouldBeTrue();
        Open().ShouldHaveSingleItem().Kind.ShouldBe(LegCommander.PrReady);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task ADisarmThatFailsKeepsTheArmSoItIsRetriedAndTheNodesBaseMergeRefuses()
    {
        var (flight, pr, checks) = await ArmedPassedFlight("33");
        var code = flight.Code;

        // GitHub shows it conflicting; turning its auto-merge off fails.
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        _github.Merge = GhAnswers.MergeState(MergeKinds.Conflicts, 3, 3);
        _github.DisarmFails = "gh could not turn auto-merge off on #71: HTTP 502";
        await checks.LookAsync(Ct);

        // Still armed on GitHub, so still armed here; the card says why, and the base merge of the same look did not run.
        F(code).MergeWhenGreen.ShouldNotBeNull();
        _github.AutoMergeDisarmed.ShouldBeEmpty();
        Open().Single().Detail.ShouldNotBeNull().ShouldContain("could not be turned off");
        var head = Git(flight.Worktree, "rev-parse", "HEAD");
        (await _legs.BringUpToDateAsync(code, Ct)).ShouldNotBeNull().ShouldContain("could not be turned off");
        Git(flight.Worktree, "rev-parse", "HEAD").ShouldBe(head);

        // GitHub answers again: the next look turns it off.
        _github.DisarmFails = null;
        await checks.LookAsync(Ct);
        _github.AutoMergeDisarmed.ShouldBe([pr.Number]);
        F(code).MergeWhenGreen.ShouldBeNull();
    }

    [Theory]
    [InlineData(MergeKinds.ChangesRequested)]
    [InlineData(MergeKinds.Blocked)]
    [Trait("Category", "Slow")]
    public async Task EveryStateAnArmedMergeLeavesTurnsGitHubsAutoMergeOff(string kind)
    {
        var (flight, pr, checks) = await ArmedPassedFlight("34");

        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Passing, 3, 3);
        _github.Merge = GhAnswers.MergeState(kind, 3, 3, review: kind == MergeKinds.Blocked);
        await checks.LookAsync(Ct);

        _github.AutoMergeDisarmed.ShouldBe([pr.Number]);
        F(flight.Code).MergeWhenGreen.ShouldBeNull();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task APushNeverReachesAPrWhileGitHubsAutoMergeIsArmedOnIt()
    {
        var (flight, pr, checks) = await ArmedPassedFlight("35");
        var code = flight.Code;

        // The failed-check path cleared the arm here although GitHub would not turn its auto-merge off.
        _github.Summary = GhAnswers.ChecksOf(ChoiceStatus.Failing, 2, 3, "build (linux)", null);
        _github.DisarmFails = "gh could not turn auto-merge off on #71: HTTP 502";
        await checks.LookAsync(Ct);
        F(code).MergeWhenGreen.ShouldBeNull();
        _github.AutoMergeArmed.ShouldHaveSingleItem();
        _github.AutoMergeDisarmed.ShouldBeEmpty();
        var card = Open().ShouldHaveSingleItem();
        var goAround = card.Choices.Single(c => c.Verb == Verbs.GoAround);
        var pushedBefore = Git(Repo, "ls-remote", "origin", "flight/tia35");

        // The go-around takes the merge back first, and is refused while GitHub's auto-merge cannot be turned off: no leg flies under an armed PR.
        (await Run(goAround.Verb, goAround.Target, "controller", goAround.Args)).Error.ShouldNotBeNull().ShouldContain("could not be turned off");
        _state.Legs(code).Single().State.ShouldBe(LegState.Done);
        _github.AutoMergeDisarmed.ShouldBeEmpty();

        // Opening the PR again by hand is refused too, and nothing is pushed.
        File.WriteAllText(Path.Combine(flight.Worktree, "fix35.txt"), "fixed\n");
        Git(flight.Worktree, "add", ".");
        Git(flight.Worktree, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "fix");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(code), "controller")).Error.ShouldNotBeNull().ShouldContain("not pushed");
        Git(Repo, "ls-remote", "origin", "flight/tia35").ShouldBe(pushedBefore);

        // GitHub answers again: it is turned off first, and the push goes up.
        _github.DisarmFails = null;
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(code), "controller")).Error.ShouldBeNull();
        _github.AutoMergeDisarmed.ShouldBe([pr.Number]);
        Git(Repo, "ls-remote", "origin", "flight/tia35").ShouldContain(Git(flight.Worktree, "rev-parse", "HEAD"));
    }
}
