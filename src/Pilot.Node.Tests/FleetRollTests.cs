using System.Collections.Immutable;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>Who is in the fleet (<see cref="FleetRoll"/>): the rules one by one, and then a fleet in which one machine says whatever it likes to whomever it likes, before it is taken out and after.</summary>
public sealed class FleetRollTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);

    private static DateTimeOffset At(double minute) => Start.AddMinutes(minute);

    private static FleetMachine Machine(string key) => new() { Key = key, Name = key.ToUpperInvariant(), Address = $"{key}:47731" };

    /// <param name="knew">The removals of the other one that were known as the two were paired.</param>
    private static FleetPairing Paired(string with, double minute, params string[] knew) => new() { Key = with, Name = with.ToUpperInvariant(), Address = $"{with}:47731", At = At(minute), Knew = knew };

    /// <summary>A removal goes by an id. Here that says of whom it was and when.</summary>
    private static string IdOf(string key, double minute) => $"{key}@{minute}";

    private static FleetRemoval Gone(string key, double minute, string by = "b") =>
        new() { Key = key, Name = key.ToUpperInvariant(), At = At(minute), By = by.ToUpperInvariant(), Via = by == "" ? [] : [by], Ids = [IdOf(key, minute)] };

    private static FleetWord Says(FleetPairing[]? paired = null, FleetRemoval[]? takenOut = null) => new() { Paired = paired ?? [], TakenOut = takenOut ?? [] };

    private static string Of(FleetRoll roll, string own) => string.Join(" ", roll.Reach(own).Skip(1).Select(m => m.Key).Order(StringComparer.Ordinal));

    private static FleetRoll Take(FleetRoll roll, string from, FleetWord word, double minute) => roll.Take("a", from, word, At(minute), out _);

    /// <summary>a, paired with b, which was paired with c and m.</summary>
    private static FleetRoll ABCM() => Take(FleetRoll.Empty.Pair("a", Machine("b"), At(0)), "b", Says([Paired("a", 0), Paired("c", 1), Paired("m", 2)]), 3);

    [Fact]
    public void WhoeverIsReachedOverPairingsIsInAndIsNamedWithTheOneThatBroughtItIn()
    {
        var roll = Take(ABCM(), "c", Says([Paired("b", 1), Paired("d", 4)]), 5);

        roll.Reach("a").ShouldBe([new("a", null), new("b", "a"), new("c", "b"), new("m", "b"), new("d", "c")]);
        roll.NameOf("d").ShouldBe("D");
    }

    [Fact]
    public void OfItsPairingsAMachineSaysItsOwnAndOnlyOneOfTheFleetIsBelieved()
    {
        Of(Take(ABCM(), "x", Says([Paired("a", 4), Paired("y", 4)]), 5), "a").ShouldBe("b c m");
        // It is named by the one that says it, so there is no word of b's that c was paired with somebody.
        Take(ABCM(), "b", Says([Paired("b", 4), Paired("e", 4)]), 5).Pairings.Keys.ShouldAllBe(p => p.By == "a" || p.By == "b" && p.Key != "b");
    }

    [Fact]
    public void ARemovalEndsEachPairingThatDidNotKnowOfItAndNoneThatDid()
    {
        var without = Take(ABCM(), "b", Says(takenOut: [Gone("m", 5)]), 5);
        Of(without, "a").ShouldBe("b c");

        // Whatever the dates say: a clock may be wrong.
        Of(Take(without, "c", Says([Paired("m", 1)]), 6), "a").ShouldBe("b c");
        Of(Take(without, "c", Says([Paired("m", 6)]), 6), "a").ShouldBe("b c");
        Of(Take(without, "c", Says([Paired("m", 6, "m@4")]), 6), "a").ShouldBe("b c");
        Of(Take(without, "c", Says([Paired("m", 6, "m@4", "m@5")]), 6), "a").ShouldBe("b c m");
        Of(Take(without, "c", Says([Paired("m", 1, "m@5")]), 6), "a").ShouldBe("b c m");
        // One from days before the pairing, which only a machine knew that was off for so long, ends nothing.
        const double days = 8 * 24 * 60;
        Of(Take(without, "c", Says([Paired("m", days)]), days), "a").ShouldBe("b c m");
        Of(Take(Take(FleetRoll.Empty, "b", Says(), 0).Pair("a", Machine("b"), At(0)).Pair("a", Machine("m"), At(days)), "b", Says(takenOut: [Gone("m", 5)]), days), "a").ShouldBe("b m");
    }

    [Fact]
    public void WhoeverCameInThroughTheOneThatIsTakenOutGoesWithItAndDoesNotComeBackWithIt()
    {
        var roll = Take(ABCM(), "m", Says([Paired("b", 2), Paired("n", 4)]), 5);
        roll = Take(roll, "n", Says([Paired("m", 4), Paired("o", 4), Paired("m", 7)]), 6);
        Of(roll, "a").ShouldBe("b c m n o");

        var without = roll.TakeOut("a", "m", "A", At(8));
        Of(without, "a").ShouldBe("b c");
        // Nor does what they say of each other bring it back.
        foreach (var from in new[] { "m", "n", "o" })
        {
            without = Take(without, from, Says([Paired("m", 9), Paired("n", 9), Paired("a", 9), Paired("b", 9)], [Gone("b", 9, from), Gone("a", 9, from)]), 9);
        }
        Of(without, "a").ShouldBe("b c");
        without.Out.Keys.ShouldBe(["m"]);

        var again = without.Pair("a", Machine("m"), At(20));
        Of(again, "a").ShouldBe("b c m");
        Of(Take(again, "m", Says([Paired("n", 4)]), 21), "a").ShouldBe("b c m");
        Of(Take(again, "m", Says([Paired("n", 21)]), 21), "a").ShouldBe("b c m n");
    }

    [Fact]
    public void OneThatWasPairedWithAnotherAsWellStaysWithThatOne()
    {
        var roll = Take(ABCM(), "m", Says([Paired("n", 4)]), 5);
        roll = Take(roll, "c", Says([Paired("n", 5)]), 5);

        Of(roll.TakeOut("a", "m", "A", At(8)), "a").ShouldBe("b c n");
    }

    [Theory]
    [InlineData(4)]
    [InlineData(1e6)]
    [InlineData(3.6e9)]
    public void HoweverAMachineDatesWhatItSaysItGoesAndMayBePairedAgain(double dated)
    {
        // Of itself as well: b said that it was paired then.
        var roll = Take(ABCM(), "m", Says([Paired("b", dated), Paired("a", dated), Paired("n", dated)], [Gone("c", dated, "m")]), 5);
        Of(roll, "a").ShouldNotContain("c");

        var without = roll.TakeOut("a", "m", "A", At(6));
        Of(without, "a").ShouldBe("b");
        without.Out["m"].At.ShouldBeLessThan(At(20));
        // c comes back with a pairing of today's.
        Of(without.Pair("a", Machine("c"), At(7)), "a").ShouldBe("b c");
        Of(Take(without, "b", Says([Paired("c", 12, IdOf("c", dated))]), 12), "a").ShouldBe("b c");
    }

    [Fact]
    public void APairingWhoseDateCannotBeRightIsAsOldAsCanBeAndARemovalOfNow()
    {
        var word = Says([Paired("e", 60)]);
        var roll = Take(ABCM(), "b", word, 5);
        Of(roll, "a").ShouldBe("b c e m");
        Of(Take(roll, "c", Says(takenOut: [Gone("e", 4)]), 6), "a").ShouldBe("b c m");
        // Its date is taken once that has come.
        var then = Take(roll, "b", word, 61);
        then.Pairings[("b", "e")].At.ShouldBe(At(60));
        Take(then, "b", word, 62).ShouldBeSameAs(then);

        var without = Take(ABCM(), "b", Says(takenOut: [Gone("m", 600)]), 5);
        (Of(without, "a"), without.Out["m"].At).ShouldBe(("b c", At(5)));
        // Nor does a clock say anything that is days off, though its dates are not ahead.
        without = Take(ABCM(), "b", Says(takenOut: [Gone("m", -1e5)]) with { Now = At(-1e5 + 1) }, 5);
        (Of(without, "a"), without.Out["m"].At).ShouldBe(("b c", At(5)));
    }

    /// <summary>Else two machines tell each other the same without a pause, and what a person paired since ends each time.</summary>
    [Theory]
    [InlineData(4)]
    [InlineData(65)]
    [InlineData(3.6e9)]
    public void AWordThatWasHeardIsNoNewsHoweverItIsDatedAndAPairingSinceHolds(double dated)
    {
        var word = Says([Paired("b", 2)], [Gone("c", dated, "")]);
        var roll = Take(ABCM(), "m", word, 5);
        Of(roll, "a").ShouldBe("b m");
        Take(roll, "m", word, 5.001).ShouldBeSameAs(roll);
        Take(roll, "m", word, 30).ShouldBeSameAs(roll);

        var again = roll.Pair("a", Machine("c"), At(31));

        foreach (var minute in new[] { 31, 59.9, 61, 65, 66, 1e5 })
        {
            var then = Take(again, "m", word, minute);
            Of(then, "a").ShouldBe("b c m", $"at {minute}");
            Take(then, "m", word, minute + 0.001).ShouldBeSameAs(then, $"at {minute}");
        }
        // Another removal of it counts as ever.
        Of(Take(again, "m", Says(takenOut: [Gone("c", 70, "")]), 70), "a").ShouldBe("b m");
    }

    /// <summary>The one that is taken out may hear of that before others do, and tell them of it with a date that ends nothing.</summary>
    [Fact]
    public void ALaterDateOfARemovalIsTakenWhoeverToldOfItFirst()
    {
        var early = Take(ABCM(), "m", Says(takenOut: [Gone("m", 5) with { At = At(-1e5) }]), 5);
        Of(early, "a").ShouldBe("b c m");

        Of(Take(early, "b", Says(takenOut: [Gone("m", 5)]), 5.1), "a").ShouldBe("b c");
        // Also where the clocks are days apart, so that no date says anything. Then a pairing that knew of it holds, and nothing is news twice.
        var word = Says(takenOut: [Gone("m", 5)]) with { Now = At(1e4) };
        var then = Take(early, "b", word, 5.1);
        Of(then, "a").ShouldBe("b c");
        Take(then, "b", word, 6).ShouldBeSameAs(then);
        then = then.Pair("a", Machine("m"), At(7));
        Of(then, "a").ShouldBe("b c m");
        Take(then, "b", word, 8).ShouldBeSameAs(then);
    }

    /// <summary>Some machines that tell each other what they know when the test says so, each by a clock of its own.</summary>
    private sealed class Few(params string[] machines)
    {
        private readonly Dictionary<string, FleetRoll> _rolls = machines.ToDictionary(m => m, _ => FleetRoll.Empty);

        /// <summary>By how many minutes a clock is ahead.</summary>
        public Dictionary<string, double> Ahead { get; } = [];

        public double Minute { get; set; }

        private DateTimeOffset Now(string on) => At(Minute + Ahead.GetValueOrDefault(on));

        public string this[string on] => Of(_rolls[on], on);

        public void Pair(string one, string other)
        {
            _rolls[one] = _rolls[one].Pair(one, Machine(other), Now(one));
            _rolls[other] = _rolls[other].Pair(other, Machine(one), Now(other));
        }

        public void TakeOut(string on, string key) => _rolls[on] = _rolls[on].TakeOut(on, key, on.ToUpperInvariant(), Now(on));

        public void Talk(string from, string to)
        {
            Say(from, to);
            Say(to, from);
        }

        private void Say(string from, string to)
        {
            var word = _rolls[from].Word(from, from, _rolls[from].IsIn(from, to), m => m.Address, Now(from));
            _rolls[to] = _rolls[to].Take(to, from, word, Now(to), out _);
        }

        public void TalkAll()
        {
            for (var round = 0; round < 3; round++)
            {
                foreach (var (one, other) in machines.SelectMany((m, i) => machines[(i + 1)..].Select(o => (m, o))))
                {
                    Talk(one, other);
                }
            }
        }
    }

    [Theory]
    [InlineData(60, 30, "a r")]
    [InlineData(60, 30, "r a")]
    [InlineData(60, 70, "a r")]
    [InlineData(60, 70, "r a")]
    [InlineData(-60, 30, "a r")]
    [InlineData(-60, 30, "r a")]
    [InlineData(1e4, 30, "r a")]
    [InlineData(-1e4, 30, "a r")]
    public void APairingHoldsAgainstTheRemovalsItKnewOfInWhateverOrderAMachineThatWasOffHearsOfThem(double ahead, double back, string order)
    {
        var fleet = new Few("a", "b", "r", "m") { Ahead = { ["r"] = ahead } };
        fleet.Pair("a", "b");
        fleet.Pair("a", "r");
        fleet.Pair("a", "m");
        fleet.TalkAll();
        (fleet.Minute, var off) = (5, fleet["b"]);
        fleet.TakeOut("r", "m");
        fleet.Talk("r", "a");
        (fleet["a"], fleet["r"], off).ShouldBe(("b r", "a b", "a m r"));
        fleet.Minute = 20;
        fleet.Pair("a", "m");

        fleet.Minute = back;
        foreach (var first in order.Split(' '))
        {
            fleet.Talk("b", first);
        }
        fleet.TalkAll();

        foreach (var (on, others) in new[] { ("a", "b m r"), ("b", "a m r"), ("r", "a b m"), ("m", "a b r") })
        {
            fleet[on].ShouldBe(others, on);
        }
        // And one that a person does after that ends it everywhere, by whichever clock.
        fleet.Minute += 1;
        fleet.TakeOut("r", "m");
        fleet.TalkAll();
        (fleet["a"], fleet["b"], fleet["r"], fleet["m"]).ShouldBe(("b r", "a r", "a b", ""));
    }

    /// <summary>The person reads that it is out, and where that was done, and pairs it again.</summary>
    [Fact]
    public void APairingThatDidNotKnowOfARemovalEndsWithItAndTheNextOneHolds()
    {
        var fleet = new Few("a", "b", "m");
        fleet.Pair("a", "b");
        fleet.Pair("b", "m");
        fleet.TalkAll();
        fleet.Minute = 5;
        fleet.TakeOut("b", "m");
        fleet.Minute = 10;
        // Before a has heard of that.
        fleet.Pair("a", "m");
        fleet.Talk("a", "b");
        (fleet["a"], fleet["b"]).ShouldBe(("b", "a"));

        fleet.Pair("a", "m");
        fleet.TalkAll();

        (fleet["a"], fleet["b"], fleet["m"]).ShouldBe(("b m", "a m", "a b"));
    }

    [Fact]
    public void WhoeverKnowsOfARemovalHasHeardOfItHoweverItIsDatedThere()
    {
        var a = ABCM().TakeOut("a", "m", "A", At(65));
        var id = a.Out["m"].Own;

        a.HeardBy("b", Says(takenOut: [Gone("m", 10) with { Ids = ["m@1", id] }])).Out["m"].Unheard.ShouldBe(["c"]);
        // Another one, of whatever date, is none of this one.
        a.HeardBy("b", Says(takenOut: [Gone("m", 70)])).Out["m"].Unheard.Order().ShouldBe(["b", "c"]);
    }

    [Fact]
    public void APairingThatThisMachineDatedByAClockThatWasAheadEndsWithARemovalToo()
    {
        var roll = ABCM().Pair("a", Machine("x"), At(20_000));
        Of(roll, "a").ShouldBe("b c m x");

        Of(Take(roll, "b", Says(takenOut: [Gone("x", 9)]), 10), "a").ShouldBe("b c m");
        Of(roll.TakeOut("a", "x", "A", At(10)), "a").ShouldBe("b c m");
    }

    [Fact]
    public void AMachineThatStandsByItsPairingsLosesTheOneThatWasTakenOutInTheMeantime()
    {
        var roll = Take(FleetRoll.Empty.Pair("a", Machine("b"), At(0)).Pair("a", Machine("m"), At(1)), "m", Says(takenOut: [Gone("m3", -10, "")]), 4);
        // b was told that a is out, by one that is out here. So a stands by what it was paired with, m among it.
        roll = roll.Take("a", "b", Says(takenOut: [Gone("a", 9.9, "m3")]), At(5), out var contested);
        (contested, Of(roll, "a")).ShouldBe((true, "b m"));
        // One that believed it, and hears since of a new pairing with a, hears that the others hold as well.
        var believed = FleetRoll.Empty.Pair("c", Machine("b"), At(0)).Pair("c", Machine("a"), At(0)).Take("c", "b", Says([Paired("a", 12, "a@9.9")], [Gone("a", 9.9, "m3")]), At(12), out _);
        Of(believed.Take("c", "a", Says([Paired("m", 1)]), At(12), out _), "c").ShouldBe("a b");
        Of(believed.Take("c", "a", roll.Word("a", "A", true, _ => "", At(12)), At(12), out _), "c").ShouldBe("a b m");

        // That m was taken out on b before that is heard now. Not by that id for the one that had a stand by its pairings, either.
        foreach (var gone in new[] { Gone("m", 5, ""), Gone("m", 5, "") with { Ids = ["a@9.9"] } })
        {
            Of(Take(roll, "b", Says(takenOut: [gone]), 5.5), "a").ShouldBe("b");
            Of(believed.Take("c", "b", Says(takenOut: [gone]), At(12), out _).Take("c", "a", roll.Word("a", "A", true, _ => "", At(12)), At(12), out _), "c").ShouldBe("a b");
        }
    }

    [Fact]
    public void ARemovalCountsOnAMachineWhoseClockIsYearsBehind()
    {
        var roll = ABCM();
        var behind = Start.AddYears(-6);

        roll = roll.Take("a", "b", Says(takenOut: [Gone("m", 5)]), behind, out _);

        Of(roll, "a").ShouldBe("b c");
        Of(ABCM().TakeOut("a", "m", "A", behind), "a").ShouldBe("b c");
    }

    [Fact]
    public void OneThatWasTakenOutIsNotHeardOnAnybodyButTheOneItWasTakenOutBy()
    {
        // b heard it from m: a is out there, and says that m is.
        var there = Take(ABCM().TakeOut("a", "c", "A", At(4)), "m", Says(takenOut: [Gone("b", 5, "m")]), 5);
        Of(there, "a").ShouldBe("");
        there = there.Pair("a", Machine("m"), At(4.5));
        Of(there, "a").ShouldBe("m");

        // It is heard on m, and on nobody else.
        var after = Take(there.Pair("a", Machine("d"), At(6)), "b", Says(takenOut: [Gone("m", 7), Gone("d", 7), Gone("c", 7)]), 7);

        Of(after, "a").ShouldBe("d");
        after.Out["c"].By.ShouldBe("A");
    }

    [Fact]
    public void OneThatAPersonTookOutHereIsHeardOnNobody()
    {
        var roll = ABCM().TakeOut("a", "m", "A", At(5));

        Take(roll, "m", Says([Paired("b", 6)], [Gone("a", 6, "m"), Gone("b", 6, "m"), Gone("c", 6, "m")]), 6).ShouldBeSameAs(roll);
    }

    /// <summary>m has one of its own be taken out by a word that c passes on, so that this one may answer c.</summary>
    [Fact]
    public void OnceAPersonHereTookOneOutNoneOfThoseItsWordCameByIsAnswerableForIt()
    {
        var roll = Take(ABCM(), "m", Says([Paired("n", 3)]), 4);
        roll = Take(roll, "c", Says(takenOut: [Gone("n", 5, "m")]), 5);
        Of(roll, "a").ShouldBe("b c m");
        Of(Take(roll, "n", Says(takenOut: [Gone("c", 6, "")]), 6), "a").ShouldBe("b m");

        roll = roll.TakeOut("a", "m", "A", At(6));

        Take(roll, "n", Says(takenOut: [Gone("c", 7, "")]), 7).ShouldBeSameAs(roll);
    }

    [Fact]
    public void OneThatWasPairedAgainSinceIsNotTakenOutByTheOneItTookOut()
    {
        var roll = Take(ABCM(), "b", Says(takenOut: [Gone("m", 5)]), 5);
        // m says the same of b: both are out, as nobody here can know which of them is still its person's.
        var both = Take(roll, "m", Says(takenOut: [Gone("b", 6, "m")]), 6);
        Of(both, "a").ShouldBe("");

        // A person has b back. m has no say in that any more, whatever date it gives.
        var again = both.Pair("a", Machine("b"), At(10));
        Of(Take(again, "m", Says([Paired("a", 12)], [Gone("b", 11, "m"), Gone("b", 1e6, "m")]), 11), "a").ShouldStartWith("b");
    }

    [Fact]
    public void ThisMachineGoesByTheWordOfOneOfTheFleetButNotByThatOfOneThatIsOut()
    {
        var out1 = Take(ABCM(), "b", Says(takenOut: [Gone("a", 5, "c")]), 5);
        Of(out1, "a").ShouldBe("");
        out1.Machines["c"].LostBy.ShouldBe(["c", "b"]);

        // m is out here, and has told b that this one is.
        var roll = ABCM().TakeOut("a", "m", "A", At(5)).Take("a", "b", Says(takenOut: [Gone("a", 6, "m")]), At(6), out var contested);
        (Of(roll, "a"), contested).ShouldBe(("b c", true));
        // Nor does one of those that went with m have a say, which nobody took out by itself.
        var along = Take(ABCM(), "m", Says([Paired("n", 4)]), 4).TakeOut("a", "m", "A", At(5));
        (Of(along, "a"), along.Out.ContainsKey("n")).ShouldBe(("b c", false));
        roll = along.Take("a", "b", Says(takenOut: [Gone("a", 6, "n")]), At(6), out contested);
        (Of(roll, "a"), contested).ShouldBe(("b c", true));
        // Said in one word: that m is out comes first.
        ABCM().Take("a", "b", Says(takenOut: [Gone("a", 6, "m"), Gone("m", 5)]), At(6), out contested).ShouldSatisfyAllConditions(r => Of(r, "a").ShouldBe("b c"), _ => contested.ShouldBeTrue());
    }

    [Fact]
    public void AfterAFalseRemovalOnePairingBringsBackAllThatTheMachineIsPairedWith()
    {
        // m tells c that a is out. a, whose person takes m out, stays with what it was paired with.
        var a = FleetRoll.Empty.Pair("a", Machine("c"), At(0)).Pair("a", Machine("d"), At(1)).TakeOut("a", "m", "A", At(6));
        var c = FleetRoll.Empty.Pair("c", Machine("a"), At(0)).Take("c", "a", Says([Paired("c", 0), Paired("d", 1), Paired("m", 2)]), At(3), out _).Take("c", "m", Says(takenOut: [Gone("a", 5, "")]), At(5), out _);
        Of(c, "c").ShouldBe("");
        c.Out["a"].Via.ShouldBe(["m"]);

        (a, c) = (a.Pair("a", Machine("c"), At(10)), c.Pair("c", Machine("a"), At(10)));
        a = a.Take("a", "c", c.Word("c", "C", true, m => "", At(10)), At(10), out var contested);
        c = c.Take("c", "a", a.Word("a", "A", true, m => "", At(10)), At(10), out _);

        contested.ShouldBeFalse("it was paired again since, so there is nothing to tell");
        (Of(a, "a"), Of(c, "c")).ShouldBe(("c d", "a d"));
    }

    [Fact]
    public void OneThatIsBackWithANewPairingLetsGoOfWhatItWasPairedWithBefore()
    {
        // a was taken out, which it hears of only now, and was paired with e since: d it had brought in.
        var back = ABCM().Pair("a", Machine("d"), At(1)).Pair("a", Machine("e"), At(9));
        var roll = Take(back, "e", Says([Paired("a", 9, "a@5"), Paired("b", 3)], [Gone("a", 5)]), 10);

        Of(roll, "a").ShouldBe("b e");
        roll.Machines["d"].LostBy.ShouldBe(["b", "e"]);
        // e says that it knew of it, also where a clock says otherwise. Told by another one first, the dates say it.
        Of(Take(back, "e", Says([Paired("a", 9, "a@20")], [Gone("a", 20) with { At = At(10) }]), 10), "a").ShouldBe("e");
        Of(Take(back, "b", Says(takenOut: [Gone("a", 5)]), 10), "a").ShouldBe("e");
    }

    [Fact]
    public void ThoseWhoWereInTheFleetHaveToHearOfARemovalAndThoseWhoHadGoneByTheWordOfTheOneThatIsOut()
    {
        // m cuts c off, and its own second key does so with d. Who said it is all one: b may have passed it on.
        var roll = Take(ABCM(), "b", Says([Paired("d", 3)]), 3);
        roll = Take(roll, "m", Says([Paired("n", 4)], [Gone("c", 4, "m")]), 4);
        roll = Take(roll, "n", Says(takenOut: [Gone("d", 4, "n")]), 4);
        Of(roll, "a").ShouldBe("b m n");

        var without = roll.TakeOut("a", "m", "A", At(6));

        without.Out["m"].Unheard.Order().ShouldBe(["b", "c", "d", "n"]);
        // Each has heard once it says so itself.
        without = without.HeardBy("b", Says(takenOut: [Gone("m", 6, "a") with { Ids = [.. without.Out["m"].Ids] }])).HeardBy("c", Says(takenOut: [Gone("d", 6)])).HeardBy("d", Says(takenOut: [Gone("m", 5.9)]));
        without.Out["m"].Unheard.Order().ShouldBe(["c", "d", "n"]);
        // One that a person here takes out itself is waited for no longer, and one that is out by another machine's word is.
        without.TakeOut("a", "c", "A", At(7)).Out["m"].Unheard.Order().ShouldBe(["d", "n"]);
        var alsoB = Take(ABCM(), "c", Says(), 5).TakeOut("a", "m", "A", At(6));
        alsoB.Out["m"].Unheard.Order().ShouldBe(["b", "c"]);
        Take(alsoB, "b", Says(takenOut: [Gone("c", 7)]), 7).Out["m"].Unheard.Order().ShouldBe(["b", "c"]);
        without.GiveUpOn("n").Out["m"].Unheard.Order().ShouldBe(["c", "d"]);
    }

    [Fact]
    public void WhatOneMachineCanHaveWrittenHereIsLimitedAndTakesNoPlaceOfWhatAPersonDid()
    {
        var many = Enumerable.Range(0, 5_000).Select(i => $"x{i}").ToArray();
        var roll = Take(ABCM(), "m", Says([.. many.Select(k => Paired(k, 4))]), 5);
        roll.Pairings.Keys.Count(p => p.By == "m").ShouldBeInRange(90, FleetRoll.MostPairingsOfOne);
        roll.Reach("a").Count.ShouldBe(FleetRoll.MostMembers);
        roll.IsIn("a", "b").ShouldBeTrue();

        foreach (var part in many.Chunk(500))
        {
            roll = Take(roll, "m", Says(takenOut: [.. part.Select(k => Gone(k, 5, "m"))]), 5);
        }
        roll.Out.Count.ShouldBeLessThanOrEqualTo(FleetRoll.MostOut + FleetRoll.MostPairingsOfOne);
        // One that is out by many is out, and takes no more. Once it is in again the next one ends that.
        var often = Enumerable.Range(0, 100).Aggregate(roll, (left, i) => Take(left, "m", Says(takenOut: [Gone("c", i, "m")]), 200));
        often.Out["c"].Ids.Length.ShouldBe(FleetRoll.MostRemovals);
        often = often.Pair("a", Machine("c"), At(201));
        Of(often, "a").ShouldBe("b c m");
        often = Take(often, "b", Says(takenOut: [Gone("c", 202)]), 202);
        (Of(often, "a"), often.Out["c"].Ids.Length).ShouldBe(("b m", FleetRoll.MostRemovals));
        Of(often.Pair("a", Machine("c"), At(203)), "a").ShouldBe("b c m");
        // More of the kind find no place, and what counts does.
        Of(Take(roll, "m", Says([.. many.Select(k => Paired(k, 6, IdOf(k, 5)))]), 6), "a").ShouldBe("b c m");
        Of(Take(roll, "b", Says(takenOut: [Gone("m", 6)]), 6), "a").ShouldBe("b c");
        Of(roll.TakeOut("a", "m", "A", At(6)).Pair("a", Machine("e"), At(7)), "a").ShouldBe("b c e");
    }

    /// <summary>Only so many removals are read of a word, and what may be made up is no reason to miss one that is not.</summary>
    [Fact]
    public void WhatAMachineMadeUpStandsInNobodysWayOnceItIsOut()
    {
        // m brings in others, which each say that some are out that nobody knows, and some that they brought in.
        string[] keys = [.. Enumerable.Range(0, 30).Select(i => $"m{i}")];
        var roll = Take(ABCM(), "m", Says([.. keys.Select(k => Paired(k, 4))]), 5);
        foreach (var key in keys)
        {
            string[] brought = [.. Enumerable.Range(0, 100).Select(i => $"{key}-{i}")];
            roll = Take(roll, key, Says([.. brought.Select(k => Paired(k, 5))]), 5);
            roll = Take(roll, key, Says(takenOut: [.. brought.Concat(brought.Select(k => $"x{k}")).Select(k => Gone(k, 6, ""))]), 6);
        }
        roll.Out.Count.ShouldBeInRange(900, FleetRoll.MostOut + FleetRoll.MostMembers);
        // Meanwhile one that b brings in finds no place.
        Of(Take(roll, "b", Says([Paired("e", 7)]), 7), "a").Split(' ').ShouldNotContain("e");

        roll = roll.TakeOut("a", "m", "A", At(8));

        Of(roll, "a").ShouldBe("b c");
        Of(Take(roll, "b", Says([Paired("e", 7)]), 9), "a").ShouldBe("b c e");
        // And with twice as many as are read of a word, its removal is the first.
        roll = Enumerable.Range(0, 2 * FleetRoll.MostTold).Aggregate(roll, (left, i) => left with { Out = left.Out.SetItem($"y{i}", new FleetOut { Key = $"y{i}", Name = "Y", At = At(10), By = "B", Via = ["b"], Ids = [$"y{i}"], Since = At(10) }) });
        roll.Word("a", "A", isIn: true, _ => "", At(10)).TakenOut[0].Ids.ShouldBe(roll.Out["m"].Ids);
    }

    [Fact]
    public void AMachineTellsItsPairingsToTheFleetOnlyAndTheRemovalsToWhoeverAsks()
    {
        var roll = ABCM().TakeOut("a", "m", "A", At(5));

        var word = roll.Word("a", "A", isIn: true, m => $"{m.Key}:1", At(6));
        (word.Called, string.Join(" ", word.Paired.Select(p => $"{p.Key}@{p.Address}")), string.Join(" ", word.TakenOut.Select(o => $"{o.Key} by {o.By}"))).ShouldBe(("A", "b@b:1", "m by A"));

        word.TakenOut[0].Ids.ShouldBe(roll.Out["m"].Ids);
        word.Now.ShouldBe(At(6));

        word = roll.Word("a", "A", isIn: false, m => m.Address, At(6));
        (word.Called, word.Paired.Length, word.TakenOut.Length).ShouldBe((null, 0, 1));
    }

    // ---- One machine that says whatever it likes ----

    /// <summary>
    /// Four honest machines, <c>a</c> to <c>d</c>, in a fleet with <c>m</c>, which has some more keys of its own. For a while m and these tell anybody anything. Then a person takes m out on one of the four, which says who has
    /// not heard of it. Whoever it does not name lets m and its keys do nothing any more, and keeps to that, whatever these say from then on. Once they say no more, the four come to have nothing new to say either, and what a
    /// person pairs then holds. The four have clocks of their own, some of them days off, and the ones that lie know each id there is.
    /// </summary>
    [Fact]
    public void AMachineThatIsTakenOutIsOutWhereverItIsSaidToBeWhateverItSaysBeforeAndAfter() => TakenOutIsOut(from: 0, seeds: 40);

    /// <summary>The same with ten times as many. Whoever changes the rules runs some thousands more here.</summary>
    [Fact]
    [Trait("Category", "Slow")]
    public void AMachineThatIsTakenOutIsOutInEveryOneOfManyFleets() => TakenOutIsOut(from: 40, seeds: 400);

    private static void TakenOutIsOut(int from, int seeds)
    {
        var heard = 0;
        for (var seed = from; seed < from + seeds; seed++)
        {
            var world = new World(seed);
            world.Settle();
            for (var i = 0; i < world.Random.Next(0, 25); i++)
            {
                world.Lie();
                world.MaybeTalk();
            }
            var on = world.Honest[world.Random.Next(4)];
            if (!world.Rolls[on].IsIn(on, "m"))
            {
                // It has cut this one off, whose person takes it out on another then.
                on = world.Honest.FirstOrDefault(h => world.Rolls[h].IsIn(h, "m"));
                if (on is null)
                {
                    continue;
                }
            }
            world.TakeOut(on);
            for (var i = 0; i < 60; i++)
            {
                world.Lie();
                world.MaybeTalk();
            }
            for (var round = 0; round < 6; round++)
            {
                world.Settle();
                world.Lie();
            }

            world.TalkOfNews().ShouldBeFalse($"seed {seed}: {world}");
            var waiting = world.Rolls[on].Out["m"].Unheard;
            foreach (var machine in world.Honest.Where(h => !waiting.Contains(h)))
            {
                world.Rolls[machine].Reach(machine).Select(m => m.Key).ShouldNotContain(k => k.StartsWith('m'), $"seed {seed}, on {machine}, taken out on {on}: {world}");
                heard++;
            }
            // At once, or after as many tries as there are machines that had been told of a removal of their own.
            string[] two = [.. world.Honest];
            world.Random.Shuffle(two);
            world.PairAgain(two[0], two[1]).ShouldBeLessThanOrEqualTo(4, $"seed {seed}, {two[0]} with {two[1]}: {world}");
            world.Rolls[two[0]].Reach(two[0]).Select(m => m.Key).ShouldNotContain(k => k.StartsWith('m'), $"seed {seed}, {two[0]} with {two[1]}: {world}");
        }
        // Not by leaving most of them out.
        heard.ShouldBeGreaterThan(3 * seeds);
    }

    private sealed class World
    {
        public readonly string[] Honest = ["a", "b", "c", "d"];
        private static readonly string[] Keys = ["m", "m1", "m2", "m3"];
        public readonly Random Random;
        public readonly Dictionary<string, FleetRoll> Rolls = [];

        // By how many minutes the clock of a machine is ahead.
        private readonly Dictionary<string, double> _ahead = [];

        // Every id that a removal ever had. Those that lie are told of them as the others are.
        private readonly List<string> _ids = [];
        private readonly List<string> _log = [];
        private double _minute;

        public World(int seed)
        {
            Random = new Random(seed);
            // Each pairing of a person's, in some order: a tree at least, and some more.
            foreach (var machine in Honest)
            {
                Rolls[machine] = FleetRoll.Empty;
                _ahead[machine] = Random.Next(8) switch { 0 => 60, 1 => -60, 2 => 1_400, 3 => -1_400, 4 => 14_400, 5 => -14_400, _ => 0 };
            }
            string[] all = [.. Honest, "m"];
            Random.Shuffle(all);
            for (var i = 1; i < all.Length; i++)
            {
                Pair(all[i], all[Random.Next(i)]);
            }
            Pair(Honest[Random.Next(4)], "m");
        }

        public override string ToString() => $"{string.Join("; ", _log)}\n{string.Join("\n", Honest.Select(h => $"{h} ({_ahead[h]}): {Of(Rolls[h], h)} | "
            + string.Join(" ", Rolls[h].Pairings.Select(p => $"{p.Key.By}+{p.Key.Key}@{(p.Value.At - Start).TotalMinutes:0.#} knew {string.Join(",", p.Value.Knew)} stands {string.Join(",", p.Value.Stands)};"))
            + " | " + string.Join(" ", Rolls[h].Out.Values.Select(o => $"-{o.Key}@{(o.At - Start).TotalMinutes:0.#} {string.Join(",", o.Ids)} via {string.Join(">", o.Via)} unheard {string.Join(",", o.Unheard)};"))))}";

        private DateTimeOffset Now(string on) => At(_minute + _ahead[on]);

        private void Pair(string one, string other)
        {
            _minute += 1;
            if (one == other)
            {
                return;
            }
            _log.Add($"{one}+{other}");
            foreach (var (by, with) in new[] { (one, other), (other, one) })
            {
                if (Rolls.TryGetValue(by, out var roll))
                {
                    Rolls[by] = roll.Pair(by, Machine(with), Now(by));
                }
            }
        }

        public void TakeOut(string on)
        {
            _minute += 1;
            _log.Add($"{on} takes m out");
            Rolls[on] = Rolls[on].TakeOut(on, "m", on, Now(on));
            _ids.Add(Rolls[on].Out["m"].Own);
        }

        /// <summary>A person pairs two of the honest ones until each is in at the other and nobody has news: how many times that took.</summary>
        public int PairAgain(string one, string other)
        {
            for (var tries = 1; ; tries++)
            {
                Pair(one, other);
                if (!TalkOfNews() && Rolls[one].IsIn(one, other) && Rolls[other].IsIn(other, one) || tries > 10)
                {
                    return tries;
                }
            }
        }

        private void Say(string from, string to, FleetWord word)
        {
            var roll = Rolls[to];
            if (roll.Knows(from))
            {
                Rolls[to] = roll.Take(to, from, word, Now(to), out _).HeardBy(from, word);
            }
        }

        /// <summary>One honest machine tells another, which answers, if either would do so: one of its fleet, or one that has to hear of a removal.</summary>
        private void Talk(string from, string to)
        {
            var roll = Rolls[from];
            if (from != to && (roll.IsIn(from, to) || roll.Out.Values.Any(o => o.Unheard.Contains(to))) && Rolls[to].Knows(from))
            {
                Say(from, to, roll.Word(from, from, roll.IsIn(from, to), m => m.Address, Now(from)));
                Say(to, from, Rolls[to].Word(to, to, Rolls[to].IsIn(to, from), m => m.Address, Now(to)));
            }
        }

        public void MaybeTalk()
        {
            if (Random.Next(2) == 0)
            {
                _minute += Random.NextDouble();
                Talk(Honest[Random.Next(4)], Honest[Random.Next(4)]);
            }
        }

        private void TalkAll()
        {
            foreach (var from in Honest)
            {
                foreach (var to in Honest)
                {
                    Talk(from, to);
                }
            }
        }

        /// <summary>Whether something is news to one of the honest ones still, after they have told each other all for a while.</summary>
        public bool TalkOfNews()
        {
            for (var round = 0; round < 6; round++)
            {
                TalkAll();
                _minute += 20;
            }
            var before = Rolls.ToDictionary();
            for (var round = 0; round < 3; round++)
            {
                TalkAll();
                _minute += 1;
            }
            return Honest.Any(h => Rolls[h] != before[h]);
        }

        public void Settle()
        {
            for (var round = 0; round < 3; round++)
            {
                TalkAll();
                // m says whom it was paired with, as an honest one does.
                foreach (var to in Honest)
                {
                    Say("m", to, Says([.. Honest.Where(h => Rolls[h].Pairings.ContainsKey((h, "m"))).Select(h => Paired(h, _minute))]));
                }
            }
        }

        // Any date: long ago, about now, and far from now.
        private double Date() => Random.Next(6) switch { 0 => -1e5, 1 => Random.NextDouble() * _minute, 2 => _minute + 4.9, 3 => 3.6e9, 4 => _minute + 30, _ => _minute };

        public void Lie()
        {
            _minute += Random.NextDouble() * 0.5;
            var from = Keys[Random.Next(Keys.Length)];
            var to = Honest[Random.Next(4)];
            string Anybody() => Random.Next(3) == 0 ? Keys[Random.Next(Keys.Length)] : Honest[Random.Next(4)];
            var paired = Enumerable.Range(0, Random.Next(4)).Select(_ => Paired(Anybody(), Date(), Ids()) with { Stands = Ids() }).ToArray();
            var gone = Enumerable.Range(0, Random.Next(3)).Select(_ => Gone(Anybody(), Date(), Anybody()) with { Ids = Ids() }).ToArray();
            _log.Add($"{_minute:0.#} {from}>{to}: +{string.Join(",", paired.Select(p => $"{p.Key}@{(p.At - Start).TotalMinutes:0.#}/{string.Join("/", p.Knew)}"))} -{string.Join(",", gone.Select(g => $"{g.Key}@{(g.At - Start).TotalMinutes:0.#}/{string.Join("/", g.Ids)} via {string.Join(">", g.Via)}"))}");
            Say(from, to, Says(paired, gone) with { Now = Random.Next(3) switch { 0 => null, 1 => At(Date()), _ => Now(to) } });
        }

        // Some of those there are, and some made up.
        private string[] Ids()
        {
            var ids = new string[Random.Next(4)];
            for (var i = 0; i < ids.Length; i++)
            {
                if (_ids.Count == 0 || Random.Next(3) == 0)
                {
                    _ids.Add($"x{_ids.Count}");
                    ids[i] = _ids[^1];
                }
                else
                {
                    ids[i] = _ids[Random.Next(_ids.Count)];
                }
            }
            return ids;
        }
    }
}
