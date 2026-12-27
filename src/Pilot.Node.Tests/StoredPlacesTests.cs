using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Places stored before <see cref="QueuePlace.Given"/> (pilot #2188): a node starting on them takes as given only those a direct
/// <c>flight-order</c> call named, told by the decisions it kept. Each start is a new <see cref="NodeState"/> on one in-memory journal.
/// </summary>
public sealed class StoredPlacesTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 20, 8, 0, 0, TimeSpan.Zero);

    private readonly InMemoryJournal _journal = new();
    private readonly NodeState _older;

    public StoredPlacesTests() => _older = Start();

    private NodeState Start() => new(_journal, TimeProvider.System);

    private void Put(string code, int? rank, IssuePriority? level = IssuePriority.High, int age = 0, bool? given = null, string[]? connections = null) =>
        _older.PutFlight(new FlightRow
        {
            Code = code, Repo = "dotcc", RepoPath = "/r/dotcc", Issue = 1, Branch = "flight/" + code, Worktree = "/w/" + code, Base = "origin/main",
            State = connections is null ? FlightState.Flying : FlightState.Held, CreatedAt = T0.AddMinutes(age),
            HasPriorityField = true, IssuePriority = level, Connections = connections ?? [],
            QueuePlace = rank is { } r ? new QueuePlace(level, r) { Given = given } : null,
        });

    private void Decide(string subject, string choice) =>
        _older.RecordDecision(subject, DecisionKinds.Priority, "where?", [], choice, "sg", DecisionByKinds.Person, "no reason given");

    private void Ordered(string code, string level = "high") => Decide(Verbs.FlightTarget(code), "Order at " + level);

    private static bool? Given(NodeState state, string code) => state.Flights().Single(f => f.Code == code).QueuePlace?.Given;

    [Fact]
    public void APlaceIsGivenWhenItsFlightsNewestPriorityDecisionOrderedItAtItsLevel()
    {
        Put("DOT390", 28);
        Put("DOT480", 1);
        Put("DOT481", 2);
        Put("DOT433", 3);
        Put("DOT408", 4);
        Put("DOT434", 5, level: null);
        Put("DOT416", 6, level: IssuePriority.Low);
        Ordered("DOT480");
        Ordered("DOT481");
        Decide(Verbs.FlightTarget("DOT481"), "Priority high");
        Ordered("DOT433", "medium");
        Decide(Verbs.FlightTarget("DOT408"), "Priority high");
        Ordered("DOT408", "High");
        Ordered("DOT434", "none");
        Decide("card/held/DOT416", "Order at low");
        Ordered("DOT392");

        var state = Start();

        Given(state, "DOT480").ShouldBe(true, "ordered at its level");
        Given(state, "DOT408").ShouldBe(true, "the order is newer than the priority");
        Given(state, "DOT434").ShouldBe(true, "none is the unset level");
        Given(state, "DOT481").ShouldBe(false, "a newer Priority decision");
        Given(state, "DOT433").ShouldBe(false, "ordered at another level");
        Given(state, "DOT390").ShouldBe(false, "never ordered");
        Given(state, "DOT416").ShouldBe(false, "the decision is about a card, not the flight");
        state.Flights().Single(f => f.Code == "DOT390").QueuePlace?.Rank.ShouldBe(28);
    }

    [Fact]
    public void APlaceAlreadyMarkedIsLeftAsItIsAndASecondStartGivesTheSame()
    {
        Put("DOT480", 0, given: false);
        Put("DOT481", 1, given: true);
        Put("DOT433", 2);
        Put("DOT390", null);
        Ordered("DOT480");
        Ordered("DOT433");

        var first = Start();
        var second = Start();

        foreach (var state in new[] { first, second })
        {
            Given(state, "DOT480").ShouldBe(false);
            Given(state, "DOT481").ShouldBe(true);
            Given(state, "DOT433").ShouldBe(true);
            state.Flights().Single(f => f.Code == "DOT390").QueuePlace.ShouldBeNull();
        }
    }

    [Fact]
    public void De1sDotccQueueLetsTheFlightOthersWaitForGoBeforeThoseThatWaitAndTheOrderedOnesKeepTheirOrder()
    {
        // The issue's queue: DOT392 at rank 7 waits for DOT390 at rank 28, and the twelve flights the person ordered stand between them.
        string[] ordered = ["DOT480", "DOT481", "DOT433", "DOT408", "DOT434", "DOT416", "DOT484", "DOT453", "DOT485", "DOT488", "DOT164", "DOT492"];
        string[] before = ["DOT101", "DOT102", "DOT103", "DOT104", "DOT105", "DOT106", "DOT107"];
        string[] unnamed = ["DOT468", "DOT243", "DOT399", "DOT108", "DOT109", "DOT110", "DOT111", "DOT112"];
        var age = 0;
        for (var rank = 0; rank < before.Length; rank++)
        {
            Put(before[rank], rank, age: age++);
        }
        // Made before all the others behind it, as the queue's age order had it: DOT390 is young.
        Put("DOT390", 28, age: 100);
        Put("DOT392", 7, age: age++, connections: ["DOT390"]);
        Put("DOT470", null, age: age++, connections: ["DOT390"]);
        var next = 8;
        // Ages that run against the ranks, so only the given places can keep the person's order.
        var youngest = 90;
        foreach (var code in ordered)
        {
            Put(code, next++, age: youngest--);
            Ordered(code);
        }
        foreach (var code in unnamed)
        {
            Put(code, next++, age: age++);
        }
        next.ShouldBe(28);

        var state = Start();

        var order = QueueOrder.Of(state.Flights().Select(f => QueueOrder.ItemOf("DE1", f, [], f.IssuePriority))).Select(s => s.Code).ToList();
        var at = order.IndexOf("DOT390");
        at.ShouldBeLessThan(order.IndexOf("DOT392"));
        ordered.ShouldAllBe(code => at < order.IndexOf(code));
        order.Where(ordered.Contains).ShouldBe(ordered);
        // DOT470, made since the last order call and never numbered, does not get ahead of the ordered flights either.
        order.IndexOf("DOT470").ShouldBeGreaterThan(order.IndexOf(ordered[^1]));
    }
}
