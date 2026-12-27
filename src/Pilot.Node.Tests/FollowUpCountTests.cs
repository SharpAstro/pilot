using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #1226: the follow-up backlog is visible and limited. The sweep counts each repo's open follow-up issues and those with no flight, status and the
/// digest show the counts, an issue with no flight past a day rings once, the points' lines are tickable, and landing a flight on a follow-up issue ticks the
/// lines its points name and closes the issue when none is left. In-memory node, fake GitHub and a fake TimeProvider.
/// </summary>
public sealed class FollowUpCountTests : ReviewTestsBase
{
    private const string Repo_ = "SharpAstro/tianwen";

    private static readonly DateTimeOffset Start = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);

    private FollowUpSweep Sweep() => new(_state, _github, _time) { IssuesOff = new(_time) };

    /// <summary>A flight of the repo named as GitHub names it, on <paramref name="issue"/>, so the sweep knows the repo.</summary>
    private void FlightOn(int issue, string code)
    {
        _state.PutFlight(new FlightRow
        {
            Code = code, Repo = Repo_, RepoPath = Repo, Issue = issue, Branch = "flight/" + code.ToLowerInvariant(), Worktree = Path.Combine(_root, code), Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        });
    }

    /// <summary>A follow-up issue made <paramref name="age"/> ago, as the label alone, or as its title alone, marks it.</summary>
    private int FollowUp(TimeSpan age, bool labelled = true, string body = "")
    {
        _github.IdeaClock = Start - age;
        var issue = _github.AddIssue(Repo, labelled ? "Follow-up of PIL1: points left" : "Follow-up of PIL2: points left", null, body: body);
        if (labelled)
        {
            _github.IssueLabels.GetOrAdd(issue.Number, _ => [])[DeferredRoutes.FollowUpLabel] = 0;
        }
        return issue.Number;
    }

    [Fact]
    public async Task EachRepoCountsItsOpenFollowUpsByLabelOrTitleAndThoseWithNoFlight()
    {
        var withFlight = FollowUp(TimeSpan.FromHours(2));
        var labelled = FollowUp(TimeSpan.FromHours(2));
        var titled = FollowUp(TimeSpan.FromHours(2), labelled: false);
        _github.AddIssue(Repo, "A plain issue", null);
        FlightOn(withFlight, "SWP1");

        var row = (await Sweep().SweepAsync(Ct)).ShouldNotBeNull();

        var repo = row.Repos.ShouldHaveSingleItem();
        repo.Repo.ShouldBe(Repo_);
        repo.Open.ShouldBe(3);
        repo.NoFlight.ShouldBe([labelled, titled]);
        _state.FollowUps().ShouldNotBeNull().Repos.ShouldBe(row.Repos);
    }

    /// <summary>The repo watch's read of the repo's open issues, as RepoWatch.OpenIssuesOf gives it, taken <paramref name="age"/> before now.</summary>
    private async Task<Func<string, (DateTimeOffset At, MilestoneIssue[] Issues)?>> WatchReadAsync(TimeSpan age)
    {
        var read = (_time.GetUtcNow() - age, await _github.OpenMilestoneIssuesAsync(Repo, Ct));
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Repo));
        return path => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)) == key ? read : null;
    }

    // #1503: the repo watch has just read every open issue of the repo, labels and creation times with them, so the sweep counts the
    // same follow-ups from that read and lists nothing of its own: no issue list, no labelled list, no issue view for a titled one.
    [Fact]
    public async Task AFreshRepoWatchReadGivesTheFollowUpsWithNoListOfTheSweepsOwn()
    {
        var withFlight = FollowUp(TimeSpan.FromHours(2));
        var labelled = FollowUp(TimeSpan.FromHours(2));
        var titled = FollowUp(TimeSpan.FromHours(30), labelled: false);
        _github.AddIssue(Repo, "A plain issue", null);
        FlightOn(withFlight, "SWP1");
        var watched = await WatchReadAsync(TimeSpan.FromMinutes(9));
        var (lists, views) = (_github.IssuesCalls, _github.IssueNowCalls);

        var row = (await new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time), OpenIssues = watched }.SweepAsync(Ct)).ShouldNotBeNull();

        var repo = row.Repos.ShouldHaveSingleItem();
        repo.Open.ShouldBe(3);
        repo.NoFlight.ShouldBe([labelled, titled]);
        (_github.IssuesCalls, _github.IssueNowCalls).ShouldBe((lists, views), "the watch's read stood for the sweep's lists");
        // The titled one is past a day by the creation time the watch read, so it rings as from the sweep's own read.
        _state.Cards().Where(c => c.Kind == FollowUpSweep.RingKind).ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{titled}");
    }

    // A title is anybody's to give. An issue that is only titled as a follow-up counts and rings when somebody with a say in the repo opened it; a label takes such a say itself.
    [Fact]
    public async Task AnIssueOfSomebodyWithNoSayThatIsOnlyTitledSoIsNoFollowUp()
    {
        var titled = FollowUp(TimeSpan.FromHours(30), labelled: false);
        var labelled = FollowUp(TimeSpan.FromHours(30));
        _github.IssueWriters[titled] = "NONE";
        _github.IssueWriters[labelled] = "NONE";
        FlightOn(900, "SWP1");
        var sweep = new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time) };

        (await sweep.SweepAsync(Ct)).ShouldNotBeNull().Repos.ShouldHaveSingleItem().NoFlight.ShouldBe([labelled]);
        await sweep.SweepAsync(Ct);

        _state.Cards().Where(c => c.Kind == FollowUpSweep.RingKind).ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{labelled}");
        _github.IssueWritersAsked.ShouldBe(1, "asked once an hour for an issue, and never for a labelled one");
    }

    // A watch read as old as the sweep's interval, or none of the repo, is not stood in for: the sweep lists the repo itself, as before.
    [Fact]
    public async Task AStaleOrMissingRepoWatchReadIsListedAsBefore()
    {
        var labelled = FollowUp(TimeSpan.FromHours(2));
        FlightOn(900, "SWP1");
        var lists = _github.IssuesCalls;

        var stale = await new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time), OpenIssues = await WatchReadAsync(TimeSpan.FromMinutes(30)) }.SweepAsync(Ct);
        _github.IssuesCalls.ShouldBe(lists + 1);
        stale.ShouldNotBeNull().Repos.ShouldHaveSingleItem().NoFlight.ShouldBe([labelled]);

        var none = await new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time), OpenIssues = _ => null }.SweepAsync(Ct);
        _github.IssuesCalls.ShouldBe(lists + 2);
        none.ShouldNotBeNull().Repos.ShouldHaveSingleItem().NoFlight.ShouldBe([labelled]);
    }

    // #1503: a clone pilot does not work in asks GitHub nothing, as for the repo watch; a flight's repo and a repo a flight recorded a
    // follow-up in are read all the same.
    [Fact]
    public async Task OnlyTheReposPilotWorksInAndThoseAFlightRecordedAFollowUpInAreRead()
    {
        FlightOn(900, "SWP1");
        _state.PutFlight(_state.Flights().Single() with { RepoFollowUps = [new CrossRepoFollowUp { Repo = "SharpAstro/sdlapp", Issue = 5, Title = "Use the new thing", At = Start }] });
        _state.PutRepos(new ReposRow
        {
            Repos =
            [
                new RepoStatus { Name = "tianwen", Path = Repo, GitHub = Repo_ },
                new RepoStatus { Name = "FreeTypeBindings", Path = Path.Combine(_root, "FreeTypeBindings"), GitHub = "SharpAstro/FreeTypeBindings" },
                new RepoStatus { Name = "sdlapp", Path = Path.Combine(_root, "sdlapp"), GitHub = "SharpAstro/sdlapp" },
            ],
        });

        var lists = _github.IssuesCalls;
        await new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time), TrackedRepos = () => [Repo_] }.SweepAsync(Ct);
        (_github.IssuesCalls - lists).ShouldBe(2, "tianwen, which a flight flies, and sdlapp, where one recorded a follow-up; not FreeTypeBindings");

        lists = _github.IssuesCalls;
        await new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time) }.SweepAsync(Ct);
        (_github.IssuesCalls - lists).ShouldBe(3, "with no tracked list, every repo the node knows, as before");
    }

    // #1503: the node restarts on every beta update, and the first sweep came before the repo watch had read anything, so it listed every
    // repo itself; it waits for the watch's first pass.
    [Fact]
    public async Task TheFirstSweepWaitsForTheRepoWatchsFirstPass()
    {
        FollowUp(TimeSpan.FromHours(2));
        FlightOn(900, "SWP1");
        var watched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var sweep = new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time), StartDelay = TimeSpan.Zero, Interval = TimeSpan.FromDays(1), WatchRead = () => watched.Task };

        await sweep.StartAsync(Ct);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        _state.FollowUps().ShouldBeNull("no sweep before the watch's first pass");

        watched.SetResult();
        for (var waited = 0; _state.FollowUps() is null && waited < 200; waited++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), Ct);
        }
        _state.FollowUps().ShouldNotBeNull("the sweep runs once the watch has read").Repos.ShouldHaveSingleItem();
        await sweep.StopAsync(Ct);
    }

    [Fact]
    public async Task AClosedFollowUpIsNotCountedAndARepoWithNoneIsNotListed()
    {
        var number = FollowUp(TimeSpan.FromHours(2));
        FlightOn(900, "SWP1");
        await _github.CloseIssueAsync(Repo, number, "done", Ct);
        _github.Issues.TryRemove(number, out _);
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Repo));
        _github.MilestoneIssuesOf[key][number] = _github.MilestoneIssuesOf[key][number] with { Open = false };

        var row = (await Sweep().SweepAsync(Ct)).ShouldNotBeNull();

        row.Repos.ShouldBeEmpty();
        row.Lines().ShouldBeEmpty();
    }

    [Fact]
    public async Task StatusAndTheDigestShowTheCountsInTheParkedSection()
    {
        var withFlight = FollowUp(TimeSpan.FromHours(2));
        var a = FollowUp(TimeSpan.FromHours(2));
        var b = FollowUp(TimeSpan.FromHours(2), labelled: false);
        FlightOn(withFlight, "SWP1");
        await Sweep().SweepAsync(Ct);
        var line = $"follow-ups  {Repo_}: 3 open, 2 without a flight (#{a}, #{b})";

        PilotCommand.Status(_state.Snapshot()).ShouldContain(line);
        var (_, detail) = new Digest(_state, _time).Compose(Start - TimeSpan.FromHours(12), Start);
        detail.ShouldContain("Parked:");
        detail.ShouldContain($"- {line}");
    }

    [Fact]
    public async Task StatusAndTheDigestSayNothingOfFollowUpsWhenNoRepoHasAnOpenOne()
    {
        FlightOn(900, "SWP1");
        await Sweep().SweepAsync(Ct);

        PilotCommand.Status(_state.Snapshot()).ShouldNotContain("follow-ups");
        new Digest(_state, _time).Compose(Start - TimeSpan.FromHours(12), Start).Detail.ShouldNotContain("follow-ups");
    }

    [Fact]
    public async Task AnIssueWithNoFlightRingsOnceAfterADayNamingTheIssueAndTheCommand()
    {
        var number = FollowUp(TimeSpan.FromHours(23));
        FlightOn(900, "SWP1");
        var sweep = Sweep();

        await sweep.SweepAsync(Ct);
        _state.Cards().Where(c => c.Kind == FollowUpSweep.RingKind).ShouldBeEmpty();

        _time.Advance(TimeSpan.FromHours(2));
        await sweep.SweepAsync(Ct);
        _time.Advance(TimeSpan.FromHours(6));
        await sweep.SweepAsync(Ct);
        await new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time) }.SweepAsync(Ct);

        var card = _state.Cards().Where(c => c.Kind == FollowUpSweep.RingKind).ShouldHaveSingleItem();
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Subject.ShouldBe($"follow-up:{Repo_}#{number}");
        card.Title.ShouldContain($"#{number}");
        card.Detail.ShouldNotBeNull().ShouldContain($"mcp__pilot__flight_create {number} --repo {Repo_}");
    }

    [Fact]
    public async Task NoRingForAnIssueUnderADayOldOrOneThatHasAFlight()
    {
        var young = FollowUp(TimeSpan.FromHours(3));
        var old = FollowUp(TimeSpan.FromDays(3));
        FlightOn(old, "SWP1");

        await Sweep().SweepAsync(Ct);
        _time.Advance(TimeSpan.FromHours(10));
        await Sweep().SweepAsync(Ct);

        _state.Cards().Where(c => c.Kind == FollowUpSweep.RingKind).ShouldBeEmpty();
        young.ShouldBeGreaterThan(0);
    }

    /// <summary>
    /// A repo GitHub says has issues disabled is not asked again for a day: such repos failed every sweep, 48 reads and error lines a day
    /// each on DE1 (2026-11-30). Another failure is asked again next sweep, as before.
    /// </summary>
    [Fact]
    public async Task ARepoWithIssuesDisabledIsNotAskedAgainForADay()
    {
        FlightOn(900, "SWP1");
        _github.OpenIssuesFail = "gh could not list the issues: the 'SharpAstro/tianwen' repository has disabled issues";
        var sweep = Sweep();
        await sweep.SweepAsync(Ct);
        var asked = _github.IssuesCalls;
        asked.ShouldBeGreaterThan(0);

        await sweep.SweepAsync(Ct);
        _github.IssuesCalls.ShouldBe(asked, "not asked again within the day");

        _time.Advance(sweep.IssuesOff.For + TimeSpan.FromMinutes(1));
        await sweep.SweepAsync(Ct);
        _github.IssuesCalls.ShouldBeGreaterThan(asked, "asked again once the day is over");

        // Still disabled then, so it is off for another day: the sweeps after the re-ask do not ask again.
        var reAsked = _github.IssuesCalls;
        await sweep.SweepAsync(Ct);
        await sweep.SweepAsync(Ct);
        _github.IssuesCalls.ShouldBe(reAsked, "off for another day once asked again and still disabled");

        // Another failure, on a sweep that has not met it, is asked every sweep.
        var fresh = Sweep();
        _github.OpenIssuesFail = "offline";
        var before = _github.IssuesCalls;
        await fresh.SweepAsync(Ct);
        await fresh.SweepAsync(Ct);
        _github.IssuesCalls.ShouldBe(before + 2, "another failure is asked again every sweep");
    }

    [Fact]
    public async Task ARepoGitHubCannotBeReadKeepsItsLastCountAndTheSweepGoesOn()
    {
        FollowUp(TimeSpan.FromHours(2));
        FlightOn(900, "SWP1");
        await Sweep().SweepAsync(Ct);
        _github.OpenIssuesFail = "offline";
        _github.MilestoneIssuesOf.Clear();

        await Sweep().SweepAsync(Ct);

        _state.FollowUps().ShouldNotBeNull().Repos.ShouldHaveSingleItem().Open.ShouldBe(1);
    }

    [Fact]
    public async Task ARepoThatTurnedItsIssuesOffDropsItsRowAndSettlesItsRings()
    {
        FollowUp(TimeSpan.FromHours(23));
        FlightOn(900, "SWP1");
        var sweep = Sweep();
        await sweep.SweepAsync(Ct);
        _time.Advance(TimeSpan.FromHours(2));
        await sweep.SweepAsync(Ct);
        _state.Cards(openOnly: true).Where(c => c.Kind == FollowUpSweep.RingKind).ShouldHaveSingleItem();

        _github.OpenIssuesFail = "the 'SharpAstro/tianwen' repository has disabled issues";
        _github.MilestoneIssuesOf.Clear();
        _time.Advance(TimeSpan.FromMinutes(1));
        await sweep.SweepAsync(Ct);
        var asked = _github.IssuesCalls;

        await sweep.SweepAsync(Ct);

        _github.IssuesCalls.ShouldBe(asked, "the repo was left unread");
        _state.FollowUps().ShouldNotBeNull().Repos.ShouldBeEmpty();
        _state.Cards(openOnly: true).Where(c => c.Kind == FollowUpSweep.RingKind).ShouldBeEmpty();
    }

    [Fact]
    public async Task ARepoAnotherReaderMarkedOffIsNotAskedAndItsRowAndRingsAreSettled()
    {
        FollowUp(TimeSpan.FromHours(23));
        FlightOn(900, "SWP1");
        var sweep = Sweep();
        await sweep.SweepAsync(Ct);
        _time.Advance(TimeSpan.FromHours(2));
        await sweep.SweepAsync(Ct);
        _state.Cards(openOnly: true).Where(c => c.Kind == FollowUpSweep.RingKind).ShouldHaveSingleItem();
        _state.FollowUps().ShouldNotBeNull().Repos.ShouldHaveSingleItem();
        var asked = _github.IssuesCalls;

        // As the design mirror would have: the shared record has the repo off before this sweep meets the answer.
        sweep.IssuesOff.Noted("SharpAstro/tianwen", "the 'SharpAstro/tianwen' repository has disabled issues").ShouldBeTrue();
        _time.Advance(TimeSpan.FromMinutes(1));
        await sweep.SweepAsync(Ct);

        _github.IssuesCalls.ShouldBe(asked, "the repo was not asked");
        _state.FollowUps().ShouldNotBeNull().Repos.ShouldBeEmpty();
        _state.Cards(openOnly: true).Where(c => c.Kind == FollowUpSweep.RingKind).ShouldBeEmpty();
    }

    [Fact]
    public void EachPointOfTheBodyHasOneTickableLineAfterItsHeadingAndKeepsItsBullets()
    {
        var items = new[]
        {
            new ReviewFollowUp.Item("R1.3", "the lexer in Lexer.cs:3 wants a rewrite", "larger than the flight", "a flight on it"),
            new ReviewFollowUp.Item("R1.4", "the rename touches every caller", "larger than the flight", "a flight on it"),
        };

        var lines = ReviewFollowUp.Points(items).ReplaceLineEndings("\n").Split('\n');

        lines.Count(l => l.StartsWith("- [ ] ", StringComparison.Ordinal)).ShouldBe(2);
        var first = Array.FindIndex(lines, l => l.StartsWith("### R1.3: Lexer.cs:3", StringComparison.Ordinal));
        lines[first + 1].ShouldBe("- [ ] `R1.3`");
        lines[first + 2].ShouldStartWith("- Found: ");
        lines[first + 3].ShouldStartWith("- Why it was left: ");
        lines[first + 4].ShouldStartWith("- What would settle it: ");
        lines[Array.FindIndex(lines, l => l.StartsWith("### R1.4", StringComparison.Ordinal)) + 1].ShouldBe("- [ ] `R1.4`");
    }

    [Fact]
    public void TickTicksOnlyTheLinesItsKeysNameAndCountsWhatIsLeft()
    {
        var body = "### R1.3: a\n- [ ] `R1.3`\n- Found: x\n\n### R1.4: b\n- [ ] `R1.4`\n- Found: y\n";

        var (ticked, count, left, boxes) = ReviewFollowUp.Tick(body, ["r1.3"]);

        count.ShouldBe(1);
        left.ShouldBe(1);
        boxes.ShouldBeTrue();
        ticked.ShouldContain("- [x] `R1.3`");
        ticked.ShouldContain("- [ ] `R1.4`");
        ReviewFollowUp.Tick(ticked, ["R1.4"]).Left.ShouldBe(0);
        ReviewFollowUp.Tick("An older body: R1.3 is the point\n", ["R1.3"]).HasBoxes.ShouldBeFalse();
    }

    private const string TwoPoints = "### R1.3: a\n- [ ] `R1.3`\n- Found: x\n\n### R1.4: b\n- [ ] `R1.4`\n- Found: y\n";

    private const string Answers = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n";

    /// <summary>A flight on the follow-up issue, flown with <paramref name="report"/>, its PR merged on GitHub and the landing seen by the checks.</summary>
    private async Task<string> Landed(int issue, string report)
    {
        var flight = await NewFlight(issue.ToString(), "parser");
        await Fly(flight, "parser", report: report);
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", "fine")).Ok.ShouldBeTrue();
        _github.Pr = _github.PrOrThrow with { State = "MERGED" };
        await new PrChecks(_state, _github, TimeProvider.System, _flights).LookAsync(Ct);
        F(flight.Code).State.ShouldBe(FlightState.Landed);
        return flight.Code;
    }

    [Fact]
    public async Task LandingTicksThePointsItsReportMadeAndLeavesTheIssueOpenWhileALineIsLeft()
    {
        var issue = FollowUp(TimeSpan.FromHours(2), body: TwoPoints);

        await Landed(issue, "did R1.3\n\n" + Answers + "| R1.3 | addressed | Lexer.cs:3 |\n");

        var body = _github.IssueBodies[issue];
        body.ShouldContain("- [x] `R1.3`");
        body.ShouldContain("- [ ] `R1.4`");
        _github.ClosedIssues.ShouldBeEmpty();
    }

    [Fact]
    public async Task LandingClosesTheIssueWhenItsLastLineIsTicked()
    {
        var issue = FollowUp(TimeSpan.FromHours(2), body: TwoPoints);

        var code = await Landed(issue, "did both\n\n" + Answers + "| R1.3 | addressed | Lexer.cs:3 |\n| R1.4 | not work | the rename is a taste |\n");

        var body = _github.IssueBodies[issue];
        body.ShouldContain("- [x] `R1.3`");
        body.ShouldContain("- [x] `R1.4`");
        _github.ClosedIssues.ShouldBe([(issue, $"Landed in #{F(code).PullRequest} ({code}).")]);
    }

    [Fact]
    public async Task AnOlderFollowUpIssueWithNoCheckboxLineIsLeftAsItIsAndClosesAsAnyIssueDoes()
    {
        var issue = FollowUp(TimeSpan.FromHours(2), body: "### R1.3: a\n- Found: x\n");

        await Landed(issue, "did R1.3\n\n" + Answers + "| R1.3 | addressed | Lexer.cs:3 |\n");

        _github.IssueBodies.ContainsKey(issue).ShouldBeFalse();
        _github.ClosedIssues.Select(c => c.Number).ShouldBe([issue]);
    }

    [Fact]
    public async Task AnIssueThatIsNoFollowUpClosesAsBefore()
    {
        _github.IdeaClock = Start;
        var plain = _github.AddIssue(Repo, "A plain issue", null, body: TwoPoints).Number;

        await Landed(plain, "did R1.3\n\n" + Answers + "| R1.3 | addressed | Lexer.cs:3 |\n");

        _github.IssueBodies.ContainsKey(plain).ShouldBeFalse();
        _github.ClosedIssues.Select(c => c.Number).ShouldBe([plain]);
    }

    private const string Namespaced = "### PIL12:R1.3: a\n- [ ] `PIL12:R1.3`\n- Found: x\n\n### PIL12:R1.4: b\n- [ ] `PIL12:R1.4`\n- Found: y\n";

    [Fact]
    public void ThePointsOfAFlightAreKeyedWithItsCodeAndTheBodyTellsHowToReport()
    {
        var flight = new FlightRow { Code = "PIL12", Repo = Repo_, RepoPath = Repo, Issue = 1, Branch = "b", Worktree = "w", Base = "main", State = FlightState.Flying, CreatedAt = Start };
        var body = ReviewFollowUp.Body(flight, [new ReviewFollowUp.Item("R1.2", "in A.cs:1", "later", "a flight")]);

        body.ShouldContain("- [ ] `PIL12:R1.2`");
        body.ShouldContain("### PIL12:R1.2: A.cs:1");
        body.IndexOf("`## Earlier points` heading", StringComparison.Ordinal).ShouldBeInRange(0, body.IndexOf("### ", StringComparison.Ordinal));
        body.ShouldContain("| PIL12:R1.2 | addressed | file:line |");
    }

    [Fact]
    public async Task AReviewAnswerOfTheFollowUpFlightsOwnTicksNothingOfTheIssue()
    {
        var issue = FollowUp(TimeSpan.FromHours(2), body: TwoPoints);
        var flight = await NewFlight(issue.ToString(), "parser");
        await Fly(flight, "parser", report: "did nothing of the issue");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "## Blocking\n- the guard is missing in Parser.cs:20\n\n## Not blocking\n- a nit in Lexer.cs:3\n")).Error.ShouldBeNull();
        // The node sends the fix round itself; the worker's finish starts the second review.
        await FixRound(flight.Code, "fix.txt", "Parser.cs");
        var rows = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | Parser.cs:20 |\n| R1.2 | addressed | Lexer.cs:3 |\n| R1.3 | addressed | Lexer.cs:3 |\n";
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", rows)).Error.ShouldBeNull();
        _github.Pr = _github.PrOrThrow with { State = "MERGED" };
        await new PrChecks(_state, _github, TimeProvider.System, _flights).LookAsync(Ct);

        _github.IssueBodies.ContainsKey(issue).ShouldBeFalse();
        _github.ClosedIssues.ShouldBeEmpty();
    }

    private const string LeftAndNote = "### PIL12:L2.1: a\n- [ ] `PIL12:L2.1`\n- Found: x\n\n### PIL12:N2.1: b\n- [ ] `PIL12:N2.1`\n- Found: y\n";

    [Fact]
    public async Task ALeftPointAndANoteKeyTickTheirLinesAndABareLKeyOfAnotherFlightTicksNone()
    {
        var bare = FollowUp(TimeSpan.FromHours(2), body: LeftAndNote);
        await Landed(bare, "did\n\n" + Answers + "| L2.1 | addressed | x.cs:1 |\n");
        _github.IssueBodies.ContainsKey(bare).ShouldBeFalse();

        var issue = FollowUp(TimeSpan.FromHours(2), body: LeftAndNote);
        await Landed(issue, "did\n\n" + Answers + "| PIL12:L2.1 | addressed | x.cs:1 |\n| PIL12:N2.1 | not work | nothing to do here |\n");
        var body = _github.IssueBodies[issue];
        body.ShouldContain("- [x] `PIL12:L2.1`");
        body.ShouldContain("- [x] `PIL12:N2.1`");
    }

    [Fact]
    public async Task ABareKeyOfAnotherFlightsLegTicksNoNamespacedLineAndTheNamespacedKeyDoes()
    {
        var issue = FollowUp(TimeSpan.FromHours(2), body: Namespaced);

        await Landed(issue, "did\n\n" + Answers + "| R1.3 | addressed | Lexer.cs:3 |\n");
        _github.IssueBodies.ContainsKey(issue).ShouldBeFalse();
        _github.ClosedIssues.ShouldBeEmpty();

        var second = FollowUp(TimeSpan.FromHours(2), body: Namespaced);
        await Landed(second, "did\n\n" + Answers + "| PIL12:R1.3 | addressed | Lexer.cs:3 |\n");
        var body = _github.IssueBodies[second];
        body.ShouldContain("- [x] `PIL12:R1.3`");
        body.ShouldContain("- [ ] `PIL12:R1.4`");
        _github.ClosedIssues.ShouldBeEmpty();
    }

    [Fact]
    public async Task APointALaterRoundAddsLandsInTheIssueBodyWhereTheTickReadsItAndKeepsTheIssueOpen()
    {
        var existing = FollowUp(TimeSpan.FromHours(2), body: "### PIL1:R1.3: a\n- [x] `PIL1:R1.3`\n- Found: x\n");
        var flight = await NewFlight("40", "parser");
        await Fly(flight, "parser");
        _state.PutFlight(F(flight.Code) with { FollowUpIssue = existing, FollowUpPoints = ["R1.3"], FollowUpFlight = "PIL99" });
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", "## Blocking\n- the guard is missing in Parser.cs:20\n- the lexer wants a rewrite\n")).Error.ShouldBeNull();
        // The node sends the fix round itself; the worker's finish starts the second review.
        await FixRound(flight.Code, "fix.txt", "Parser.cs");
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass",
            "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n| R1.2 | deferred: larger than the flight | the lexer wants a rewrite |\n")).Error.ShouldBeNull();

        (await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head)).Error.ShouldBeNull();

        var body = _github.IssueBodies[existing];
        body.ShouldContain("- [x] `PIL1:R1.3`");
        body.ShouldContain($"- [ ] `{flight.Code}:R1.2`");
        _github.IssueComments.ShouldNotContain(c => c.Number == existing);
        var (_, _, left, _) = ReviewFollowUp.Tick(body, []);
        left.ShouldBe(1);
    }

    [Fact]
    public async Task TheSweepReadsATitleOnlyIssuesCreationTimeOncePerIssueNotOncePerSweep()
    {
        FlightOn(1, "PIL1");
        FollowUp(TimeSpan.FromHours(2), labelled: false);
        var sweep = new FollowUpSweep(_state, _github, _time) { IssuesOff = new(_time) };
        _github.IssueNowCalls = 0;

        await sweep.SweepAsync(Ct);
        await sweep.SweepAsync(Ct);

        _github.IssueNowCalls.ShouldBe(1);
    }

    // ---- One ring for the fleet (the follow-up rings were raised by every node, and a dismiss on one left the other's) ----

    private sealed class OnePeerFleet(FlightRow[] flights, Exception? fails = null, bool inFleet = true) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [new Peer(flights, fails, inFleet)];

        private sealed class Peer(FlightRow[] flights, Exception? fails, bool inFleet) : IFleetPeer
        {
            public bool InFleet => inFleet;

            public string Name => "DE1";

            public string Endpoint => "de1.local:47731";

            public bool HasGrant => true;

            public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

            public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => fails is null ? Task.FromResult(new FleetLoad(null, flights)) : throw fails;

            public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }

    private FollowUpSweep SweepOn(string machine, IFleet? fleet = null) => new(_state, _github, _time) { IssuesOff = new(_time), Machine = machine, Fleet = () => fleet };

    /// <summary>The repo's pull requests were last read by <paramref name="by"/>.</summary>
    private void ReadBy(string by) =>
        _state.PutPullRequests(new PullRequestsRow { ReadAt = Start, RepoReads = [new PullRequestRepoRead(Repo_, Start, by)] });

    private CardRow[] OpenRings() => [.. _state.Cards(openOnly: true).Where(c => c.Kind == FollowUpSweep.RingKind)];

    [Fact]
    public async Task OnlyTheNodeThatReadsTheReposPullRequestsRingsForItsFollowUps()
    {
        var number = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        ReadBy("DE1");

        await SweepOn("SE1").SweepAsync(Ct);
        OpenRings().ShouldBeEmpty();
        // Still counted here, so status and the digest show it on every node.
        _state.FollowUps().ShouldNotBeNull().Repos.ShouldHaveSingleItem().NoFlight.ShouldBe([number]);

        await SweepOn("DE1").SweepAsync(Ct);
        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{number}");
    }

    [Fact]
    public async Task AFlightOnAnotherNodeCountsAndRingsNothing()
    {
        var number = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        var theirs = new FlightRow
        {
            Code = "SWP9", Repo = "tianwen", RepoPath = "/de1/tianwen", Issue = number, Branch = "flight/swp9", Worktree = "/de1/swp9", Base = "main",
            State = FlightState.Flying, CreatedAt = Start,
        };

        var row = (await SweepOn("SE1", new OnePeerFleet([theirs])).SweepAsync(Ct)).ShouldNotBeNull();

        row.Repos.ShouldHaveSingleItem().NoFlight.ShouldBeEmpty();
        OpenRings().ShouldBeEmpty();
    }

    [Fact]
    public async Task ARingClosesOnceItsIssueHasAFlightOrAnotherNodeRingsForTheRepo()
    {
        var first = FollowUp(TimeSpan.FromDays(2));
        var second = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        var sweep = SweepOn("SE1");
        await sweep.SweepAsync(Ct);
        OpenRings().Length.ShouldBe(2);

        // The first gains a flight: its ring closes, the second's stays.
        FlightOn(first, "SWP2");
        await sweep.SweepAsync(Ct);
        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{second}");

        // DE1 reads the repo now: this node's ring closes, as DE1 rings for it.
        ReadBy("DE1");
        await sweep.SweepAsync(Ct);
        OpenRings().ShouldBeEmpty();
    }

    private async Task CloseIssueAsync(int number)
    {
        await _github.CloseIssueAsync(Repo, number, "done", Ct);
        _github.Issues.TryRemove(number, out _);
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Repo));
        _github.MilestoneIssuesOf[key][number] = _github.MilestoneIssuesOf[key][number] with { Open = false };
    }

    [Fact]
    public async Task ARingClosesOnceItsIssueClosedWhetherOrNotAnotherFollowUpIsStillOpen()
    {
        var only = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        var sweep = SweepOn("SE1");
        await sweep.SweepAsync(Ct);
        OpenRings().ShouldHaveSingleItem();

        // The repo's last open follow-up closes: no open follow-up left, the ring still closes.
        await CloseIssueAsync(only);
        await sweep.SweepAsync(Ct);
        OpenRings().ShouldBeEmpty();

        var first = FollowUp(TimeSpan.FromDays(2));
        var second = FollowUp(TimeSpan.FromDays(2));
        await sweep.SweepAsync(Ct);
        OpenRings().Length.ShouldBe(2);

        await CloseIssueAsync(first);
        await sweep.SweepAsync(Ct);
        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{second}");
    }

    [Fact]
    public async Task AGrantedPeerThatDoesNotAnswerHoldsTheRingsAndTheyAreNotLostWhenItDoes()
    {
        var number = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        var sweep = SweepOn("SE1", new OnePeerFleet([], new IOException("peer is down")));

        await sweep.SweepAsync(Ct);
        OpenRings().ShouldBeEmpty();

        var up = SweepOn("SE1", new OnePeerFleet([]));
        await up.SweepAsync(Ct);
        OpenRings().ShouldHaveSingleItem();

        // Ownership moves away and back: the ring closed in between rings again.
        ReadBy("DE1");
        await up.SweepAsync(Ct);
        OpenRings().ShouldBeEmpty();
        ReadBy("SE1");
        await up.SweepAsync(Ct);
        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{number}");
    }

    /// <summary>Nor does one that is only commanded from here and is away.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APeerThatLetsThisMachineInNoMoreHoldsNoRing(bool inFleet)
    {
        var number = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");

        await SweepOn("SE1", new OnePeerFleet([], inFleet ? new NotPairedException(NodeClient.RefusedHeldGrant("DE1")) : new IOException("peer is down"), inFleet)).SweepAsync(Ct);

        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{number}");
    }

    /// <summary>One that is only commanded from here says that it flies the issue. That keeps no ring back, closes none, and is no flight in the count.</summary>
    [Fact]
    public async Task AMachineOutsideTheFleetKeepsNoRingBackByAFlightItLists()
    {
        var number = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        FlightRow[] theirs = [new() { Code = "SWP9", Repo = "tianwen", RepoPath = "/vm1/tianwen", Issue = number, Branch = "flight/swp9", Worktree = "/vm1/swp9", Base = "main", State = FlightState.Flying, CreatedAt = Start }];

        var row = (await SweepOn("SE1", new OnePeerFleet(theirs, inFleet: false)).SweepAsync(Ct)).ShouldNotBeNull();
        await SweepOn("SE1", new OnePeerFleet(theirs, inFleet: false)).SweepAsync(Ct);

        row.Repos.ShouldHaveSingleItem().NoFlight.ShouldBe([number]);
        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{number}");
    }

    /// <summary>GitHub's word for it counts: an issue with the label of a machine that is only commanded from here may be flown there, so its ring waits as it does for a machine that is away, and not for good.</summary>
    [Fact]
    public async Task AnIssueWithTheLabelOfAMachineOutsideTheFleetRingsLaterOnly()
    {
        var sweep = SweepOn("SE1", new OnePeerFleet([]));
        var (young, old, here) = (FollowUp(TimeSpan.FromDays(2)), FollowUp(sweep.RingAfter + sweep.PeerGrace + TimeSpan.FromHours(1)), FollowUp(TimeSpan.FromDays(2)));
        foreach (var (number, node) in new[] { (young, "VM1"), (old, "VM1"), (here, "DE1") })
        {
            _github.IssueLabels.GetOrAdd(number, _ => [])[PilotMarks.NodeLabel(node)] = 0;
        }
        FlightOn(900, "SWP1");

        await sweep.SweepAsync(Ct);

        // DE1 is of the fleet and answered: it flies none of them.
        OpenRings().Select(r => r.Subject).ShouldBe([$"follow-up:{Repo_}#{old}", $"follow-up:{Repo_}#{here}"], ignoreOrder: true);
    }

    /// <summary>
    /// The hold has a bound (#1248 N2.1): a granted peer that stays away (a laptop shut for the week) holds an issue's ring only until the issue is past
    /// RingAfter and PeerGrace; then it rings all the same, and a younger issue is still held.
    /// </summary>
    [Fact]
    public async Task APeerAwayPastTheGraceNoLongerHoldsAnOldIssuesRing()
    {
        var old = FollowUp(TimeSpan.FromDays(5));
        var young = FollowUp(TimeSpan.FromDays(2));
        FlightOn(900, "SWP1");
        var sweep = SweepOn("SE1", new OnePeerFleet([], new IOException("peer is down")));

        await sweep.SweepAsync(Ct);

        OpenRings().ShouldHaveSingleItem().Subject.ShouldBe($"follow-up:{Repo_}#{old}", "past a day and three more, the peer away holds it no longer");
        OpenRings().ShouldNotContain(c => c.Subject == $"follow-up:{Repo_}#{young}");
    }
}
