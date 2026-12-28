using Microsoft.Extensions.DependencyInjection;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Pilot #2220: what a live investigator run flags waits, open but in Handled, until the run ends. With the outcome issue or action it becomes
/// part of the run's one line; with ring, a timeout, an ended session, the switch off or a restart with no live run it is shown in For you.
/// An in-memory journal, a fake launcher and a manual clock: no real process.
/// </summary>
public sealed class HeldFlagTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 24, 9, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Name = "de1-investigate-pil1";
    private const string Title = "Pilot issue #2215 needs a flight";
    private const string Words = "flight create 2215 was refused twice (job j962)";

    private sealed record Rig(NodeHarness Node, Investigator Investigator, ManualTime Time, InMemoryJournal Journal) : IAsyncDisposable
    {
        public NodeState State => Node.State;
        public ValueTask DisposeAsync() => Node.DisposeAsync();
    }

    private static async Task<Rig> StartAsync()
    {
        var time = new ManualTime(Start);
        var journal = new InMemoryJournal();
        var on = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        var node = await NodeHarness.StartAsync(Ct, journal: journal, time: time, saved: on, machine: "DE1");
        // A test node samples no machine, so it keeps no card records by itself.
        node.State.CardRecords = new MemoryCardRecords();
        var investigator = node.App.Services.GetRequiredService<Investigator>();
        investigator.Begin(InvestigationTrigger.Stale, "PIL1", "flight/PIL1", ["it sat"]).ShouldBe(InvestigationStart.Started);
        await investigator.SettledAsync();
        return new Rig(node, investigator, time, journal);
    }

    private static async Task<CardRow> FlagAsync(Rig rig, string title = Title, string who = Name)
    {
        var sent = await rig.Node.Client.SendAsync(new CommandRequest { Verb = Verbs.Raise, Target = "flight/PIL1", Args = ["for-you", title, Words], Who = who, Agent = true }, Ct);
        sent.Response.ShouldNotBeNull().Error.ShouldBeNull();
        return rig.State.Cards().Single(c => c.Title == title && c.RaisedBy?.Name == who && c.State == CardState.Open);
    }

    private static void ShouldBeShown(NodeState state, string id, string saying)
    {
        var card = state.FindCard(id).ShouldNotBeNull();
        card.State.ShouldBe(CardState.Open);
        card.Bin.ShouldBe(CardBin.ForYou);
        card.Held.ShouldBeNull();
        var detail = card.Detail.ShouldNotBeNull();
        detail.ShouldStartWith("Shown now: ");
        detail.ShouldContain(saying);
        detail.ShouldContain(Words);
    }

    private static SessionRow Row(string id, SessionState state) => new()
    {
        Id = id, SessionId = id + "-0000-4000-8000-000000000000", Name = Name, Kind = SessionKind.Background, Cwd = "C:/x", Role = SessionRole.Investigator,
        ContextTokens = 1, ContextWindow = 200_000, State = state, SpendWeighted = 0, StartedAt = Start,
    };

    [Fact]
    public async Task AFlagWaitsInHandledWhileItsRunIsLive()
    {
        await using var rig = await StartAsync();

        var card = await FlagAsync(rig);

        card.Bin.ShouldBe(CardBin.Handled);
        card.Held.ShouldNotBeNull().Bin.ShouldBe(CardBin.ForYou);
        card.Held.By.ShouldBe(CardHeld.Investigator);
        rig.State.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou || c.Bin == CardBin.Ring);
        rig.Investigator.Runs.ShouldHaveSingleItem().Flagged.ShouldBe([card.Id]);
        rig.Investigator.Look();
        rig.State.FindCard(card.Id).ShouldNotBeNull().Held.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(Investigator.IssueOutcome, "filed #2218 and flight PIL2218 (job j962)")]
    [InlineData(Investigator.ActionOutcome, "made the flight, see job j963")]
    public async Task AnIssueOrActionOutcomeQuotesTheFlagInItsOneLine(string outcome, string why)
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);

        rig.Investigator.Outcome(Name, "flight/PIL1", outcome, why).ShouldBeNull();

        rig.State.Cards(openOnly: true).ShouldNotContain(c => c.Id == card.Id);
        rig.State.Cards().ShouldNotContain(c => c.Id == card.Id);
        var line = rig.State.Cards().Where(c => c.Kind == Investigator.HandledKind).ShouldHaveSingleItem();
        line.Detail.ShouldNotBeNull().ShouldContain(Title);
        line.Detail.ShouldContain(Words);
        var kept = rig.State.FindDroppedCard(card.Id).ShouldNotBeNull().Card;
        kept.State.ShouldBe(CardState.Closed);
        kept.Outcome.ShouldNotBeNull().ShouldContain(line.Id);
    }

    [Fact]
    public async Task ARingOutcomeShowsTheFlagInForYou()
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);

        rig.Investigator.Outcome(Name, "flight/PIL1", Investigator.RingOutcome, "Tried: job j962. Needed: create the flight.").ShouldBeNull();

        ShouldBeShown(rig.State, card.Id, "ring");
    }

    [Fact]
    public async Task ATimedOutRunShowsTheFlag()
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);

        rig.Time.Advance(rig.Investigator.RunFor + TimeSpan.FromMinutes(1));
        rig.Investigator.Look();

        ShouldBeShown(rig.State, card.Id, "no outcome");
    }

    [Fact]
    public async Task AnEndedOrCrashedSessionShowsTheFlag()
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);
        var job = rig.Investigator.Runs.ShouldHaveSingleItem().Job.ShouldNotBeNull();

        rig.State.PutSession(Row(job, SessionState.Ended));
        rig.Investigator.Look();

        ShouldBeShown(rig.State, card.Id, "ended without an outcome");
    }

    [Fact]
    public async Task TheSwitchTurnedOffShowsTheFlag()
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);

        rig.Investigator.On = () => false;
        rig.Investigator.Look();

        ShouldBeShown(rig.State, card.Id, "switch");
    }

    [Fact]
    public async Task ARestartWithNoLiveRunShowsTheFlagAtTheFirstLook()
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);

        var (state, next) = Restarted(rig);
        next.Look();

        ShouldBeShown(state, card.Id, "restarted");
    }

    [Fact]
    public async Task ARunAdoptedAfterARestartGetsItsFlagBackAndItsOutcomeTakesIt()
    {
        await using var rig = await StartAsync();
        var card = await FlagAsync(rig);
        var job = rig.Investigator.Runs.ShouldHaveSingleItem().Job.ShouldNotBeNull();
        rig.State.PutSession(Row(job, SessionState.Working));

        var (state, next) = Restarted(rig);
        next.Look();

        next.Runs.ShouldHaveSingleItem().Flagged.ShouldBe([card.Id]);
        state.FindCard(card.Id).ShouldNotBeNull().Held.ShouldNotBeNull();
        next.Outcome(Name, "flight/PIL1", Investigator.ActionOutcome, "made the flight, see job j963").ShouldBeNull();
        state.Cards(openOnly: true).ShouldNotContain(c => c.Id == card.Id);
    }

    [Fact]
    public async Task AFlagOfSomebodyElsesIsNotHeld()
    {
        await using var rig = await StartAsync();

        var card = await FlagAsync(rig, "a note of the assistant's", "an-assistant");

        card.Bin.ShouldBe(CardBin.ForYou);
        card.Held.ShouldBeNull();
    }

    [Fact]
    public async Task AnotherRaiseOnTheSubjectDoesNotVanishIntoAHeldFlag()
    {
        await using var rig = await StartAsync();
        var held = await FlagAsync(rig);

        var other = await FlagAsync(rig, "a note of the assistant's", "an-assistant");

        other.Id.ShouldNotBe(held.Id);
        other.Bin.ShouldBe(CardBin.ForYou);
    }

    // A node that restarted: the state read back from the journal and an investigator over it, as the next process builds them.
    private static (NodeState State, Investigator Investigator) Restarted(Rig rig)
    {
        var state = new NodeState(rig.Journal, rig.Time) { CardRecords = new MemoryCardRecords() };
        var models = new RoleModels(NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull());
        var next = new Investigator(state, new FakeWorkers(), models, new StartGate(state, rig.Time), new FailureLedger(), rig.Time) { Machine = "DE1", DefaultFolder = "C:/watchtower" };
        state.Investigations = next;
        return (state, next);
    }
}
