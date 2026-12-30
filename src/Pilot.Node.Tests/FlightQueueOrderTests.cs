using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The one order of waiting flights (<see cref="QueueOrder.Of"/>, pilot #2188), pure and in memory.</summary>
public sealed class FlightQueueOrderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);

    private static QueueItem Item(string code, int age = 0, IssuePriority? level = IssuePriority.High, string node = "DE1", params string[] waits) =>
        new(node, code, level, null, false, false, T0.AddMinutes(age), [.. waits.Select(w => w.Split('/') is [var n, var c] ? (n, c) : (node, w))]);

    private static QueueItem Given(QueueItem item, int rank) => item with { Rank = rank, Given = true };

    private static QueueItem Numbered(QueueItem item, int rank) => item with { Rank = rank };

    private static string[] Codes(params QueueItem[] items) => [.. QueueOrder.Of(items).Select(s => s.Code)];

    [Fact]
    public void WithNoGivenPlaceTheDependentsThenReviewNextThenAgeThenCodeDecide() =>
        Codes(
                Item("A", age: 1),
                Item("B", age: 3) with { ReviewNext = true },
                Item("C", age: 4),
                Item("D", age: 1),
                // Waits for C, so C has a dependent though it is the youngest; E itself has none.
                Item("E", age: 0, waits: "C"))
            .ShouldBe(["C", "B", "E", "A", "D"]);

    [Fact]
    public void DependentsAreCountedThroughOtherFlights() =>
        Codes(Item("A", age: 0), Item("B", age: 1), Item("C", waits: "A"), Item("D", waits: "B"), Item("E", waits: "D"))
            .ShouldBe(["B", "A", "D", "C", "E"]);

    [Fact]
    public void ARankOfAFlightNotGivenIsNoPlace() =>
        Codes(Numbered(Item("A", age: 5), 0), Numbered(Item("B", age: 1), 1)).ShouldBe(["B", "A"]);

    [Fact]
    public void AFlightNumberedBehindThatNowSortsFirstDoesNotGetAheadOfAGivenOneWithNoOtherNumberedBehind() =>
        // B was numbered ahead of the given G and A behind it; A now sorts before B, and G does not fall behind A to stay behind B.
        Codes(Numbered(Item("A", age: 0), 3), Numbered(Item("B", age: 1), 0), Given(Item("G", age: 9), 1), Item("N", age: 2))
            .ShouldBe(["G", "A", "B", "N"]);

    [Fact]
    public void AFlightNumberedBehindThatNowSortsBeforeOneNumberedAheadGoesAheadOfTheGivenOneWithIt() =>
        // As above with C numbered behind too: G stays behind B, which it was put after, and A, sorting before B, is ahead of both.
        Codes(Numbered(Item("A", age: 0), 3), Numbered(Item("B", age: 1), 0), Given(Item("G", age: 9), 1), Numbered(Item("C", age: 2), 4))
            .ShouldBe(["A", "B", "G", "C"]);

    [Theory]
    [InlineData("review-next")]
    [InlineData("dependent")]
    [InlineData("older")]
    [InlineData("peer")]
    public void AFlightNeverNumberedDoesNotGetAheadOfAGivenOneThatHasOneNumberedBehindIt(string why)
    {
        // G was given first and A numbered behind it; N came after that call, and the rules put it before A.
        var n = Item("N", age: why == "older" ? 0 : 7, node: why == "peer" ? "SE1" : "DE1") with { ReviewNext = why is "review-next" or "peer" };
        QueueItem[] items = [Given(Item("G", age: 9), 0), Numbered(Item("A", age: 1), 1), n];
        if (why == "dependent")
        {
            items = [.. items, Item("W", age: 8, waits: "N")];
        }

        Codes(items).Take(3).ShouldBe(["G", "N", "A"]);
        // A later call numbers the level by that order, so N stays behind G.
        if (why != "peer")
        {
            QueueOrder.Place([.. items, Item("H", age: 10)], ("DE1", "H"), IssuePriority.High, "A", before: false).Codes.Take(4).ShouldBe(["G", "N", "A", "H"]);
        }
    }

    [Theory]
    [InlineData("GONE", null)]
    [InlineData("A", "GONE")]
    [InlineData("A", "M")]
    [InlineData("A", "A")]
    public void PlaceRefusesAFlightOrANeighbourTheLevelDoesNotHold(string code, string? neighbour)
    {
        QueueItem[] items = [Item("A"), Item("B", age: 1), Item("M", level: IssuePriority.Medium)];

        foreach (var before in new[] { true, false })
        {
            QueueOrder.Place(items, ("DE1", code), IssuePriority.High, neighbour, before).Refused.ShouldNotBeNull().ShouldContain(neighbour ?? code);
        }
    }

    [Theory]
    [InlineData(IssuePriority.Urgent, false)]
    [InlineData(IssuePriority.High, true)]
    [InlineData(IssuePriority.Low, true)]
    public void FirstIsRefusedOnlyForAWaitThatGoesAheadOfItAtTheLevel(IssuePriority waitedLevel, bool refused)
    {
        QueueItem[] items = [Item("F", age: 5, waits: "X"), Item("X", level: waitedLevel, age: 3), Item("Y")];

        var placement = QueueOrder.Place(items, ("DE1", "F"), IssuePriority.High, null, before: false);

        (placement.Refused is not null).ShouldBe(refused);
        placement.Spots.Select(s => s.Code).ShouldBe(["X", "F", "Y"]);
    }

    [Fact]
    public void FirstIsTakenWhenWhatItWaitsForIsBroughtToAMoreUrgentLevel()
    {
        // F waits for Urgent X, which waits for High Z: both go at Urgent, so F is first at High.
        var placement = QueueOrder.Place([Item("F", age: 5, waits: "X"), Item("X", level: IssuePriority.Urgent, waits: "Z"), Item("Z", age: 3), Item("Y")],
            ("DE1", "F"), IssuePriority.High, null, before: false);

        placement.Refused.ShouldBeNull();
        placement.Spots.Select(s => s.Code).ShouldBe(["Z", "X", "F", "Y"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APlaceIsAskedOverWhatTheFlightsNodeHoldsWhateverListIsHandedOver(bool peerWaitsForOurs)
    {
        // DE1's F waits for SE1's P, which DE1 holds only where P waits for one of DE1's. Q and R of SE1 have nothing to do with DE1.
        QueueItem[] items =
        [
            Item("F", age: 5, level: IssuePriority.Medium, waits: "SE1/P"), Item("B", age: 1, level: IssuePriority.Low),
            Item("P", age: 0, node: "SE1", waits: peerWaitsForOurs ? "DE1/B" : "SE1/Q"), Item("Q", age: 2, node: "SE1"), Item("R", age: 3, node: "SE1", waits: "SE1/Q"),
        ];
        var held = QueueOrder.HeldBy(items, "de1");
        held.Select(i => i.Code).ShouldBe(peerWaitsForOurs ? ["F", "B", "P"] : ["F", "B"]);

        foreach (var level in new IssuePriority?[] { IssuePriority.Urgent, IssuePriority.High, IssuePriority.Medium, IssuePriority.Low })
        {
            var all = QueueOrder.Place(items, ("DE1", "F"), level, null, before: false);
            var own = QueueOrder.Place(held, ("DE1", "F"), level, null, before: false);
            all.Refused.ShouldBe(own.Refused);
            all.Codes.ShouldBe(own.Codes);
            all.Spots.ShouldBe(own.Spots);
            // Held, P (and B, which it brings along) goes ahead of F at High and, as F brings them there, at Urgent; under High nothing at F's level does.
            (all.Refused is not null).ShouldBe(peerWaitsForOurs && level is IssuePriority.High or IssuePriority.Urgent, $"{level}");
        }
    }

    [Fact]
    public void AGivenFlightGoesAfterTheFlightsNumberedAheadOfIt() =>
        Codes(Numbered(Item("A", age: 0), 0), Numbered(Item("B", age: 1), 1), Given(Item("G", age: 9), 2), Numbered(Item("C", age: 2), 3), Item("N", age: 3))
            .ShouldBe(["A", "B", "G", "C", "N"]);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFlightAheadThatLosesItsReviewNextTurnDoesNotTakeTheGivenOneAlong(bool awaitsReview)
    {
        // The level was numbered R X A B C with X given after R; R, the youngest, was ahead only because its review was next.
        var order = Codes(Numbered(Item("R", age: 9) with { ReviewNext = awaitsReview }, 0), Given(Item("X", age: 8), 1),
            Numbered(Item("A", age: 0), 2), Numbered(Item("B", age: 1), 3), Numbered(Item("C", age: 2), 4));

        order.ShouldBe(awaitsReview ? ["R", "X", "A", "B", "C"] : ["X", "A", "B", "C", "R"]);
    }

    [Fact]
    public void AGivenFlightWithNothingNumberedAheadGoesFirstAsDoesOneWhoseOnesAheadHaveLanded()
    {
        Codes(Item("A", age: 0), Given(Item("G", age: 9), 0)).ShouldBe(["G", "A"]);
        // It was third; the two numbered ahead of it have landed.
        Codes(Numbered(Item("C", age: 0), 3), Given(Item("G", age: 9), 2), Item("N", age: 1)).ShouldBe(["G", "C", "N"]);
    }

    [Fact]
    public void GivenFlightsAtOneGapGoByRankThenAgeThenCode() =>
        Codes(Given(Item("A", age: 5), 1), Given(Item("B", age: 2), 1), Given(Item("C", age: 9), 0), Given(Item("D", age: 2), 1), Item("E"))
            .ShouldBe(["C", "B", "D", "A", "E"]);

    [Fact]
    public void EachNodeHasItsOwnRanks() =>
        // SE1's rank says nothing about DE1's flights: G1 goes after DE1's A and G2 after SE1's B.
        Codes(
                Numbered(Item("A", age: 0), 0), Given(Item("G1", age: 5), 1),
                Numbered(Item("B", age: 1, node: "SE1"), 0), Given(Item("G2", age: 6, node: "SE1"), 1))
            .ShouldBe(["A", "G1", "B", "G2"]);

    [Fact]
    public void LevelsAreJoinedMostUrgentFirst() =>
        Codes(Item("L", level: IssuePriority.Low), Item("N", level: null), Given(Item("M", level: IssuePriority.Medium), 0), Item("H"), Item("U", level: IssuePriority.Urgent))
            .ShouldBe(["U", "H", "M", "N", "L"]);

    [Fact]
    public void AFlightGoesNoLaterThanOneThatWaitsForItThroughAChainAcrossLevelsAndNodes()
    {
        var spots = QueueOrder.Of(
        [
            Item("H"),
            Item("M", level: IssuePriority.Medium, node: "SE1"),
            Item("K", level: IssuePriority.Low, waits: "SE1/M"),
            Item("U", level: IssuePriority.Urgent, waits: "K"),
        ]);

        spots.Select(s => s.Code).ShouldBe(["M", "K", "U", "H"]);
        spots[0].ShouldBe(new QueueSpot("SE1", "M", 0, 2, IssuePriority.Urgent, 2, "U", "DE1"));
        spots[1].ShouldBe(new QueueSpot("DE1", "K", 1, 3, IssuePriority.Urgent, 1, "U", "DE1"));
        spots[2].ForCode.ShouldBeNull();
        spots[3].Level.ShouldBe(IssuePriority.High);
    }

    [Fact]
    public void AFlightWaitedForGoesNoLaterThanAGivenPlace()
    {
        // The DOT390 case: ready W is numbered last and waited for by one numbered near the front.
        Codes(Numbered(Item("A", age: 0), 0), Given(Item("B", age: 1, waits: "W"), 1), Numbered(Item("C", age: 2), 2), Numbered(Item("W", age: 3), 3))
            .ShouldBe(["W", "A", "B", "C"]);
        // Here the given B is listed ahead of W, so only the pull puts W first.
        Codes(Given(Item("B", age: 1, waits: "W"), 0), Numbered(Item("W", age: 3), 1)).ShouldBe(["W", "B"]);
    }

    [Fact]
    public void AWaitForAFlightThatIsNotThereCountsForNothing() =>
        Codes(Item("A", age: 0), Item("B", age: 1, waits: "GONE")).ShouldBe(["A", "B"]);

    [Fact]
    public void ACycleEndsAndTheOrderOfTheInputNeverChangesTheResult()
    {
        QueueItem[] items =
        [
            Item("A", age: 0, waits: "B"), Item("B", age: 1, waits: "C"), Item("C", age: 2, waits: "A"),
            Given(Item("G", age: 3), 0), Given(Item("F", age: 3), 0), Item("D", age: 4), Item("E", age: 4, node: "SE1"), Item("E", age: 4),
        ];
        var expected = QueueOrder.Of(items);

        expected.Count.ShouldBe(items.Length);
        QueueOrder.Of(items.Reverse()).ShouldBe(expected);
        foreach (var turn in Enumerable.Range(1, items.Length - 1))
        {
            QueueOrder.Of([.. items.Skip(turn), .. items.Take(turn)]).ShouldBe(expected);
        }
    }

    [Fact]
    public void WaitsForFollowsAChainAndEndsInACycle()
    {
        QueueItem[] items = [Item("A", waits: "B"), Item("B", waits: "C"), Item("C", waits: "A"), Item("D")];

        QueueOrder.WaitsFor(items, ("DE1", "a"), ("de1", "C")).ShouldBeTrue();
        QueueOrder.WaitsFor(items, ("DE1", "A"), ("DE1", "D")).ShouldBeFalse();
        QueueOrder.WaitsFor(items, ("DE1", "D"), ("DE1", "A")).ShouldBeFalse();
    }

    // A flight of one repo as admission hands it to the order: High, with a rank when it was numbered.
    private static FleetFlight Of(string code, string repo, int age, int rank, bool given = false, string? waits = null) =>
        new("DE1", code, repo, waits is null ? AdmissionPhase.Ready : AdmissionPhase.Held)
        {
            Level = IssuePriority.High, Since = T0.AddMinutes(age), Place = rank, Given = given,
            Waits = waits is null ? [] : [new FlightWait("DE1", waits, WaitKind.Connection)],
        };

    private static string[] CodesOf(IEnumerable<FleetFlight> flights, string repo)
    {
        var mine = flights.Where(f => f.Repo == repo).Select(f => f.Code).ToHashSet(StringComparer.Ordinal);
        return [.. QueueOrder.Of(flights.Select(Admission.ItemOf)).Select(s => s.Code).Where(mine.Contains)];
    }

    [Fact]
    public void AGivenPlaceHoldsInItsReposLineWhateverOtherReposAreNumberedAheadOfIt()
    {
        // Y1 to Y3 are older flights of another repo, numbered ahead of the given A. B, numbered behind A, gets a dependent (W).
        FleetFlight[] flights =
        [
            Of("Y1", "y", 0, 0), Of("Y2", "y", 1, 1), Of("Y3", "y", 2, 2),
            Of("A", "x", 3, 3, given: true), Of("B", "x", 4, 4), Of("W", "x", 5, 5, waits: "B"),
        ];

        CodesOf(flights, "x").ShouldBe(["A", "B", "W"]);
    }

    [Fact]
    public void FlightsGivenInAnOrderKeepItBehindOlderFlightsOfOtherRepos()
    {
        string[] given = ["PIL2240", "PIL2023", "PIL2242", "PIL2243"];
        FleetFlight[] flights =
        [
            .. Enumerable.Range(0, 20).Select(i => Of("OTHER" + i.ToString("00"), i % 2 == 0 ? "tianwen" : "dir", i, i)),
            .. given.Select((code, i) => Of(code, "pilot", 100 + i, 20 + i, given: true)),
            Of("PIL2152", "pilot", 110, 24), Of("PIL2246", "pilot", 111, 25, waits: "PIL2152"),
        ];
        string[] expected = [.. given, "PIL2152", "PIL2246"];

        CodesOf(flights, "pilot").ShouldBe(expected);
        CodesOf([.. flights.Where(f => f.Repo == "pilot")], "pilot").ShouldBe(expected);
    }

    private static QueueItem In(string repo, QueueItem item) => item with { Repo = repo };

    [Fact]
    public void AGivenFlightIsNotMovedBackForWhatItsRepoHasAheadOfItWhichComesOutInFrontOfIt()
    {
        // Over the whole level F goes first and P last; in its repo's line P is ahead of F.
        QueueItem[] items =
        [
            In("x", Numbered(Item("P", age: 10), 0)), In("x", Given(Item("F", age: 0), 1)),
            In("y", Numbered(Item("Q1", age: 1), 2)), In("y", Numbered(Item("Q2", age: 2), 3)),
        ];

        Codes(items).ShouldBe(["P", "F", "Q1", "Q2"]);
    }

    [Fact]
    public void AGivenFlightGoesAfterAFlightOfAnotherRepoThatItWaitsFor() =>
        Codes(In("x", Given(Item("A", waits: "C"), 0)), In("x", Item("B", age: 1)), In("y", Item("C", age: 2))).ShouldBe(["C", "A", "B"]);

    [Fact]
    public void AWaitOfAnotherReposFlightCarriesNoneOfAGivenOnesRepoPastItAtTheirLevel() =>
        // W goes first and waits for B, which its repo's line has behind the given G.
        Codes(In("y", Given(Item("W", waits: "B"), 0)), In("x", Given(Item("G", age: 1), 1)), In("x", Numbered(Item("B", age: 2), 2)))
            .ShouldBe(["G", "B", "W"]);

    [Fact]
    public void AGivenFlightThatItselfWaitsForThePulledOneStaysBehindIt() =>
        Codes(In("y", Given(Item("W", waits: "B"), 0)), In("x", Given(Item("G", age: 1, waits: "B"), 1)), In("x", Numbered(Item("B", age: 2), 2)))
            .ShouldBe(["B", "W", "G"]);

    [Fact]
    public void AFlightOfAnotherRepoAtAMoreUrgentLevelStillLiftsWhatItWaitsForPastAGivenOne() =>
        Codes(In("y", Item("W", level: IssuePriority.Urgent, waits: "B")), In("x", Given(Item("G", age: 1), 0)), In("x", Item("B", age: 2)))
            .ShouldBe(["B", "W", "G"]);

    [Fact]
    public void DependentsOfAnyRepoStillCountBetweenFlightsWithNoGivenPlace() =>
        Codes(In("x", Item("A", age: 0)), In("x", Item("B", age: 1)), In("y", Item("W", age: 2, waits: "B"))).ShouldBe(["B", "A", "W"]);

    [Fact]
    public void WithNoWaitBetweenReposARepoIsOrderedAsItWouldBeAlone()
    {
        var random = new Random(2255);
        IssuePriority?[] levels = [IssuePriority.High, IssuePriority.High, IssuePriority.High, IssuePriority.Urgent, null];
        for (var run = 0; run < 3000; run++)
        {
            List<QueueItem> items = [];
            foreach (var repo in (string[])["x", "y"])
            {
                var count = random.Next(1, 7);
                for (var i = 0; i < count; i++)
                {
                    // Waits name flights of the same repo only, a cycle among them now and then.
                    string[] waits = random.Next(4) == 0 ? [repo + random.Next(count)] : [];
                    var item = In(repo, Item(repo + i, age: random.Next(20), level: levels[random.Next(levels.Length)], waits: waits));
                    int? rank = random.Next(3) == 0 ? null : random.Next(12);
                    items.Add(item with { Rank = rank, Given = rank is not null && random.Next(2) == 0, ReviewNext = random.Next(5) == 0 });
                }
            }

            var all = QueueOrder.Of(items).Select(s => s.Code).ToList();
            foreach (var repo in (string[])["x", "y"])
            {
                var alone = QueueOrder.Of(items.Where(i => i.Repo == repo)).Select(s => s.Code);
                all.Where(c => c.StartsWith(repo, StringComparison.Ordinal)).ShouldBe(alone, $"run {run}, repo {repo}");
            }
        }
    }

    [Fact]
    public void AGivenFlightThatWaitsForOneStillBeingPlacedIsNotLetOutBeforeIt() =>
        // Waits both ways between two repos: f1 pulls f3 forward, whose repo's line has the given f4 and then others ahead, while f0's chain is still open.
        NoFlightGoesBeforeOneItWaitsFor(
        [
            In("x", Given(Item("f0", waits: "f2"), 2)), In("y", Given(Item("f1", waits: "f3"), 2)), In("x", Given(Item("f2", waits: "f4"), 1)),
            In("x", Item("f3", age: 0)), In("y", Given(Item("f4"), 3)),
        ], "the reviewer's case");

    [Fact]
    public void WithWaitsBetweenReposNoFlightGoesLaterThanOneThatWaitsForIt()
    {
        var random = new Random(2255);
        IssuePriority?[] levels = [IssuePriority.High, IssuePriority.High, IssuePriority.High, IssuePriority.High, IssuePriority.Urgent, null];
        // Most flights are given and at one level: a wait only meets a given place through a chain of those.
        for (var run = 0; run < 5000; run++)
        {
            var count = random.Next(5, 8);
            // A wait only ever names a flight further along a shuffled order, so there is no cycle.
            var order = Enumerable.Range(0, count).OrderBy(_ => random.Next()).ToArray();
            List<QueueItem> items = [];
            for (var i = 0; i < count; i++)
            {
                var at = Array.IndexOf(order, i);
                string[] waits = [.. order.Skip(at + 1).Where(_ => random.Next(4) == 0).Select(n => "f" + n)];
                var item = In(random.Next(2) == 0 ? "x" : "y", Item("f" + i, age: random.Next(10), level: levels[random.Next(levels.Length)], waits: waits));
                int? rank = random.Next(5) == 0 ? null : random.Next(8);
                items.Add(item with { Rank = rank, Given = rank is not null && random.Next(5) != 0, ReviewNext = random.Next(10) == 0 });
            }

            NoFlightGoesBeforeOneItWaitsFor(items, $"run {run}");
        }
    }

    private static void NoFlightGoesBeforeOneItWaitsFor(IReadOnlyList<QueueItem> items, string what)
    {
        var at = QueueOrder.Of(items).ToDictionary(s => s.Code, s => s.Position, StringComparer.Ordinal);
        foreach (var item in items)
        {
            foreach (var (_, waited) in item.Waits)
            {
                at[waited].ShouldBeLessThan(at[item.Code], $"{what}: {item.Code} waits for {waited}");
            }
        }
    }

    // A level numbered over two repos: repo x's A and B are ahead of its given H, repo z's older N1 to N3 behind it, and F is not placed yet.
    private static QueueItem[] TwoRepos() =>
    [
        In("x", Numbered(Item("A", age: 10), 0)), In("x", Numbered(Item("B", age: 11), 1)), In("x", Given(Item("H", age: 12), 2)),
        In("z", Numbered(Item("N1", age: 0), 3)), In("z", Numbered(Item("N2", age: 1), 4)), In("z", Numbered(Item("N3", age: 2), 5)),
        In("x", Item("F", age: 13)),
    ];

    [Theory]
    [InlineData("N1", true, "A B H F N1 N2 N3")]
    [InlineData("N1", false, "A B H N1 F N2 N3")]
    [InlineData("N3", false, "A B H N1 N2 N3 F")]
    public void APlaceBesideAnotherReposFlightLandsWhereAskedAndLeavesThatReposLine(string neighbour, bool before, string expected)
    {
        var placed = QueueOrder.Place(TwoRepos(), ("DE1", "F"), IssuePriority.High, neighbour, before);

        placed.Refused.ShouldBeNull();
        string.Join(' ', placed.Spots.Select(s => s.Code)).ShouldBe(expected);
        placed.Spots.Select(s => s.Code).Where(c => c.StartsWith('N')).ShouldBe(["N1", "N2", "N3"]);
    }

    [Fact]
    public void APlaceBesideAnotherReposFlightThatTheLinesWouldNotGiveIsRefusedNamingWhatKeepsItBack()
    {
        var placed = QueueOrder.Place(TwoRepos(), ("DE1", "F"), IssuePriority.High, "N3", before: true);

        placed.Refused.ShouldBe("N3 keeps its own place ahead of F's, so F cannot go before N3");
    }
}
