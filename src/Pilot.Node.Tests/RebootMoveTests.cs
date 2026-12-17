using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The moves half of a reboot made ready (#916): a flight in the air moves to a willing node once its sessions are saved, carrying its reboot file so the
/// receiver briefs its next worker from it; with no willing or reachable node, a refusal or a silent peer the flight stays with one status line and no
/// ring or move-failed card; the account rule does not apply; ready waits for the moves and the headline counts them. In memory: fake git, fake peer.
/// </summary>
public sealed class RebootMoveTests : FlightMoveTestsBase
{
    private static readonly DateTimeOffset At = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _clock = new(At);
    private readonly RebootHold _hold = new();
    private string SenderFolder => RebootPrep.FolderIn(Path.Combine(_root, "sender-data"));
    private string ReceiverFolder => RebootPrep.FolderIn(Path.Combine(_root, "data"));

    public RebootMoveTests()
    {
        _senderLegs.Gate = new StartGate(_sender, _clock) { Reboot = _hold };
        _flights.RebootFolder = ReceiverFolder;
    }

    private RebootPrep Prep() => new(_sender, _clock, SenderFolder, _hold)
    {
        Say = (_, _, _) => Task.FromResult(true),
        EndKeepingJobs = (id, _, _) =>
        {
            _sender.PutSession(_sender.Sessions().Single(s => s.Id == id) with { State = SessionState.Ended });
            return Task.CompletedTask;
        },
        Restore = (row, file, ct) => _senderLegs.RebootSavedAsync(row, file, ct),
        MoveFlight = (code, move, ct) => _senderLegs.RebootMoveAsync(code, move, ct),
        SetMaintenance = _ => { },
    };

    private void Worker() => _sender.PutSession(new SessionRow
    {
        Id = "w1", SessionId = "w1-0000-4000-8000-000000000000", Name = "se1-tia900-parser", Kind = SessionKind.Background, Cwd = Sending, Role = SessionRole.Worker,
        Flight = Code, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working, SpendWeighted = 0, StartedAt = At.AddHours(-1), StartReason = SessionStartReasons.LegLaunch,
    });

    // The worker writes its file and ends its turn.
    private void Saves(RebootPrep prep, string text)
    {
        var file = prep.Sessions.Single().File;
        Directory.CreateDirectory(Path.GetDirectoryName(file).ShouldNotBeNull());
        File.WriteAllText(file, text);
        _sender.PutSession(_sender.Sessions().Single(s => s.Id == "w1") with { State = SessionState.Idle });
    }

    [Fact]
    public async Task AFlightMovesOnceItsSessionIsSavedAndTheReceiverBriefsItsNextWorkerFromTheFile()
    {
        Fly(LegState.Done);
        Worker();
        var prep = Prep();
        await prep.RequestAsync("seb", "kernel", Ct);

        await prep.TickAsync(Ct);
        OnSender.State.ShouldBe(FlightState.Flying, "its session has not saved yet");
        _peer.Sent.ShouldBeEmpty();

        Saves(prep, "# stopped at the render leg, next step: draw the planets");
        await prep.TickAsync(Ct);

        MovedAway();
        var sent = FlightMove.Read(_peer.Sent.Single().Args.Single()).ShouldNotBeNull();
        sent.RebootFiles.ShouldNotBeNull().Single().Text.ShouldContain("draw the planets");
        File.ReadAllText(Directory.EnumerateFiles(ReceiverFolder, "flight-TIA900-reboot-*.md").Single()).ShouldContain("draw the planets");
        Directory.EnumerateFiles(SenderFolder, "flight-TIA900-reboot-*.md").ShouldBeEmpty("the sender's copy is read");
        Directory.EnumerateFiles(Path.Combine(SenderFolder, "read"), "flight-TIA900-reboot-*.md").ShouldHaveSingleItem();
        _sender.Cards().ShouldNotContain(c => c.Kind == LegCommander.MoveFailedKind);

        // The receiver's next worker is briefed from the file.
        (await _legs.RunAsync(new CommandRequest { Verb = Verbs.ValidateLeg, Target = Verbs.LegTarget(Code, "render"), Args = ["go", "the tree has the parser"], Who = "tests" }, Ct)).Ok.ShouldBeTrue();
        _workers.Started.Last().Brief.ShouldContain("draw the planets");

        prep.Ready.ShouldBeTrue();
        prep.Headline.ShouldBe("Ready to reboot: 1 moved to DE1, 1 saved here, 0 running");
    }

    [Fact]
    public async Task AFlightWithNoSessionMovesAtTheFirstLookAndANodeOnTheSameAccountTakesIt()
    {
        Fly(LegState.Done);
        _sender.PutUsage(new UsageRow { Account = new AccountRow { Email = "owner@example.com" }, ReadAt = DateTimeOffset.UtcNow });
        _peer.Account = "owner@example.com";
        var prep = Prep();

        await prep.RequestAsync("seb", "", Ct);

        MovedAway();
        prep.Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task WithNoOtherNodeTheFlightStaysWithOneLineAndNoRingNoMoveFailureAndNoRetry()
    {
        Fly(LegState.Done);
        _senderFlights.Fleet = new MoveFleet();
        var prep = Prep();

        await prep.RequestAsync("seb", "", Ct);
        await prep.TickAsync(Ct);
        await prep.TickAsync(Ct);

        StayedQuietly();
        prep.Ready.ShouldBeTrue("a flight that stays is settled");
        prep.Status().ShouldContain("TIA900: stays here (TIA900 could not move: this node knows no other node of the fleet");
        prep.Headline.ShouldBe("Ready to reboot: 0 saved here, 1 stays, 0 running");
    }

    [Fact]
    public async Task ARefusalAndAnUnwillingNodeLeaveTheFlightStayingWithTheirReason()
    {
        Fly(LegState.Done);
        Maintenance(true);
        var prep = Prep();

        await prep.RequestAsync("seb", "", Ct);

        var flight = OnSender;
        (flight.State, flight.MovedTo, flight.MoveFailure).ShouldBe((FlightState.Flying, null, null));
        _sender.Cards().ShouldNotContain(c => c.Kind == LegCommander.MoveFailedKind);
        _peer.Sent.Count.ShouldBe(1);
        prep.Status().ShouldContain("stays here (TIA900 could not move to DE1: DE1 refused it");
        prep.Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task APeerThatDoesNotAnswerLeavesTheFlightSaidToBeUnknownAndTheMachineStillReady()
    {
        Fly(LegState.Done);
        // DE1 answers the look, then goes silent: no reply to the hand-over and none to the question after it.
        _peer.Reply = Lost.BeforeTaking;
        _peer.BeforeReceive = () => { _peer.Reachable = false; return Task.CompletedTask; };
        var prep = Prep();

        await prep.RequestAsync("seb", "", Ct);

        OnSender.State.ShouldBe(FlightState.Flying);
        OnSender.MoveUnknown.ShouldNotBeNull().To.ShouldBe("DE1");
        prep.Ready.ShouldBeTrue("the bound covers the move: a silent peer never keeps the machine from being ready");
        prep.Status().ShouldContain("TIA900: stays here, not known whether the other node took it");
        NothingSaidOfTheMove();

        // DE1 is back and does not hold it: the flight goes on here, as quietly.
        _peer.BeforeReceive = null;
        _peer.Reachable = true;
        _senderLegs.MoveSettle = TimeSpan.Zero;
        await _senderLegs.AdvanceFlightAsync(Code, Ct);

        OnSender.State.ShouldBe(FlightState.Flying);
        OnSender.MoveUnknown.ShouldBeNull();
        NothingSaidOfTheMove();
    }

    [Fact]
    public async Task APeerStillSilentOnceTheRequestIsOverIsSaidAsTheFlightIsFlownByNobody()
    {
        Fly(LegState.Done);
        _peer.Reply = Lost.BeforeTaking;
        _peer.BeforeReceive = () => { _peer.Reachable = false; return Task.CompletedTask; };
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        _senderLegs.MoveSettle = TimeSpan.Zero;
        await _senderLegs.AdvanceFlightAsync(Code, Ct);
        NothingSaidOfTheMove();

        prep.Done("seb").Error.ShouldBeNull();
        await _senderLegs.AdvanceFlightAsync(Code, Ct);

        OnSender.MoveUnknown.ShouldNotBeNull();
        var ring = _sender.Cards(openOnly: true).Where(c => c.Kind == LegCommander.MoveFailedKind).ShouldHaveSingleItem();
        ring.Bin.ShouldBe(CardBin.Ring);
        ring.Summary.ShouldNotBeNull().ShouldContain("Nobody flies TIA900 until DE1 says");
    }

    private void NothingSaidOfTheMove()
    {
        OnSender.MoveFailure.ShouldBeNull();
        _sender.Cards().ShouldNotContain(c => c.Kind == LegCommander.MoveFailedKind);
    }

    [Fact]
    public async Task AnUnreachableNodeIsNoWillingNodeSoTheFlightStaysWithThatSaid()
    {
        Fly(LegState.Done);
        _peer.Reachable = false;
        var prep = Prep();

        await prep.RequestAsync("seb", "", Ct);

        StayedQuietly();
        prep.Status().ShouldContain("TIA900: stays here (TIA900 could not move: no node of the fleet takes it");
        prep.Ready.ShouldBeTrue();
    }

    [Fact]
    public async Task AnOlderReceiverThatIgnoresTheFilesLeavesTheSenderKeepingItsFileAndSayingSo()
    {
        Fly(LegState.Done);
        Worker();
        var prep = Prep();
        await prep.RequestAsync("seb", "", Ct);
        // An older node does not know the member: its folder is unset, so it takes the flight and none of the files.
        _flights.RebootFolder = null;
        Saves(prep, "# state");

        await prep.TickAsync(Ct);

        MovedAway();
        Directory.EnumerateFiles(SenderFolder, "flight-TIA900-reboot-*.md").ShouldHaveSingleItem();
        prep.Status().ShouldContain("did not say it took the reboot files");
    }
}
