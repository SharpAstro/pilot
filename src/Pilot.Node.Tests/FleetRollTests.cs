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

    private static FleetPairing Paired(string with, double minute) => new() { Key = with, Name = with.ToUpperInvariant(), Address = $"{with}:47731", At = At(minute) };

    private static FleetRemoval Gone(string key, double minute, string by = "b") => new() { Key = key, Name = key.ToUpperInvariant(), At = At(minute), By = by.ToUpperInvariant(), Via = by == "" ? [] : [by] };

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
    public void ARemovalEndsWhatIsFromBeforeItAndANewPairingCountsAgain()
    {
        var without = Take(ABCM(), "b", Says(takenOut: [Gone("m", 5)]), 5);
        Of(without, "a").ShouldBe("b c");
        // An old pairing with it, told late.
        Of(Take(without, "c", Says([Paired("m", 1)]), 6), "a").ShouldBe("b c");
        Of(Take(without, "c", Says([Paired("m", 5)]), 6), "a").ShouldBe("b c");
        Of(Take(without, "c", Says([Paired("m", 6)]), 6), "a").ShouldBe("b c m");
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
        Of(Take(without, "b", Says([Paired("c", 12)]), 12), "a").ShouldBe("b c");
    }

    [Fact]
    public void APairingFromTheFutureIsNoneUntilThenAndARemovalFromThereCountsNow()
    {
        Of(Take(ABCM(), "b", Says([Paired("e", 60)]), 5), "a").ShouldBe("b c m");
        Of(Take(ABCM(), "b", Says([Paired("e", 60)]), 56), "a").ShouldBe("b c e m");

        var without = Take(ABCM(), "b", Says(takenOut: [Gone("m", 600)]), 5);
        (Of(without, "a"), without.Out["m"].At).ShouldBe(("b c", At(5) + FleetRoll.ClocksApart));
    }

    /// <summary>Else two machines tell each other the same without a pause for as long as its date is ahead, and what a person paired since ends each time.</summary>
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

        foreach (var minute in new[] { 31, 59.9, 60, 65, 66, 1e5 })
        {
            Take(again, "m", word, minute).ShouldBeSameAs(again, $"at {minute}");
        }
        // Another removal of it counts as ever.
        Of(Take(again, "m", Says(takenOut: [Gone("c", 70, "")]), 70), "a").ShouldBe("b m");
    }

    [Fact]
    public void OnceTheDateOfARemovalHasComeItIsTheOneThatCountsForWhoeverIsStillOut()
    {
        var word = Says(takenOut: [Gone("m", 65)]);
        var roll = Take(ABCM(), "b", word, 5);
        roll.Out["m"].At.ShouldBe(At(10));

        roll = Take(roll, "b", word, 61);

        roll.Out["m"].At.ShouldBe(At(65));
        Take(roll, "b", word, 62).ShouldBeSameAs(roll);
        Of(Take(roll, "c", Says([Paired("m", 40)]), 62), "a").ShouldBe("b c");
    }

    [Fact]
    public void WhoeverTookARemovalForEarlierThanItWasToldHasHeardOfItAll()
    {
        // The clock of a is an hour ahead as its person takes m out.
        var a = ABCM().TakeOut("a", "m", "A", At(65));
        var b = FleetRoll.Empty.Pair("b", Machine("a"), At(0)).Pair("b", Machine("m"), At(2)).Take("b", "a", a.Word("a", "A", true, _ => ""), At(5), out _);
        (Of(b, "b"), b.Out["m"].At).ShouldBe(("a", At(10)));

        a.HeardBy("b", b.Word("b", "B", true, _ => "")).Out["m"].Unheard.ShouldBe(["c"]);
        // An older removal of it is none of this one.
        a.HeardBy("b", Says(takenOut: [Gone("m", 10)])).Out["m"].Unheard.Order().ShouldBe(["b", "c"]);
    }

    [Fact]
    public void APairingThatThisMachineDatedByAClockThatWasAheadEndsWithARemovalToo()
    {
        var roll = ABCM().Pair("a", Machine("x"), At(600));
        Of(roll, "a").ShouldBe("b c m x");

        roll = Take(roll, "b", Says(takenOut: [Gone("x", 9)]), 10);

        Of(roll, "a").ShouldBe("b c m");
        Of(Take(roll, "b", Says([Paired("e", 650)]), 700), "a").ShouldBe("b c e m");
    }

    [Fact]
    public void AMachineThatStandsByItsPairingsLosesTheOneThatWasTakenOutInTheMeantime()
    {
        var roll = Take(FleetRoll.Empty.Pair("a", Machine("b"), At(0)).Pair("a", Machine("m"), At(1)), "m", Says(takenOut: [Gone("m3", -10, "")]), 4);
        // b was told that a is out, by one that is out here. So a stands by what it was paired with, m among it.
        roll = roll.Take("a", "b", Says(takenOut: [Gone("a", 9.9, "m3")]), At(5), out var contested);
        (contested, Of(roll, "a")).ShouldBe((true, "b m"));
        // One that believed it hears that the pairings hold.
        var believed = FleetRoll.Empty.Pair("c", Machine("b"), At(0)).Pair("c", Machine("a"), At(0)).Take("c", "b", Says([Paired("a", 12)], [Gone("a", 9.9, "m3")]), At(12), out _);
        Of(believed.Take("c", "a", Says([Paired("m", 1)]), At(12), out _), "c").ShouldBe("a b");
        Of(believed.Take("c", "a", roll.Word("a", "A", true, _ => ""), At(12), out _), "c").ShouldBe("a b m");

        // That m was taken out on b before that is heard now.
        roll = Take(roll, "b", Says(takenOut: [Gone("m", 5, "")]), 5.5);

        Of(roll, "a").ShouldBe("b");
        Of(believed.Take("c", "b", Says(takenOut: [Gone("m", 5, "")]), At(12), out _).Take("c", "a", Says([Paired("m", 1) with { Stands = At(10) }]), At(12), out _), "c").ShouldBe("a b");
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
        a = a.Take("a", "c", c.Word("c", "C", true, m => ""), At(10), out var contested);
        c = c.Take("c", "a", a.Word("a", "A", true, m => ""), At(10), out _);

        contested.ShouldBeFalse("it was paired again since, so there is nothing to tell");
        (Of(a, "a"), Of(c, "c")).ShouldBe(("c d", "a d"));
    }

    [Fact]
    public void OneThatIsBackWithANewPairingLetsGoOfWhatItWasPairedWithBefore()
    {
        // a was taken out, which it hears of only now, and was paired with e since: d it had brought in.
        var roll = Take(ABCM().Pair("a", Machine("d"), At(1)).Pair("a", Machine("e"), At(9)), "e", Says([Paired("a", 9), Paired("b", 3)], [Gone("a", 5)]), 10);

        Of(roll, "a").ShouldBe("b e");
        roll.Machines["d"].LostBy.ShouldBe(["b", "e"]);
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
        without = without.HeardBy("b", Says(takenOut: [Gone("m", 6, "a")])).HeardBy("c", Says(takenOut: [Gone("d", 6)])).HeardBy("d", Says(takenOut: [Gone("m", 5.9)]));
        without.Out["m"].Unheard.Order().ShouldBe(["c", "d", "n"]);
        // One that is out itself is waited for no longer.
        without.TakeOut("a", "c", "A", At(7)).Out["m"].Unheard.Order().ShouldBe(["d", "n"]);
        without.GiveUpOn("n").Out["m"].Unheard.Order().ShouldBe(["c", "d"]);
    }

    [Fact]
    public void WhatOneMachineCanHaveWrittenHereIsLimitedAndTakesNoPlaceOfWhatAPersonDid()
    {
        var many = Enumerable.Range(0, 5_000).Select(i => $"x{i}").ToArray();
        var roll = Take(ABCM(), "m", Says([.. many.Select(k => Paired(k, 4))]), 5);
        roll.Pairings.Keys.Count(p => p.By == "m").ShouldBe(FleetRoll.MostPairingsOfOne);
        roll.Reach("a").Count.ShouldBe(FleetRoll.MostMembers);
        roll.IsIn("a", "b").ShouldBeTrue();

        foreach (var part in many.Chunk(500))
        {
            roll = Take(roll, "m", Says(takenOut: [.. part.Select(k => Gone(k, 5, "m"))]), 5);
        }
        roll.Out.Count.ShouldBeLessThanOrEqualTo(FleetRoll.MostOut + FleetRoll.MostPairingsOfOne);
        var dated = roll;
        foreach (var i in Enumerable.Range(0, 20))
        {
            dated = Take(dated, "m", Says(takenOut: [Gone("c", 1e6 + i, "m")]), 5 + i);
        }
        dated.Out["c"].Ahead.Length.ShouldBe(FleetRoll.MostAhead);
        // More of the kind find no place, and what counts does.
        Of(Take(roll, "m", Says([.. many.Select(k => Paired(k, 6))]), 6), "a").ShouldBe("b c m");
        Of(Take(roll, "b", Says(takenOut: [Gone("m", 6)]), 6), "a").ShouldBe("b c");
        Of(roll.TakeOut("a", "m", "A", At(6)).Pair("a", Machine("e"), At(7)), "a").ShouldBe("b c e");
    }

    [Fact]
    public void AMachineTellsItsPairingsToTheFleetOnlyAndTheRemovalsToWhoeverAsks()
    {
        var roll = ABCM().TakeOut("a", "m", "A", At(5));

        var word = roll.Word("a", "A", isIn: true, m => $"{m.Key}:1");
        (word.Called, string.Join(" ", word.Paired.Select(p => $"{p.Key}@{p.Address}")), string.Join(" ", word.TakenOut.Select(o => $"{o.Key} by {o.By}"))).ShouldBe(("A", "b@b:1", "m by A"));

        word = roll.Word("a", "A", isIn: false, m => m.Address);
        (word.Called, word.Paired.Length, word.TakenOut.Length).ShouldBe((null, 0, 1));
    }

    // ---- One machine that says whatever it likes ----

    /// <summary>
    /// Four honest machines, <c>a</c> to <c>d</c>, in a fleet with <c>m</c>, which has some more keys of its own. For a while m and these tell anybody anything. Then a person takes m out on one of the four, which says who has
    /// not heard of it. Whoever it does not name lets m and its keys do nothing any more, and keeps to that, whatever these say from then on. Once they say no more, the four come to have nothing new to say either.
    /// </summary>
    [Fact]
    public void AMachineThatIsTakenOutIsOutWhereverItIsSaidToBeWhateverItSaysBeforeAndAfter()
    {
        var heard = 0;
        for (var seed = 0; seed < 400; seed++)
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

            world.TalkOfNews().ShouldBeFalse($"seed {seed}: {world.Log}");
            var waiting = world.Rolls[on].Out["m"].Unheard;
            foreach (var machine in world.Honest.Where(h => !waiting.Contains(h)))
            {
                world.Rolls[machine].Reach(machine).Select(m => m.Key).ShouldNotContain(k => k.StartsWith('m'), $"seed {seed}, on {machine}, taken out on {on}: {world.Log}");
                heard++;
            }
        }
        // Not by leaving most of them out.
        heard.ShouldBeGreaterThan(1_500);
    }

    private sealed class World
    {
        public readonly string[] Honest = ["a", "b", "c", "d"];
        private static readonly string[] Keys = ["m", "m1", "m2", "m3"];
        public readonly Random Random;
        public readonly Dictionary<string, FleetRoll> Rolls = [];
        private readonly List<string> _log = [];
        private double _minute;

        public World(int seed)
        {
            Random = new Random(seed);
            // Each pairing of a person's, in some order: a tree at least, and some more.
            foreach (var machine in Honest)
            {
                Rolls[machine] = FleetRoll.Empty;
            }
            string[] all = [.. Honest, "m"];
            Random.Shuffle(all);
            for (var i = 1; i < all.Length; i++)
            {
                Pair(all[i], all[Random.Next(i)]);
            }
            Pair(Honest[Random.Next(4)], "m");
        }

        public string Log => string.Join("; ", _log);

        private DateTimeOffset Now => At(_minute);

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
                    Rolls[by] = roll.Pair(by, Machine(with), Now);
                }
            }
        }

        public void TakeOut(string on)
        {
            _minute += 1;
            _log.Add($"{on} takes m out");
            Rolls[on] = Rolls[on].TakeOut(on, "m", on, Now);
        }

        private void Say(string from, string to, FleetWord word)
        {
            var roll = Rolls[to];
            if (roll.Knows(from))
            {
                Rolls[to] = roll.Take(to, from, word, Now, out _).HeardBy(from, word);
            }
        }

        /// <summary>One honest machine tells another, which answers, if either would do so: one of its fleet, or one that has to hear of a removal.</summary>
        private void Talk(string from, string to)
        {
            var roll = Rolls[from];
            if (from != to && (roll.IsIn(from, to) || roll.Out.Values.Any(o => o.Unheard.Contains(to))) && Rolls[to].Knows(from))
            {
                Say(from, to, roll.Word(from, from, roll.IsIn(from, to), m => m.Address));
                Say(to, from, Rolls[to].Word(to, to, Rolls[to].IsIn(to, from), m => m.Address));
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
            var paired = Enumerable.Range(0, Random.Next(4)).Select(_ => Paired(Anybody(), Date())).ToArray();
            var gone = Enumerable.Range(0, Random.Next(3)).Select(_ => Gone(Anybody(), Date(), Anybody())).ToArray();
            _log.Add($"{from}>{to}: +{string.Join(",", paired.Select(p => p.Key))} -{string.Join(",", gone.Select(g => $"{g.Key}/{string.Join(">", g.Via)}"))}");
            Say(from, to, Says(paired, gone));
        }
    }
}
