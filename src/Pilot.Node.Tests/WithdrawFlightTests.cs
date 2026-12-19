using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// withdraw-flight ends a mistaken flight that never did any work (PIL1111): refused, naming what it found, for a landed flight, a PR, commits
/// past its base or changes not committed; otherwise the row and legs go through a journaled event, the code is free again and a Handled card
/// says who withdrew it and why. Two live flights on one issue raise a card that offers it for the newer.
/// </summary>
public sealed class WithdrawFlightTests : LegCommanderTestsBase
{
    private Task<CommandResult> Create(int issue, bool anyway = false, string? why = null) =>
        _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.CreateFlight, Target = Verbs.RepoTarget(Repo), Who = "tests", Why = why,
            Args = anyway ? [issue.ToString(), "Work", Verbs.AnywayFlag] : [issue.ToString(), "Work"],
        }, Ct);

    private Task<CommandResult> Withdraw(string code, params string[] why) =>
        _flights.RunAsync(new CommandRequest { Verb = Verbs.WithdrawFlight, Target = Verbs.FlightTarget(code), Args = why, Who = "owner" }, Ct);

    private async Task<FlightRow> Fresh(int issue = 1)
    {
        (await Create(issue)).Ok.ShouldBeTrue();
        return _state.Flights().Single(f => f.Issue == issue);
    }

    private async Task<(FlightRow A, FlightRow B, FlightRow C)> Chain()
    {
        var a = await Fresh(1);
        var b = await Fresh(2);
        var c = await Fresh(3);
        _state.PutFlight(b with { State = FlightState.Held, Connections = [a.Code] });
        _state.PutFlight(c with { State = FlightState.Held, Connections = [b.Code] });
        return (a, b, c);
    }

    private FlightRow Row(string code) => _state.Flights().Single(f => f.Code == code);

    [Fact]
    public async Task WithdrawingTheMiddleOfAChainLeavesTheNextWaitingForTheFirst()
    {
        var (a, b, c) = await Chain();

        (await Withdraw(b.Code, "mistake")).Ok.ShouldBeTrue();

        Row(c.Code).Connections.ShouldBe([a.Code]);
        Row(c.Code).State.ShouldBe(FlightState.Held);
        var card = _state.Cards().Single(x => x.Kind == FlightCommander.ConnectionWithdrawnKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Subject.ShouldBe($"flight/{c.Code}");
        card.Detail.ShouldNotBeNull().ShouldContain($"{b.Code} was withdrawn: {c.Code} waits for {a.Code} now");
        card.Detail.ShouldNotContain("landed");
    }

    [Fact]
    public async Task WithdrawingTheFirstOfAChainLetsTheNextFly()
    {
        var (a, b, _) = await Chain();

        (await Withdraw(a.Code, "mistake")).Ok.ShouldBeTrue();

        Row(b.Code).Connections.ShouldBeEmpty();
        Row(b.Code).State.ShouldBe(FlightState.Flying);
        var card = _state.Cards().Single(x => x.Kind == FlightCommander.ConnectionWithdrawnKind);
        card.Detail.ShouldNotBeNull().ShouldContain($"{a.Code} was withdrawn: {b.Code} no longer waits for it and flies now");
        card.Detail.ShouldNotContain("landed");
        _state.Cards().ShouldNotContain(x => x.Kind == FlightCommander.ConnectionReleasedKind);
    }

    [Fact]
    public async Task TheMiddleFlightsPeerAndPackageWaitsPassToTheNextOneOnce()
    {
        var (a, b, c) = await Chain();
        var peer = new PeerConnection { Code = "DEV9", Node = "DE1", Since = DateTimeOffset.UtcNow };
        var package = new PackageWait { Id = "Lib.Core", Line = "1.0", Producer = "LIB1", Since = DateTimeOffset.UtcNow };
        _state.PutFlight(Row(b.Code) with { PeerConnections = [peer], PackageWaits = [package] });
        _state.PutFlight(Row(c.Code) with { PeerConnections = [peer] });

        (await Withdraw(b.Code, "mistake")).Ok.ShouldBeTrue();

        var next = Row(c.Code);
        next.Connections.ShouldBe([a.Code]);
        next.PeerConnections.Count(p => p.Code == "DEV9").ShouldBe(1);
        next.PackageWaits.Select(w => w.Id).ShouldBe(["Lib.Core"]);
        next.State.ShouldBe(FlightState.Held);
    }

    [Fact]
    public async Task TwoFlightsWaitingForTheWithdrawnOneBothTakeOverItsWaits()
    {
        var (a, b, c) = await Chain();
        var d = await Fresh(4);
        _state.PutFlight(d with { State = FlightState.Held, Connections = [b.Code] });

        (await Withdraw(b.Code, "mistake")).Ok.ShouldBeTrue();

        Row(c.Code).Connections.ShouldBe([a.Code]);
        Row(d.Code).Connections.ShouldBe([a.Code]);
        _state.Cards().Count(x => x.Kind == FlightCommander.ConnectionWithdrawnKind).ShouldBe(2);
    }

    [Fact]
    public async Task AFreshFlightIsWithdrawnItsRowIsGoneItsCodeIsFreeAndAHandledCardSaysWhoAndWhy()
    {
        var flight = await Fresh();

        var result = await Withdraw("TIA1", "made", "by", "mistake");

        result.Ok.ShouldBeTrue(result.Error);
        result.Made.ShouldBe("TIA1");
        _state.Flights().ShouldBeEmpty();
        _state.Legs("TIA1").ShouldBeEmpty();
        _state.ArchivedFlightRows().ShouldBeEmpty();
        FlightCodes.Next("TIA", 1, _state.Flights(), _state.ArchivedFlightRows()).ShouldBe("TIA1");
        var card = _state.Cards().Single(c => c.Kind == FlightCommander.WithdrawnKind);
        card.Bin.ShouldBe(CardBin.Handled);
        card.Title.ShouldBe("TIA1 withdrawn by owner: made by mistake");
        card.Detail.ShouldNotBeNull().ShouldContain("Why: made by mistake");
        flight.State.ShouldNotBe(FlightState.Landed);
        new Digest(_state, TimeProvider.System).Compose(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(1)).Detail.ShouldNotContain("TIA1:");
    }

    [Fact]
    public async Task TheWithdrawalSurvivesARestartOfTheNodeFromItsJournal()
    {
        await Fresh();
        (await Withdraw("TIA1", "mistake")).Ok.ShouldBeTrue();

        var restarted = new NodeState(_journal, TimeProvider.System);

        restarted.Flights().ShouldBeEmpty();
    }

    [Fact]
    public async Task AWhyIsRequired()
    {
        await Fresh();

        var result = await Withdraw("TIA1");

        result.Error.ShouldNotBeNull().ShouldContain("needs a why");
        _state.Flights().Length.ShouldBe(1);
    }

    // #1929: a commander that can reach GitHub, over the same state, so the close-issue flag has a tracker to close on.
    private Task<CommandResult> WithdrawAndClose(string code, params string[] why) =>
        new FlightCommander(_state, new Planes(_git), TimeProvider.System, _workers, _github).RunAsync(
            new CommandRequest { Verb = Verbs.WithdrawFlight, Target = Verbs.FlightTarget(code), Args = [Verbs.CloseIssueArg, .. why], Who = "owner" }, Ct);

    [Fact]
    public async Task TheCloseIssueFlagWithdrawsTheFlightAndClosesItsIssueWithACommentNamingWhoAndWhy()
    {
        await Fresh();

        var result = await WithdrawAndClose("TIA1", "already", "done", "on", "main");

        result.Ok.ShouldBeTrue(result.Error);
        _state.Flights().ShouldBeEmpty();
        var (number, comment) = _github.ClosedIssues.ShouldHaveSingleItem();
        number.ShouldBe(1);
        comment.ShouldContain("TIA1");
        comment.ShouldContain("owner");
        comment.ShouldContain("already done on main");
        _state.Cards().Single(c => c.Kind == FlightCommander.WithdrawnKind).Detail.ShouldNotBeNull().ShouldContain("was closed");
    }

    [Fact]
    public async Task ATrackerThatCannotCloseSaysSoOnTheCardAndTheFlightIsWithdrawnAnyway()
    {
        await Fresh();
        _github.CloseIssueFails = "gh refused: the token cannot close issues";

        var result = await WithdrawAndClose("TIA1", "mistake");

        result.Ok.ShouldBeTrue(result.Error);
        _state.Flights().ShouldBeEmpty();
        _github.ClosedIssues.ShouldBeEmpty();
        var detail = _state.Cards().Single(c => c.Kind == FlightCommander.WithdrawnKind).Detail.ShouldNotBeNull();
        detail.ShouldContain("is left open");
        detail.ShouldContain("the token cannot close issues");
    }

    [Fact]
    public async Task WithoutTheFlagTheIssueIsNotClosed()
    {
        await Fresh();

        (await Withdraw("TIA1", "mistake")).Ok.ShouldBeTrue();

        _github.ClosedIssues.ShouldBeEmpty();
    }

    [Fact]
    public async Task ALandedFlightIsRefused()
    {
        var flight = await Fresh();
        _state.PutFlight(flight with { State = FlightState.Landed });

        var result = await Withdraw("TIA1", "mistake");

        result.Error.ShouldNotBeNull().ShouldContain("TIA1 has landed");
        _state.Flights().Length.ShouldBe(1);
    }

    [Fact]
    public async Task AFlightWithAPrIsRefusedNamingIt()
    {
        var flight = await Fresh();
        _state.PutFlight(flight with { PullRequest = 77 });

        var result = await Withdraw("TIA1", "mistake");

        result.Error.ShouldNotBeNull().ShouldContain("PR #77");
        _state.Flights().Length.ShouldBe(1);
    }

    [Fact]
    public async Task AFlightWhoseMergedPrIsKnownIsRefusedNamingIt()
    {
        var flight = await Fresh();
        _state.PutFlight(flight with { MergedPullRequest = 78 });

        var result = await Withdraw("TIA1", "mistake");

        result.Error.ShouldNotBeNull().ShouldContain("#78");
        _state.Flights().Length.ShouldBe(1);
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the modelled git has no plane folder to read commits from
    public async Task AFlightWithCommitsPastItsBaseIsRefusedNamingThemAndKeepsItsPlane()
    {
        RealGit();
        var flight = await Fresh();
        // A commit that changes a file: an empty one holds no work and is read as in the base by content.
        File.WriteAllText(Path.Combine(flight.Worktree, "work.txt"), "work\n");
        Git(flight.Worktree, "add", "work.txt");
        Commit(flight.Worktree, "did some work");

        var result = await Withdraw("TIA1", "mistake");

        result.Error.ShouldNotBeNull().ShouldContain("1 commit past");
        result.Error.ShouldContain("did some work");
        _state.Flights().Length.ShouldBe(1);
        Directory.Exists(flight.Worktree).ShouldBeTrue();
    }

    [Fact]
    [Trait("Category", "Slow")] // real git: the plane is removed by git's own worktree command
    public async Task AFlightWhosePlaneIsGoneButWhoseBranchHoldsACommitIsRefusedAndKeepsTheBranch()
    {
        RealGit();
        var flight = await Fresh();
        File.WriteAllText(Path.Combine(flight.Worktree, "work.txt"), "work\n");
        Git(flight.Worktree, "add", "work.txt");
        Commit(flight.Worktree, "unpushed work");
        Git(Repo, "worktree", "remove", "--force", flight.Worktree);
        Directory.Exists(flight.Worktree).ShouldBeFalse();

        var result = await Withdraw("TIA1", "mistake");

        result.Error.ShouldNotBeNull().ShouldContain("unpushed work");
        Git(Repo, "branch", "--list", flight.Branch).ShouldNotBeEmpty();
        _state.Flights().Length.ShouldBe(1);
    }

    private static FlightOnHold LabelledHold() => new() { Reason = "waiting", Since = DateTimeOffset.UnixEpoch, By = "owner", Labelled = true };

    [Fact]
    public async Task AHoldLabelTheWithdrawnFlightPutOnItsIssueIsTakenOffWithIt()
    {
        _flights.Trackers = new Trackers([new GitHubTracker(_github)]);
        var flight = await Fresh();
        _github.SetIssueLabels(1, PilotMarks.Hold);
        _state.PutFlight(flight with { OnHold = LabelledHold() });

        var result = await Withdraw("TIA1", "mistake");

        result.Ok.ShouldBeTrue(result.Error);
        _github.IssueLabels[1].Keys.ShouldNotContain(PilotMarks.Hold);
    }

    [Fact]
    public async Task AHoldLabelStaysWhenASiblingFlightOfTheIssueStillFlies()
    {
        _flights.Trackers = new Trackers([new GitHubTracker(_github)]);
        await Fresh();
        (await Create(1, anyway: true, why: "second take")).Ok.ShouldBeTrue();
        var newer = _state.Flights().Single(f => f.Code == "TIA1a");
        _github.SetIssueLabels(1, PilotMarks.Hold);
        _state.PutFlight(newer with { OnHold = LabelledHold() });

        var result = await Withdraw("TIA1a", "mistake");

        result.Ok.ShouldBeTrue(result.Error);
        _state.Flights().Select(f => f.Code).ShouldBe(["TIA1"]);
        _github.IssueLabels[1].Keys.ShouldContain(PilotMarks.Hold);
    }

    [Fact]
    public async Task TheWithdrawnCardNamesTheIssueOnceInItsSubjectAndFirstLine()
    {
        await Fresh();

        (await Withdraw("TIA1", "mistake")).Ok.ShouldBeTrue();

        var card = _state.Cards().Single(c => c.Kind == FlightCommander.WithdrawnKind);
        card.Subject.ShouldBe("issue #1");
        card.Detail.ShouldNotBeNull().ShouldStartWith("Work (#1): owner withdrew TIA1");
        card.Detail.ShouldNotContain("#1 #1");
    }

    /// <summary>
    /// PIL1486: the real withdrawal names the flight's highest card id in its card, and a flight created again with the freed code reads it
    /// there and numbers on past it, so the writer and the reader are held to each other.
    /// </summary>
    [Fact]
    public async Task AFlightCreatedAgainWithAWithdrawnOnesCodeNumbersItsCardsPastTheWithdrawnOnesHighest()
    {
        await Fresh();
        _state.RaiseCard(CardBin.Ring, "a", "flight/TIA1", "one");
        var last = _state.RaiseCard(CardBin.Ring, "b", "flight/TIA1/leg-one", "two");
        CardIds.TryParse(last.Id, out var of, out var ranTo).ShouldBeTrue();
        of.ShouldBe("TIA1");

        (await Withdraw("TIA1", "mistake")).Ok.ShouldBeTrue();
        _state.Cards().ShouldNotContain(c => c.Subject.StartsWith("flight/TIA1", StringComparison.Ordinal));
        _state.Cards().Single(c => c.Kind == FlightCommander.WithdrawnKind).Detail.ShouldNotBeNull().ShouldEndWith($"Its cards ran to {last.Id}.");
        (await Fresh()).Code.ShouldBe("TIA1");

        var next = _state.RaiseCard(CardBin.Ring, "c", "flight/TIA1", "three");

        CardIds.TryParse(next.Id, out of, out var n).ShouldBeTrue();
        of.ShouldBe("TIA1");
        n.ShouldBeGreaterThan(ranTo);
    }

    [Fact]
    public async Task ADuplicateMadeAnywayRaisesOneCardOfferingToWithdrawTheNewer()
    {
        await Fresh();
        (await Create(1, anyway: true, why: "the first took the wrong approach")).Ok.ShouldBeTrue();

        var card = _state.Cards().Single(c => c.Kind == FlightCommander.DuplicateFlightsKind);

        card.Bin.ShouldBe(CardBin.ForYou);
        card.Subject.ShouldBe("flight/TIA1a");
        var withdraw = card.Choices.Single(c => c.Verb == Verbs.WithdrawFlight);
        (withdraw.Label, withdraw.Target).ShouldBe(("Withdraw TIA1a", "flight/TIA1a"));
        withdraw.Args.ShouldNotBeEmpty();

        // The button's own command withdraws the newer one and leaves the other flying.
        var result = await _flights.RunAsync(new CommandRequest { Verb = withdraw.Verb, Target = withdraw.Target, Args = withdraw.Args, Who = "owner" }, Ct);

        result.Ok.ShouldBeTrue(result.Error);
        _state.Flights().Select(f => f.Code).ShouldBe(["TIA1"]);
    }

    /// <summary>The plane folder and the branch of a withdrawn flight are gone, on git itself.</summary>
    [Fact]
    [Trait("Category", "Slow")] // real git: the plane is made and removed by git's own worktree commands
    public async Task AWithdrawnFlightsPlaneFolderAndBranchAreGoneOnRealGit()
    {
        RealGit();
        var flight = await Fresh();
        Directory.Exists(flight.Worktree).ShouldBeTrue();
        Git(Repo, "branch", "--list", flight.Branch).ShouldNotBeEmpty();

        var result = await Withdraw("TIA1", "mistake");

        result.Ok.ShouldBeTrue(result.Error);
        Directory.Exists(flight.Worktree).ShouldBeFalse();
        Git(Repo, "branch", "--list", flight.Branch).ShouldBeEmpty();
        _state.Flights().ShouldBeEmpty();
    }
}
