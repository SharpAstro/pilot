using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The reservations of CI jobs and who keeps them (PIL987), over fakes and a fake clock.</summary>
public sealed class CiReservationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private static (CiReservations Reservations, FakeGitHub Github, CiCapacityTests.FakeTime Time) Setup(int share = 16, int flightJobs = 0)
    {
        var time = new CiCapacityTests.FakeTime(T0);
        var github = new FakeGitHub { CiRepos = [new CiRepo("O/r", "main", T0.AddHours(-1))] };
        github.CiRunsByRepo["O/r"] = flightJobs == 0 ? [] : [new CiCountRun(1, 1, "pull_request", "flight/A1", "ha", "in_progress")];
        if (flightJobs > 0)
        {
            github.CiJobsByRun[1] = [.. Enumerable.Range(0, flightJobs).Select(_ => new CiCountJob("in_progress", null, false))];
        }
        return (new CiReservations(new CiCountReader(github, time), time, () => share), github, time);
    }

    [Fact]
    public async Task TwoNodesAskingAtOnceForTenJobsWithSixteenFreeGetOneYesAndOneNo()
    {
        var (reservations, _, _) = Setup();
        var answers = await Task.WhenAll(
            reservations.ReserveAsync("O/r", "flight/A1", "h1", 10, "SE1", CancellationToken.None),
            reservations.ReserveAsync("O/r", "flight/B1", "h2", 10, "DE1", CancellationToken.None));
        answers.Count(a => a.Fits).ShouldBe(1);
        answers.Single(a => !a.Fits).Words.ShouldBe("CI has 6 of 16 free, the run needs 10 jobs");
        reservations.ReservedJobs.ShouldBe(10);
    }

    [Fact]
    public async Task AskingAgainForTheSameCommitReplacesItsReservation()
    {
        var (reservations, _, _) = Setup();
        (await reservations.ReserveAsync("O/r", "flight/A1", "h1", 10, "SE1", CancellationToken.None)).Fits.ShouldBeTrue();
        (await reservations.ReserveAsync("O/r", "flight/A1", "h1", 12, "SE1", CancellationToken.None)).Fits.ShouldBeTrue();
        reservations.ReservedJobs.ShouldBe(12);
    }

    [Fact]
    public async Task AReservationGoesOnceItsRunShowsInTheCount()
    {
        var (reservations, github, time) = Setup();
        (await reservations.ReserveAsync("O/r", "flight/A1", "h1", 10, "SE1", CancellationToken.None)).Fits.ShouldBeTrue();
        // The run for that commit now shows, with its jobs counted by the count itself.
        github.CiRunsByRepo["O/r"] = [new CiCountRun(5, 1, "pull_request", "flight/A1", "h1", "queued")];
        github.CiJobsByRun[5] = [.. Enumerable.Range(0, 10).Select(_ => new CiCountJob("queued", null, false))];
        time.Now = T0.AddSeconds(31);
        var next = await reservations.ReserveAsync("O/r", "flight/B1", "h2", 6, "SE1", CancellationToken.None);
        // Counted once, as the run's 10 jobs, not 20: 6 are free.
        next.Fits.ShouldBeTrue();
        next.Words.ShouldBe("CI has 6 of 16 free");
        reservations.Held.Select(r => r.Head).ShouldBe(["h2"]);
    }

    [Fact]
    public async Task AReservationGoesAfterFiveMinutes()
    {
        var (reservations, _, time) = Setup();
        await reservations.ReserveAsync("O/r", "flight/A1", "h1", 16, "SE1", CancellationToken.None);
        time.Now = T0.AddMinutes(4).AddSeconds(59);
        reservations.ReservedJobs.ShouldBe(16);
        time.Now = T0.AddMinutes(5);
        reservations.ReservedJobs.ShouldBe(0);
        (await reservations.ReserveAsync("O/r", "flight/B1", "h2", 16, "DE1", CancellationToken.None)).Fits.ShouldBeTrue();
    }

    [Fact]
    public async Task ANoCountIsNoReservation()
    {
        var time = new CiCapacityTests.FakeTime(T0);
        var reservations = new CiReservations(new CiCountReader(new FakeGitHub { CiRepos = null }, time), time, () => 16);
        var verdict = await reservations.ReserveAsync("O/r", "flight/A1", "h1", 1, "SE1", CancellationToken.None);
        verdict.ShouldBe(new CiCapacity.Verdict(false, "the CI count could not be read"));
        reservations.Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task FlightJobsAlreadyLiveCountAgainstTheShare()
    {
        var (reservations, _, _) = Setup(flightJobs: 12);
        (await reservations.ReserveAsync("O/r", "flight/B1", "h2", 5, "SE1", CancellationToken.None)).Fits.ShouldBeFalse();
        (await reservations.ReserveAsync("O/r", "flight/B1", "h2", 4, "SE1", CancellationToken.None)).Fits.ShouldBeTrue();
    }

    private static CommandResult Result(CommandRequest c, bool ok, string? error = null, string? way = null) =>
        new() { Verb = c.Verb, Target = c.Target, Who = c.Who ?? "", Seq = 0, Ok = ok, Error = error, Way = way };

    private sealed class Peer(string name) : IFleetPeer
    {
        public string Name => name;

        public string Endpoint => $"{name}.local:1";

        public bool HasGrant => true;

        public bool InFleet { get; set; } = true;

        public Func<CommandRequest, CommandResult> Answer { get; set; } = c => Result(c, true);

        public List<CommandRequest> Sent { get; } = [];

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(Answer(command));
        }
    }

    private sealed class FakeFleet(params IFleetPeer[] all) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => all;
    }

    private static CiKeeper Keeper(string self, IFleet? fleet, out CiReservations local)
    {
        var (reservations, _, _) = Setup();
        local = reservations;
        return new CiKeeper(self, reservations, () => fleet);
    }

    [Fact]
    public async Task TheNodeWithTheLowestNameThatAnswersKeepsTheReservations()
    {
        var de1 = new Peer("DE1");
        var keeper = Keeper("SE1", new FakeFleet(de1), out var local);
        keeper.KeeperName().ShouldBe("DE1");
        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).Fits.ShouldBeTrue();
        de1.Sent.ShouldHaveSingleItem().Verb.ShouldBe(Verbs.CiReserve);
        de1.Sent[0].Args.ShouldBe(["O/r", "flight/A1", "h1", "4"]);
        local.Held.ShouldBeEmpty();
        // A keeper's refusal is the answer, in its words.
        de1.Answer = c => Result(c, false, CiKeeper.Marker + "CI full (16 of 16 in use)");
        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).ShouldBe(new CiCapacity.Verdict(false, "CI full (16 of 16 in use)"));
    }

    [Fact]
    public async Task AMachineOutsideTheFleetKeepsNoReservationsAndIsAskedForNone()
    {
        var outside = new Peer("AA1") { InFleet = false };
        var keeper = Keeper("SE1", new FakeFleet(outside), out var local);

        keeper.KeeperName().ShouldBe("SE1");
        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).Fits.ShouldBeTrue();
        outside.Sent.ShouldBeEmpty();
        local.Held.ShouldHaveSingleItem().By.ShouldBe("SE1");

        outside.InFleet = true;
        keeper.KeeperName().ShouldBe("AA1");
    }

    [Fact]
    public async Task ALateKeeperAnswerIsAskedAgainByTheSameIdAndGivesItsVerdictAndASilentOneIsANoSayingItTookIt()
    {
        var calls = 0;
        var de1 = new Peer("DE1")
        {
            Answer = c => ++calls == 1 ? throw new PeerAnswerLateException("DE1", TimeSpan.FromSeconds(8)) : Result(c, false, CiKeeper.Marker + "CI full (16 of 16 in use)"),
        };
        var keeper = Keeper("SE1", new FakeFleet(de1), out _);

        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).ShouldBe(new CiCapacity.Verdict(false, "CI full (16 of 16 in use)"));
        de1.Sent.Count.ShouldBe(2);
        de1.Sent.Select(c => c.RequestId).Distinct().ShouldHaveSingleItem().ShouldNotBeNull().ShouldEndWith("@DE1");

        de1.Answer = _ => throw new PeerAnswerLateException("DE1", TimeSpan.FromSeconds(8));
        var silent = await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None);
        silent.Fits.ShouldBeFalse();
        silent.Words.ShouldContain("DE1 took the reservation and has not answered");
    }

    [Fact]
    public async Task ThisNodeKeepsThemWhenItIsTheLowestOrItsLowerPeersAreAway()
    {
        var away = new Peer("AA1") { Answer = _ => throw new PeerAwayException("AA1", T0) };
        var keeper = Keeper("SE1", new FakeFleet(away, new Peer("ZZ1")), out var local);
        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).Fits.ShouldBeTrue();
        local.Held.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task APeerThatDoesNotKnowTheVerbIsNoKeeper()
    {
        var old = new Peer("AA1") { Answer = c => Result(c, false, "ci-reserve is not understood") };
        var keeper = Keeper("SE1", new FakeFleet(old), out var local);
        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).Fits.ShouldBeTrue();
        local.Held.ShouldHaveSingleItem();
        keeper.KeeperName().ShouldBe("SE1");
        old.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task APeerPassedOverForARefusalWithoutTheMarkerIsAskedAgainAfterHalfAnHour()
    {
        // A handler that threw, or no grant from this node: no marker, so passed over, but not for the node's whole life.
        var (reservations, _, time) = Setup();
        var flaky = new Peer("AA1") { Answer = c => Result(c, false, "ci-reserve is taken from another node of the fleet, under its grant") };
        var keeper = new CiKeeper("SE1", reservations, () => new FakeFleet(flaky));
        (await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None)).Fits.ShouldBeTrue();
        keeper.KeeperName().ShouldBe("SE1");

        time.Now += CiKeeper.PassedOverFor - TimeSpan.FromMinutes(1);
        keeper.KeeperName().ShouldBe("SE1");
        time.Now += TimeSpan.FromMinutes(1);
        keeper.KeeperName().ShouldBe("AA1", "the pass-over ended, so the lowest node is asked again");
    }

    [Fact]
    public async Task ANodeThatCannotAskTheKeeperGetsANoThatSaysSo()
    {
        var down = new Peer("AA1") { Answer = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "connection refused") };
        var keeper = Keeper("SE1", new FakeFleet(down), out var local);
        var verdict = await keeper.ReserveAsync("O/r", "flight/A1", "h1", 4, CancellationToken.None);
        verdict.ShouldBe(new CiCapacity.Verdict(false, "CI keeper AA1 could not be asked"));
        local.Held.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheKeeperAnswersAPeersAskFromItsArguments()
    {
        var keeper = Keeper("SE1", null, out var local);
        var asked = new CommandRequest { Verb = Verbs.CiReserve, Target = Verbs.NodeTarget, Who = "DE1", Args = ["O/r", "flight/A1", "h1", "10"] };
        CommandResult Complete(string? error, string? way) => Result(asked, error is null, error, way);
        (await keeper.HandleAsync(asked, Complete, CancellationToken.None)).Ok.ShouldBeTrue();
        local.Held.ShouldHaveSingleItem().By.ShouldBe("DE1");
        var refused = await keeper.HandleAsync(asked with { Args = ["O/r", "flight/B1", "h2", "10"] }, Complete, CancellationToken.None);
        refused.Ok.ShouldBeFalse();
        refused.Error.ShouldStartWith(CiKeeper.Marker);
        (await keeper.HandleAsync(asked with { Args = ["O/r"] }, Complete, CancellationToken.None)).Ok.ShouldBeFalse();
    }
}
