using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The leg-failed card of a flight with a <c>--package</c> follow-up offers to hold the flight for it (PIL1552, #1552 defect 2): pressing it makes the
/// follow-up's flight when it has none, connects the failed flight to it and puts the leg back to planned, so it starts again, with the pin bumped, once the
/// package is on nuget.org. The follow-up's flight is a row seeded on this node (its landing is the filing of #1552's first leg, which has its own tests);
/// the node's own state, fake workers, fake GitHub and fake feed, with no real process but where a test says it needs git.
/// </summary>
public sealed class FollowUpHoldTests() : LegHoldTestsBase(flightsGitHub: true)
{
    private const string Failed = "the parser trips on a bug in Drawboard.Core";

    private static CrossRepoFollowUp Record(string? flight = null, string? node = null, bool package = true, int issue = 5) =>
        new() { Repo = "SharpAstro/Drawboard.Core", Issue = issue, Title = "Fix the thing", Package = package, Flight = flight, Node = node, At = Start };

    private FlightRow FollowUpFlight(string code = "COR1", FlightState state = FlightState.Flying)
    {
        var row = new FlightRow
        {
            Code = code, Repo = "Drawboard.Core", RepoPath = Core, Issue = 5, Branch = $"flight/{code.ToLowerInvariant()}", Worktree = Path.Combine(Core, code), Base = "main",
            State = state, CreatedAt = Start,
        };
        _state.PutFlight(row);
        return row;
    }

    private FlightRow Filing => _state.Flights().Single(f => f.Code == "TIA1");

    private void Recorded(CrossRepoFollowUp followUp) => _state.PutFlight(Filing with { RepoFollowUps = [.. Filing.RepoFollowUps, followUp] });

    private async Task<CardRow> FailedCard()
    {
        (await Leg(Verbs.FinishLeg, "flight/TIA1/parser", "failed", Failed)).Ok.ShouldBeTrue();
        L("parser").State.ShouldBe(LegState.Failed);
        return _state.Cards(openOnly: true).Single(c => c.Kind == "leg-failed");
    }

    [Fact]
    public async Task AFailedLegOfAFlightWithNoPackageFollowUpOffersOnlyAFreshWorker()
    {
        await FlyingParser();
        // A follow-up recorded without --package is the landing's, not a release this flight waits for.
        Recorded(Record(package: false));

        var card = await FailedCard();

        card.Choices.Select(c => (c.Label, c.Verb)).ShouldBe([(Verbs.FreshWorker, Verbs.GoAround)]);
    }

    [Fact]
    public async Task AFailedLegOfAFlightWithAPackageFollowUpOffersTheHoldNamingItThenAFreshWorker()
    {
        await FlyingParser();
        Recorded(Record());

        var card = await FailedCard();

        card.Choices.Select(c => (c.Label, c.Verb, c.Target)).ShouldBe(
        [
            ("Hold for SharpAstro/Drawboard.Core#5", Verbs.HoldForFollowUp, "flight/TIA1/parser"),
            (Verbs.FreshWorker, Verbs.GoAround, "flight/TIA1/parser"),
        ]);
        card.Choices.ShouldAllBe(c => c.Status != ChoiceStatus.Unavailable);
    }

    [Fact]
    public async Task PressingTheHoldForAFollowUpWithALiveFlightConnectsAndPutsTheLegBackToPlannedWithItsReportKept()
    {
        await FlyingParser();
        FollowUpFlight();
        Recorded(Record("COR1", "this node"));
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        var flight = Filing;
        flight.State.ShouldBe(FlightState.Held);
        flight.Connections.ShouldBe(["COR1"]);
        var leg = L("parser");
        (leg.State, leg.WorkerJob, leg.TickerJob, leg.Hold).ShouldBe((LegState.Planned, null, null, null));
        var report = leg.Report.ShouldNotBeNull();
        report.ShouldStartWith("held waits for SharpAstro/Drawboard.Core#5 (flight COR1");
        report.ShouldContain(Failed);
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Kind == "leg-failed");
        var handled = _state.Cards().Single(c => c.Kind == LegCommander.HoldKind);
        handled.Bin.ShouldBe(CardBin.Handled);
        handled.Title.ShouldContain("SharpAstro/Drawboard.Core#5");
        // Nothing starts: the flight is held, so the sweep leaves the leg.
        var started = _workers.Started.Count;
        await _legs.AdvanceAllAsync(Ct);
        _workers.Started.Count.ShouldBe(started);
    }

    [Fact]
    public async Task AFollowUpWithNoFlightThatCannotBeMadeRefusesTheHoldAndLeavesTheFailedLegAndItsCardAlone()
    {
        await FlyingParser();
        // The repo is cloned nowhere and no peer holds it: nothing can make the flight.
        _github.UnclonedRepos.Add("Drawboard.Core");
        Recorded(Record());
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("no flight could be made");
        L("parser").State.ShouldBe(LegState.Failed);
        _state.Cards(openOnly: true).ShouldContain(c => c.Kind == "leg-failed");
        Filing.Connections.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Category", "Slow")]
    public async Task PressingTheHoldForAFollowUpWithNoFlightMakesItsFlightHereAndConnectsTheFailedFlightToIt()
    {
        RealGit();
        MakeSiblingARelease();
        await FlyingParser();
        Recorded(Record());
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        var made = _state.Flights().Single(f => f.Repo == "Drawboard.Core");
        var row = Filing.RepoFollowUps.ShouldHaveSingleItem();
        (row.Flight, row.Node).ShouldBe((made.Code, "this node"));
        Filing.State.ShouldBe(FlightState.Held);
        Filing.Connections.ShouldBe([made.Code]);
        L("parser").State.ShouldBe(LegState.Planned);
    }

    [Fact]
    public async Task AFollowUpFlownOnAPeerIsWaitedForThroughItsPeerConnectionAndTheReportNamesWhoseReleaseTheNextWorkerTakes()
    {
        await FlyingParser();
        _state.PutFlight(Filing with
        {
            RepoFollowUps = [Record("PIL180", "DE1")],
            PeerConnections = [new PeerConnection { Code = "PIL180", Node = "DE1", Since = Start, Branch = "flight/pil180", Issue = 5 }],
        });
        await FailedCard();

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeTrue(result.Error);
        Filing.PeerConnections.ShouldHaveSingleItem().Code.ShouldBe("PIL180");
        Filing.PackageWaits.ShouldBeEmpty();
        var leg = L("parser");
        leg.State.ShouldBe(LegState.Planned);
        leg.Report.ShouldNotBeNull().ShouldContain("SharpAstro/Drawboard.Core#5 is flown on DE1: the next worker takes its release");
        _state.Cards().Single(c => c.Kind == LegCommander.HoldKind).Detail.ShouldNotBeNull().ShouldContain("flown on DE1");
    }

    [Fact]
    public async Task AFollowUpWhoseFlightHasLandedIsNoReasonToHoldAndTheCardOffersOnlyAFreshWorker()
    {
        await FlyingParser();
        FollowUpFlight(state: FlightState.Landed);
        Recorded(Record("COR1", "this node"));

        var card = await FailedCard();

        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.GoAround]);
        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");
        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("has landed");
    }

    [Fact]
    public async Task AHoldIsRefusedForALegThatIsNotFailed()
    {
        await FlyingParser();
        Recorded(Record("COR1", "this node"));

        var result = await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser");

        result.Ok.ShouldBeFalse();
        result.Error.ShouldNotBeNull().ShouldContain("is for a leg that failed");
    }

    [Fact]
    public async Task APackageFollowUpRecordedWhileTheFailedCardIsOpenAddsTheHoldToIt()
    {
        await FlyingParser();
        var card = await FailedCard();
        card.Choices.Select(c => c.Verb).ShouldBe([Verbs.GoAround]);
        // The flight itself cannot be made here (the model has no such repo), which the record says on its row and goes on.

        var recorded = await _flights.RunAsync(new CommandRequest
        {
            Verb = Verbs.FlightFollowUp, Target = "flight/TIA1", Who = "worker", Args = ["SharpAstro/Drawboard.Core", "Fix the thing", "It has a bug.", Verbs.PackageFlag],
        }, Ct);

        recorded.Ok.ShouldBeTrue(recorded.Error);
        var open = _state.Cards(openOnly: true).Single(c => c.Kind == "leg-failed");
        open.Choices.Select(c => c.Verb).ShouldBe([Verbs.HoldForFollowUp, Verbs.GoAround]);
        open.Choices[0].Label.ShouldStartWith("Hold for SharpAstro/Drawboard.Core#");
        open.Detail.ShouldBe(card.Detail);
    }

    [Fact]
    public async Task OnceTheFollowUpFlightHasLandedAndItsPackageIsOnTheFeedTheFlightFliesWithAPinAndTheLegStartsAgainTakingIt()
    {
        await FlyingParser();
        var follow = FollowUpFlight();
        Recorded(Record("COR1", "this node"));
        await FailedCard();
        (await Leg(Verbs.HoldForFollowUp, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        _feed.Publish("Drawboard.Core", "1.2.5");

        // The follow-up's landing, as the land records it for a consumer: its flight lands and the filing flight gets the wait for the package its projects name.
        _state.PutFlight(_state.Flights().Single(f => f.Code == "COR1") with { State = FlightState.Landed });
        _state.PutFlight(Filing with { PackageWaits = [new PackageWait { Id = "Drawboard.Core", Line = "1.2", Above = "1.2.5", Producer = follow.Code, Since = Start, Commit = "abc1234" }] });
        await _flights.ReleaseLandedConnectionsAsync(Ct);
        Filing.State.ShouldBe(FlightState.Held);
        Filing.Connections.ShouldBeEmpty();

        _feed.Publish("Drawboard.Core", "1.2.6");
        _time.Advance(TimeSpan.FromMinutes(11));
        await _watch.LookAsync(Ct);
        await _legs.AdvanceAllAsync(Ct);
        if (L("parser").State == LegState.Planned)
        {
            // The sweep leaves the start to its own gates; the start itself is asked for here.
            (await Leg(Verbs.StartLeg, "flight/TIA1/parser")).Ok.ShouldBeTrue();
        }

        var flying = Filing;
        flying.State.ShouldBe(FlightState.Flying);
        var pin = flying.PackagePins.ShouldHaveSingleItem();
        (pin.Id, pin.Version, pin.Producer).ShouldBe(("Drawboard.Core", "1.2.6", "COR1"));
        L("parser").State.ShouldBe(LegState.Flying);
        var worker = _workers.Started.Last();
        worker.Brief.ShouldContain("## Packages to take");
        worker.Brief.ShouldContain("Drawboard.Core");
    }
}
