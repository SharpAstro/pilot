using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A follow-up in a repo with no PILOT.md is a plain issue (#2089): no label, no flight here or on a peer, nothing held and nothing waited for, and the
/// filing flight lands and is archived with it on its row. A read that failed files nothing and is tried again. All in memory: <c>plainrepo</c> is a
/// sibling clone without the file, beside the flight's repo, on the model of git, with a fake GitHub and a fake peer.
/// </summary>
public sealed class NoPilotMdFollowUpTests : ReviewTestsBase
{
    private const string Why = "the repo has no PILOT.md on main, so it does not fly; run pilot repo setup there and commit the file through a PR";

    private const string Plain = "SharpAstro/plainrepo";

    private const string MergeCommit = "feedbeef00000000feedbeef00000000feedbeef";

    public NoPilotMdFollowUpTests()
    {
        var repo = Path.Combine(_root, "plainrepo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "hello\n");
        Git(repo, "add", ".");
        Git(repo, "-c", "user.email=t@example.com", "-c", "user.name=t", "commit", "-q", "-m", "first");
    }

    [Fact]
    public async Task APackageFollowUpIsAPlainIssueWithNoLabelAndNoFlightHereOrOnAPeerAndHoldsNothing()
    {
        var flight = await Filing();
        var peer = new FakePeer("DE1", "plainrepo");
        _flights.Fleet = new FakeFleet(peer);

        var result = await FollowUp(flight, package: true);

        result.Error.ShouldBeNull();
        var answer = result.Made.ShouldNotBeNull();
        answer.ShouldContain("it is a plain issue and no flight will make this change, as " + Why);
        answer.ShouldContain($"{flight.Code} does not wait for it: finish what this repo can do, or report blocked");
        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.NoFlight, row.Problem).ShouldBe((null, Why, null));
        NothingMadeFor(flight, row.Issue);
        peer.Sent.ShouldBeEmpty();
        row.Line().ShouldContain("a plain issue, no flight will be made");
        StatusMarkdown.Build(_state.Snapshot(), code: flight.Code).ShouldContain("a plain issue, no flight will be made");
        LegCommander.PrBody(F(flight.Code), []).ShouldContain("a plain issue, no flight will be made");
    }

    [Fact]
    public async Task TheFilingFlightLandsAndIsArchivedAndNoVerbOrSweepAsksForTheFlightAgain()
    {
        var flight = await Filing();
        var filed = await FollowUp(flight);
        filed.Made.ShouldNotBeNull().ShouldContain("it is a plain issue");
        filed.Made.ShouldNotContain("does not wait");
        var again = await FollowUp(flight);
        again.Made.ShouldNotBeNull().ShouldContain("nothing filed");
        again.Made.ShouldContain("it is a plain issue");
        var issue = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem().Issue;

        await Landed(flight.Code);
        var sweep = new FollowUpSweep(_state, _github, TimeProvider.System) { IssuesOff = new(TimeProvider.System), EnsureFlights = _flights.EnsureFollowUpFlightsAsync };
        await sweep.SweepAsync(Ct);

        NothingMadeFor(flight, issue);
        _state.Cards().ShouldNotContain(c => c.Kind == FollowUpSweep.LandedKind);
        F(flight.Code).RepoFollowUps.ShouldHaveSingleItem().Flight.ShouldBeNull();
        VerbPreconditions.EnsureFollowUps(F(flight.Code)).ShouldNotBeNull().Why.ShouldContain("plain issue");
        (await new FlightArchiver(_state).WhyNotAsync(F(flight.Code), Ct) ?? "").ShouldNotContain("follow-up");
    }

    [Fact]
    public async Task ATiedIssueIsRecordedAsAPlainIssueAndNoneIsOpened()
    {
        var flight = await Filing();

        var result = await _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker",
            Args = [Plain, "The thing", "", Verbs.IssueFlag, "408", Verbs.PackageFlag],
        }, Ct);

        result.Error.ShouldBeNull();
        result.Made.ShouldNotBeNull().ShouldContain("does not wait for it");
        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        (row.Issue, row.NoFlight).ShouldBe((408, Why));
        _github.IssuesCreated.ShouldBeEmpty();
        NothingMadeFor(flight, 408);
    }

    [Fact]
    public async Task AFailedReadFilesNothingSaysSoAndTheNextTryFilesIt()
    {
        var flight = await Filing();
        FailReads(true);

        var failed = await FollowUp(flight, package: true);

        failed.Ok.ShouldBeFalse();
        failed.Error.ShouldBe("PILOT.md could not be read (fatal: unable to read tree), so nothing was made; try again");
        _github.IssuesCreated.ShouldBeEmpty();
        F(flight.Code).RepoFollowUps.ShouldBeEmpty();

        FailReads(false);
        (await FollowUp(flight, package: true)).Error.ShouldBeNull();
        F(flight.Code).RepoFollowUps.ShouldHaveSingleItem().NoFlight.ShouldBe(Why);
    }

    [Fact]
    public async Task ARowRecordedBeforeTheRuleIsMarkedAtTheLandingWithNoCommentAndNoCard()
    {
        var flight = await Filing();
        Record(flight, new CrossRepoFollowUp { Repo = Plain, Issue = 9, Title = "Old one", At = DateTimeOffset.UtcNow });

        await Landed(flight.Code);

        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.NoFlight, row.Problem).ShouldBe((null, Why, null));
        NothingMadeFor(flight, 9);
        _state.Cards().ShouldNotContain(c => c.Kind == FollowUpSweep.LandedKind);
    }

    [Fact]
    public async Task AReadThatFailsAtTheSweepIsSaidOnTheRowAsksNoPeerAndTheNextOneMarksIt()
    {
        var flight = await Filing();
        Record(flight, new CrossRepoFollowUp { Repo = Plain, Issue = 9, Title = "Old one", Package = true, At = DateTimeOffset.UtcNow });
        var peer = new FakePeer("DE1", "plainrepo");
        _flights.Fleet = new FakeFleet(peer);
        FailReads(true);

        await _flights.EnsureFollowUpFlightsAsync(flight.Code, Ct);

        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        row.NoFlight.ShouldBeNull();
        row.Problem.ShouldNotBeNull().ShouldContain("PILOT.md could not be read");
        peer.Sent.ShouldBeEmpty();

        FailReads(false);
        await _flights.EnsureFollowUpFlightsAsync(flight.Code, Ct);

        var marked = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        (marked.NoFlight, marked.Problem).ShouldBe((Why, null));
        NothingMadeFor(flight, 9);
        peer.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task AReadThatFailsAtTheLandingIsSaidOnTheRowAndAsksNoPeer()
    {
        var flight = await Filing();
        Record(flight, new CrossRepoFollowUp { Repo = Plain, Issue = 9, Title = "Old one", At = DateTimeOffset.UtcNow });
        var peer = new FakePeer("DE1", "plainrepo");
        _flights.Fleet = new FakeFleet(peer);
        FailReads(true);

        await Landed(flight.Code);

        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        row.NoFlight.ShouldBeNull();
        row.Problem.ShouldNotBeNull().ShouldContain("PILOT.md could not be read");
        peer.Sent.ShouldBeEmpty();
    }

    [Fact]
    public async Task APeerThatRefusesForNoPilotMdMarksTheRowAndNoOtherPeerIsAsked()
    {
        const string There = "the repo has no PILOT.md on origin/main, so it does not fly; run pilot repo setup there and commit the file through a PR";
        var flight = await Filing();
        _github.UnclonedRepos.Add("ghostapp");
        var first = new FakePeer("DE1", "ghostapp") { Refusal = "create-flight failed: " + There };
        var second = new FakePeer("DE2", "ghostapp") { Refusal = There };
        _flights.Fleet = new FakeFleet(first, second);
        Record(flight, new CrossRepoFollowUp { Repo = "SharpAstro/ghostapp", Issue = 9, Title = "Old one", Package = true, At = DateTimeOffset.UtcNow });

        await _flights.EnsureFollowUpFlightsAsync(flight.Code, Ct);
        await _flights.EnsureFollowUpFlightsAsync(flight.Code, Ct);

        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.NoFlight, row.Problem).ShouldBe((null, There, null));
        first.Sent.Count.ShouldBe(1);
        second.Sent.ShouldBeEmpty();
        NothingMadeFor(flight, 9);
    }

    [Fact]
    public async Task AFailedLegIsOfferedNoHoldForAFollowUpNoFlightWillMake()
    {
        var flight = await NewFlight("41", "parser");
        (await Run(Verbs.StartLeg, Verbs.LegTarget(flight.Code, "parser"), "controller")).Error.ShouldBeNull();
        await Started(_legs, flight.Code);
        (await FollowUp(flight, package: true)).Error.ShouldBeNull();
        var worker = _state.Legs(flight.Code).Single().Worker.ShouldNotBeNull();

        (await Run(Verbs.FinishLeg, Verbs.LegTarget(flight.Code, "parser"), worker, "failed", "it needs the other repo")).Error.ShouldBeNull();

        var card = Open().Single(c => c.Kind == "leg-failed");
        card.Choices.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.GoAround);
    }

    [Fact]
    public async Task ADeferredReviewPointIsAPlainIssueAtTheMergeAndAFailedReadHoldsTheMergeUntilItReads()
    {
        const string First = "## Blocking\n- A is wrong in Parser.cs:10\n- B is missing a guard in Parser.cs:15\n\n## Not blocking\n- C is a nit in Lexer.cs:3\n- D renames Parser.cs:20, a wider change\n";
        const string Second = "## Earlier points\n| Point | Answer | Where or why |\n|---|---|---|\n| R1.1 | addressed | fix.txt:1 |\n| R1.2 | addressed | fix.txt:1 |\n"
            + "| R1.3 | addressed | fix.txt:1 |\n| R1.4 | deferred: another repo | the rename belongs in SharpAstro/plainrepo |\n";
        var flight = await NewFlight("40", "parser");
        await Fly(flight, "parser");
        (await Run(Verbs.OpenPr, Verbs.FlightTarget(flight.Code), "controller")).Error.ShouldBeNull();
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "changes", First)).Error.ShouldBeNull();
        await FixRound(flight.Code, "fix.txt", "Parser.cs");
        // The read fails from the pass on: the pass-time filing fails quietly, so it is the merge that has to file the point, and holds.
        FailReads(true);
        (await Run(Verbs.Review, Verbs.FlightTarget(flight.Code), Reviewer(flight.Code), "pass", Second)).Error.ShouldBeNull();

        var held = await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head);

        held.Error.ShouldNotBeNull().ShouldContain("PILOT.md could not be read");
        _github.IssuesCreated.ShouldBeEmpty();
        _github.Merged.ShouldBeEmpty();

        FailReads(false);
        (await Run(Verbs.Merge, Verbs.FlightTarget(flight.Code), "controller", _github.PrOrThrow.Head)).Error.ShouldBeNull();

        _github.IssuesCreated.ShouldHaveSingleItem();
        var row = F(flight.Code).RepoFollowUps.ShouldHaveSingleItem();
        (row.Repo, row.Flight, row.NoFlight).ShouldBe((Plain, null, Why));
        _github.IssueLabels.TryGetValue(row.Issue, out var labels);
        (labels?.Keys ?? []).ShouldBeEmpty();
        _github.IssueComments.ShouldContain(c => c.Number == F(flight.Code).PullRequest && c.Body.Contains($"{Plain}#{row.Issue}"));
        _github.Merged.ShouldHaveSingleItem();
    }

    private async Task<FlightRow> Filing()
    {
        (await Run(Verbs.CreateFlight, Verbs.RepoTarget(Repo), "controller", "41", "Flight 41")).Ok.ShouldBeTrue();
        return _state.Flights().Single();
    }

    private Task<CommandResult> FollowUp(FlightRow flight, bool package = false) =>
        _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = Verbs.FlightTarget(flight.Code), Who = "worker",
            Args = package ? [Plain, "The thing", "It is needed.", Verbs.PackageFlag] : [Plain, "The thing", "It is needed."],
        }, Ct);

    private void Record(FlightRow flight, CrossRepoFollowUp followUp) => _state.PutFlight(F(flight.Code) with { RepoFollowUps = [followUp] });

    private async Task Landed(string code)
    {
        var head = Git(F(code).Worktree, "rev-parse", "HEAD");
        _github.Pr = GhAnswers.PullRequestByBranch("merged", number: 7, head: head, url: "https://github.com/x/tianwen/pull/7", mergeCommit: MergeCommit, mergedAt: null);
        await _flights.LandAfterMergeAsync(code, head, Ct);
        F(code).State.ShouldBe(FlightState.Landed);
    }

    private void FailReads(bool fail) =>
        _testGit.Intercept = fail
            ? (args, cwd) => args is ["ls-tree", ..] && Path.GetFileName(cwd) == "plainrepo" ? new GitRun(128, "", "fatal: unable to read tree") : null
            : null;

    // Only the filing flight, holding nothing; the follow-up issue has no label and no comment.
    private void NothingMadeFor(FlightRow filing, int issue)
    {
        var only = _state.Flights().ShouldHaveSingleItem();
        only.Code.ShouldBe(filing.Code);
        only.State.ShouldNotBe(FlightState.Held);
        only.Connections.ShouldBeEmpty();
        only.PeerConnections.ShouldBeEmpty();
        _github.IssueLabels.TryGetValue(issue, out var labels);
        (labels?.Keys ?? []).ShouldBeEmpty();
        _github.IssueComments.ShouldNotContain(c => c.Number == issue);
    }

    private sealed class FakeFleet(params IFleetPeer[] peers) : IFleet
    {
        IReadOnlyList<IFleetPeer> IFleet.Peers() => peers;
    }

    private sealed class FakePeer(string name, string repo) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name.ToLowerInvariant()}.local:47731";

        public bool HasToken => true;

        public bool HasGrant => true;

        public bool InFleet => true;

        /// <summary>The error every create-flight is refused with; null makes the flight.</summary>
        public string? Refusal { get; init; }

        public List<CommandRequest> Sent { get; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => Task.FromResult(new NodeInfo
        {
            WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1, StartedAt = DateTimeOffset.UtcNow,
            DataFolder = "/data", SocketPath = "/sock", Stream = "s", Maintenance = false, AcceptsFleetFlights = true,
        });

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) =>
            Task.FromResult<RepoInfo[]?>([new RepoInfo { Name = repo, Path = "D:/src/" + repo, GitHub = "SharpAstro/" + repo }]);

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => Task.FromResult(new FleetLoad(null, [], []));

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(new CommandResult
            {
                Verb = command.Verb, Target = command.Target, Who = command.Who, Ok = Refusal is null, Error = Refusal, Made = Refusal is null ? "PIL180" : null, Seq = 1,
            });
        }
    }
}
