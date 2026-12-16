using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>PIL1486: a card about a flight the node holds is minted <c>&lt;CODE&gt;c&lt;n&gt;</c>, counted per flight; every other card keeps the node-wide <c>c&lt;n&gt;</c>, and no id is handed out twice.</summary>
public sealed class FlightCardIdTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2fci-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private NodeState Memory(bool archive = false) => new(new InMemoryJournal(), TimeProvider.System) { Archive = archive ? new FlightArchive(_root) : null };

    private static FlightRow Flight(string code, FlightState state = FlightState.Flying, int? pr = null) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r", Issue = int.Parse(code[3..]), Title = $"Title of {code}", Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = $"/nowhere/{code}", Base = "main", State = state, CreatedAt = Start, PullRequest = pr,
        PullRequestUrl = pr is null ? null : $"https://github.com/SharpAstro/pilot/pull/{pr}",
        LandedAt = state == FlightState.Landed ? Start.AddHours(1) : null,
        ReviewRounds = [],
    };

    private static string Raise(NodeState state, string subject, string kind = "note", CardBin bin = CardBin.Ring) => state.RaiseCard(bin, kind, subject, $"about {subject}").Id;

    [Fact]
    public void AHeldFlightsCardsNumberFromOneWhileAFlightlessCardTakesTheNodeWideNext()
    {
        var state = Memory();
        state.PutFlight(Flight("PIL1"));

        Raise(state, "flight/PIL1", "a").ShouldBe("PIL1c1");
        Raise(state, "node", "b").ShouldBe("c1");
        Raise(state, "flight/pil1", "c").ShouldBe("PIL1c2");
        Raise(state, "session/x", "d").ShouldBe("c2");
        Raise(state, "flight/PIL1", "e").ShouldBe("PIL1c3");
    }

    [Fact]
    public void ALegsCardAndAPrCardShareTheFlightsCount()
    {
        var state = Memory();
        state.PutFlight(Flight("PIL1", pr: 9));

        Raise(state, "flight/PIL1", "a").ShouldBe("PIL1c1");
        Raise(state, "flight/PIL1/leg-one", "b").ShouldBe("PIL1c2");
        Raise(state, "pr/SharpAstro/pilot#9", "c").ShouldBe("PIL1c3");
        Raise(state, "pr/sharpastro/Pilot#9", "d").ShouldBe("PIL1c4");
        Raise(state, "pr/SharpAstro/pilot#10", "e").ShouldBe("c1");
        Raise(state, "card/PIL1c2", "f").ShouldBe("PIL1c5");
    }

    [Fact]
    public void ACardAboutACodeTheNodeDoesNotHoldStaysNodeWide()
    {
        var state = Memory();
        state.PutFlight(Flight("PIL1"));

        Raise(state, "flight/PIL9", "a").ShouldBe("c1");
        Raise(state, "card/PIL9c4", "b").ShouldBe("c2");
        Raise(state, "card/c1", "c").ShouldBe("c3");
    }

    [Fact]
    public void AStateLoadedFromAJournalOfOldIdsMintsPastTheHighestAndTheFlightsFirstIsC1()
    {
        var journal = new InMemoryJournal();
        var first = new NodeState(journal, TimeProvider.System);
        // Cards as an older node wrote them, c<n> only: one about the flight (raised before this state held it, so minted node-wide as an
        // older node minted every card) holds the highest number, and one about the node.
        first.RaiseCard(CardBin.Ring, "a", "node", "one").Id.ShouldBe("c1");
        first.RaiseCard(CardBin.Ring, "b", "flight/PIL1", "two").Id.ShouldBe("c2");
        first.PutFlight(Flight("PIL1"));
        var restarted = new NodeState(journal, TimeProvider.System);

        Raise(restarted, "node", "c").ShouldBe("c3");
        Raise(restarted, "flight/PIL1", "d").ShouldBe("PIL1c1");
    }

    [Fact]
    public void AStateLoadedFromASnapshotOfOldIdsMintsPastTheHighestAndTheFlightsFirstIsC1()
    {
        // A snapshot as an older node wrote it: the flight, and c<n> cards only, the highest of them about the flight.
        var held = Memory();
        held.PutFlight(Flight("PIL1"));
        var snapshot = held.Snapshot() with
        {
            Cards = [CardSeeds.Card("c2", Start, subject: "node"), CardSeeds.Card("c7", Start, subject: "flight/PIL1")],
        };
        var journal = new InMemoryJournal();
        journal.Append(snapshot, JsonSerializer.SerializeToUtf8Bytes<NodeEvent>(snapshot, PilotJsonContext.Default.NodeEvent));
        var loaded = new NodeState(journal, TimeProvider.System);
        loaded.Flights().Single().Code.ShouldBe("PIL1");

        Raise(loaded, "node", "c").ShouldBe("c8");
        Raise(loaded, "flight/PIL1", "d").ShouldBe("PIL1c1");
    }

    [Fact]
    public void AnArchivedFlightContinuesItsCountWhileArchivedAndAfterRestore()
    {
        var state = Memory(archive: true);
        state.PutFlight(Flight("PIL1", FlightState.Landed));
        Raise(state, "flight/PIL1", "a", CardBin.Handled).ShouldBe("PIL1c1");
        Raise(state, "flight/PIL1", "b", CardBin.Handled).ShouldBe("PIL1c2");
        state.ArchiveFlight("PIL1");
        state.Cards().ShouldBeEmpty();

        Raise(state, "flight/PIL1", "c", CardBin.Handled).ShouldBe("PIL1c3");

        state.RestoreFlight("PIL1");
        state.Cards().Select(c => c.Id).Order().ShouldBe(["PIL1c1", "PIL1c2", "PIL1c3"]);
        Raise(state, "flight/PIL1", "d").ShouldBe("PIL1c4");
    }

    [Fact]
    public void ArchivingCannotLowerTheNodeWideCount()
    {
        // A flight archived with an old c<n> card among its own (raised before the node held it, so minted node-wide), and that card holds
        // the highest c<n>: archiving takes it out of the live cards, and the archive's record of it keeps the count from falling back.
        var state = Memory(archive: true);
        Raise(state, "node", "x").ShouldBe("c1");
        state.RaiseCard(CardBin.Handled, "y", "flight/PIL2", "t").Id.ShouldBe("c2");
        state.PutFlight(Flight("PIL2", FlightState.Landed));
        state.ArchiveFlight("PIL2");
        state.Cards().Select(c => c.Id).ShouldBe(["c1"]);

        Raise(state, "node", "d").ShouldBe("c3");
    }

    [Fact]
    public void AWithdrawnThenRecreatedFlightContinuesPastTheWithdrawnOnesHighestId()
    {
        var state = Memory();
        state.PutFlight(Flight("PIL1"));
        Raise(state, "flight/PIL1", "a").ShouldBe("PIL1c1");
        Raise(state, "flight/PIL1", "b").ShouldBe("PIL1c2");
        var ran = state.HighestFlightCardId("PIL1").ShouldNotBeNull();
        ran.ShouldBe("PIL1c2");
        state.WithdrawFlight("PIL1");
        // The withdrawn card as FlightCommander writes it: its detail ends with the writer's own sentence, which the flight count reads back.
        // FlightCommander's whole withdrawal path is run by WithdrawFlightTests.AFlightCreatedAgainWithAWithdrawnOnesCodeNumbersItsCardsPastTheWithdrawnOnesHighest.
        state.RaiseCard(CardBin.Handled, FlightCommander.WithdrawnKind, "issue #1", "PIL1 withdrawn by tests: mistake", $"Why: mistake{FlightCommander.CardsRanTo(ran)}");
        FlightCommander.WithdrawnRanTo(state.Cards().Single().Detail.ShouldNotBeNull(), "PIL1").ShouldBe(2);

        state.PutFlight(Flight("PIL1"));

        Raise(state, "flight/PIL1", "c").ShouldBe("PIL1c3");
    }

    [Fact]
    public void APrReadyCardSaysItReplacedTheOlderMergeCardByItsRealId()
    {
        var state = Memory();
        state.PutFlight(Flight("PIL1", pr: 9));
        var older = state.RaiseCard(CardBin.Ring, LegCommander.PrReady, "flight/PIL1", "ready");
        older.Id.ShouldBe("PIL1c1");
        state.CloseCard("PIL1c1", "x", "t");
        var again = state.RaiseCard(CardBin.Ring, LegCommander.MergeFailed, "flight/PIL1", "failed");

        var fresh = state.RaiseCard(CardBin.Ring, LegCommander.PrReady, "flight/PIL1", "ready again");

        fresh.Id.ShouldBe("PIL1c3");
        state.FindCard(again.Id).ShouldNotBeNull().Outcome.ShouldBe("replaced by PIL1c3");
    }

    [Fact]
    public void CloseAndLookupTakeAMintedIdAndAnOldOneAlike()
    {
        var state = Memory();
        state.PutFlight(Flight("PIL1"));
        var minted = Raise(state, "flight/PIL1", "a");
        var old = Raise(state, "node", "b");

        state.CloseCard(minted, "dismissed", "tests").ShouldBeTrue();
        state.CloseCard(old, "dismissed", "tests").ShouldBeTrue();
        state.FindCard("pil1c1").ShouldNotBeNull().State.ShouldBe(CardState.Closed);
        state.FindCard("c1").ShouldNotBeNull().State.ShouldBe(CardState.Closed);
    }
}
