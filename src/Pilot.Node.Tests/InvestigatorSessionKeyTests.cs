using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// PIL1927 cause 2: an investigator's subject for a session is the session (<c>session-&lt;id&gt;</c>), not the card's own id, so a second
/// card raised to ring on the same session joins the live run instead of starting another. In-memory node, fake workers and a manual clock:
/// no real process, no wall-clock wait.
/// </summary>
public sealed class InvestigatorSessionKeyTests
{
    private const string Subject = "session/a1b2c3d4";
    private const string Key = "session-a1b2c3d4";
    private const string RunName = "de1-investigate-session-a1b2c3d4";

    private static readonly DateTimeOffset Start = new(2026, 12, 19, 9, 0, 0, TimeSpan.Zero);

    private readonly ManualTime _time = new(Start);
    private readonly NodeState _state;
    private readonly FakeWorkers _workers = new();
    private readonly RoleModels _models;
    private Investigator _investigator;

    public InvestigatorSessionKeyTests()
    {
        _state = new NodeState(new InMemoryJournal(), _time);
        var settings = NodeSettings.With(new NodeSettings(), NodeSettings.AutopilotKey, ["on"]).Settings.ShouldNotBeNull();
        _models = new RoleModels(settings);
        _models.Apply(settings);
        _investigator = Make(_workers);
    }

    private Investigator Make(FakeWorkers workers)
    {
        var investigator = new Investigator(_state, workers, _models, new StartGate(_state, _time), new FailureLedger(), _time)
        {
            Machine = "DE1", DefaultFolder = "C:/watchtower", Pilot = "pilot",
        };
        _state.Investigations = investigator;
        return investigator;
    }

    private CardRow Raise(string kind, string title) =>
        _state.RaiseCard(CardBin.Ring, kind, Subject, title, "it needs a look");

    private CardRow Card(string id) => _state.Cards().Single(c => c.Id == id);

    private int Lines(string kind) => _state.Cards().Count(c => c.Kind == kind);

    private async Task<(CardRow First, CardRow Second)> TwoHeld()
    {
        var first = Raise("kind-one", "first card on the session");
        var second = Raise("kind-two", "second card on the session");
        await _investigator.SettledAsync();
        return (first, second);
    }

    [Fact]
    public async Task TwoCardsOnOneSessionJoinOneRunAndBothAreHeld()
    {
        var (first, second) = await TwoHeld();

        var run = _investigator.Runs.ShouldHaveSingleItem();
        (run.Key, run.Target, run.Name).ShouldBe((Key, Subject, RunName));
        Lines(Investigator.StartKind).ShouldBe(1);
        Lines(Investigator.JoinKind).ShouldBe(1);
        _workers.Started.Count.ShouldBe(1);
        foreach (var id in new[] { first.Id, second.Id })
        {
            var held = Card(id);
            (held.Bin, held.State).ShouldBe((CardBin.Handled, CardState.Open));
            Investigator.IsHeld(held.Detail).ShouldBeTrue();
        }
        run.Held.ShouldBe([first.Id, second.Id], ignoreOrder: true);
    }

    [Theory]
    [InlineData(RunName)]
    [InlineData(Subject)]
    [InlineData(Key)]
    public async Task AnActionOutcomeGivenByNameSubjectOrKeySettlesBothCardsQuietly(string given)
    {
        var (first, second) = await TwoHeld();

        // By the run's name the subject may be anything; by subject or key the name is the caller's own.
        var who = given == RunName ? RunName : "someone";
        var subject = given == RunName ? "x" : given;
        _investigator.Outcome(who, subject, Investigator.ActionOutcome, "answered it, job j962: the pin is in the issue").ShouldBeNull();

        foreach (var id in new[] { first.Id, second.Id })
        {
            Card(id).Detail.ShouldNotBeNull().ShouldStartWith(Investigator.QuietPrefix);
        }
        _state.Cards(openOnly: true).ShouldNotContain(c => c.Bin == CardBin.ForYou || c.Bin == CardBin.Ring);
        _investigator.Runs.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARingOutcomeRingsBothCardsAndRaisesNoRingOfItsOwn()
    {
        var (first, second) = await TwoHeld();

        _investigator.Outcome(RunName, Subject, Investigator.RingOutcome, "Tried: read both. Needed: tell the session which pin to use.").ShouldBeNull();

        Card(first.Id).Bin.ShouldBe(CardBin.Ring);
        Card(second.Id).Bin.ShouldBe(CardBin.Ring);
        Lines(Investigator.RingKind).ShouldBe(0);
    }

    [Fact]
    public async Task AfterARestartTheRunIsAdoptedWithBothHeldCards()
    {
        var (first, second) = await TwoHeld();
        var row = new SessionRow
        {
            Id = "j1", SessionId = "j1-0000-4000-8000-000000000000", Name = RunName, Kind = SessionKind.Background, Cwd = "C:/watchtower",
            Role = SessionRole.Investigator, ContextTokens = 0, ContextWindow = 200_000, State = SessionState.Working,
            SpendWeighted = 0, LastResponseAt = Start, StartedAt = Start,
        };
        _state.PutSession(row);

        _investigator = Make(new FakeWorkers());
        _investigator.Look();

        var run = _investigator.Runs.ShouldHaveSingleItem();
        (run.Key, run.Target, run.Name).ShouldBe((Key, Subject, RunName));
        run.Held.ShouldBe([first.Id, second.Id], ignoreOrder: true);
    }

    [Fact]
    public void SubjectOfKeysAFlightByItsCodeASessionByItsIdAndAnythingElseByTheCard()
    {
        Investigator.SubjectOf("flight/PIL1927/leg", "c1").ShouldBe(("PIL1927", Verbs.FlightTarget("PIL1927")));
        Investigator.SubjectOf("session/a1b2c3d4", "c1").ShouldBe((Key, Subject));
        Investigator.SubjectOf("session/", "c1").ShouldBe(("c1", Verbs.CardTarget("c1")));
        Investigator.SubjectOf("node", "c1").ShouldBe(("c1", Verbs.CardTarget("c1")));
    }
}
