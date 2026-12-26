using System.Collections.Immutable;
using System.Security.Cryptography;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Who is in the fleet, worked out from what persons did: which two machines were paired both ways (<see cref="Pairings"/>), and which one was taken out (<see cref="Out"/>). No machine says who is in it.
/// <para><b>A pairing counts</b> until one of its two is taken out. Each removal has an id, made where a person did it (<see cref="FleetOut.Ids"/>), and a pairing says which removals of its two were known where it was made
/// (<see cref="FleetPaired"/>). One that it knew of does not end it, whoever brings that up again and whenever. One that it did not know of does: no date says which of the two came first, as a clock can be wrong. Only a removal from days
/// before the pairing (<see cref="MuchOlder"/>) ends nothing. All dates here are by this machine's clock, those that others tell are brought to it (<see cref="DateOf"/>).</para>
/// <para><b>The fleet</b> is whoever is reached from this machine over pairings that count (<see cref="Reach"/>). So one that came in through a machine alone goes with it, and does not come back with it.</para>
/// <para><b>Who may say what</b> (<see cref="Take"/>). Of its pairings each machine says its own, over the connection that proves which one it is, and nobody says another's. A removal any machine of the fleet may say, and
/// each passes on those it knows. One that is not in it is heard on one thing only: that whoever took it out here is out itself (<see cref="MayAnswer"/>).</para>
/// <para><b>Who has to hear of a removal</b> (<see cref="FleetOut.Unheard"/>): the machines that were in the fleet with the one that is out, and those that went from it lately and not by a person here. The one that is out
/// could have cut them off, and commands them for as long as they do not know.</para>
/// <para>A removal is kept for good, so that no pairing that did not know of it counts again, whoever tells of it. What one machine can have written here is limited, and what a person did here is not.</para>
/// </summary>
internal sealed record FleetRoll
{
    /// <summary>More machines than one person has.</summary>
    public const int MostMembers = 100;

    /// <summary>How many pairings are kept of one other machine.</summary>
    public const int MostPairingsOfOne = 100;

    /// <summary>
    /// With as many removals as this by the word of machines that are in the fleet, no pairing of another machine is taken any more, so that no more come up: a removal of a machine that is in the fleet is always taken, and one of
    /// another up to that. What came by one that has gone since is no part of it, so that nothing is held up for good.
    /// </summary>
    public const int MostOut = 1_000;

    /// <summary>How many entries are read of one word: more than an honest one has.</summary>
    public const int MostTold = 2_000;

    /// <summary>How many bytes are read of one word (<see cref="OpenRoutes.ReadsAtMost"/>). With as many removals as there may be (<see cref="MostOut"/>), each with all that it came by, one has some 1.5 MB.</summary>
    public const int MostInWord = 4 * 1024 * 1024;

    /// <summary>How many machines are kept of those that a word came by, the last ones.</summary>
    public const int MostVia = 8;

    /// <summary>How many removals are kept of one machine, the last ones. One that is out here by as many is out, and no more are added.</summary>
    public const int MostRemovals = 32;

    /// <summary>For how long one that went from the fleet by another machine's word is told of removals.</summary>
    public static readonly TimeSpan Lately = TimeSpan.FromDays(90);

    /// <summary>Whether <paramref name="id"/> has the form of a removal's id (<see cref="FleetOut.Ids"/>).</summary>
    public static bool IsId(string? id) => id is { Length: 2 * IdBytes } && id.All(char.IsAsciiHexDigitLower);

    private const int IdBytes = 8;

    /// <summary>How much older than a pairing a removal has to be to end nothing, when the pairing did not know of it. No clocks that are believed (<see cref="DaysOff"/>) make that of one that came later, not over a few machines either.</summary>
    public static readonly TimeSpan MuchOlder = TimeSpan.FromDays(7);

    /// <summary>A clock that is further than this from the one here is not believed. Another time zone's time is no more than that.</summary>
    public static readonly TimeSpan DaysOff = TimeSpan.FromDays(1);

    /// <summary>Clocks that are no further apart than this count as the same, and what is dated later than now by more has a date that cannot be right.</summary>
    public static readonly TimeSpan ClocksApart = TimeSpan.FromMinutes(5);

    // As old as a pairing can be, for one whose date cannot be right.
    private static readonly DateTimeOffset LongAgo = DateTimeOffset.UnixEpoch;

    public static readonly FleetRoll Empty = new();

    /// <summary>What is known of each machine that is in the fleet or was, by its key.</summary>
    public ImmutableDictionary<string, FleetMachine> Machines { get; init; } = ImmutableDictionary.Create<string, FleetMachine>(StringComparer.Ordinal);

    /// <summary>The pairings both ways, by the machine that says so and the other one. Only those that count.</summary>
    public ImmutableDictionary<(string By, string Key), FleetPaired> Pairings { get; init; } = ImmutableDictionary<(string, string), FleetPaired>.Empty;

    /// <summary>The machines that were taken out, by their keys. One that was paired again since is here as well.</summary>
    public ImmutableDictionary<string, FleetOut> Out { get; init; } = ImmutableDictionary.Create<string, FleetOut>(StringComparer.Ordinal);

    /// <summary>One machine of the fleet, and the one whose pairing brought it in; null for this machine.</summary>
    public readonly record struct Reached(string Key, string? Through);

    // Who is reached over the pairings Over: every question here comes down to that, so it is worked out once for as long as these are the same. It goes along with a copy, and is no part of what a roll is (Equals).
    private sealed record Fleet(ImmutableDictionary<(string By, string Key), FleetPaired> Over, string Own, IReadOnlyList<Reached> All, HashSet<string> Keys);

    private Fleet? _fleet;

    public bool Equals(FleetRoll? other) => other is not null && Machines == other.Machines && Pairings == other.Pairings && Out == other.Out;

    public override int GetHashCode() => HashCode.Combine(Machines, Pairings, Out);

    private Fleet Of(string own)
    {
        if (_fleet is { } known && known.Over == Pairings && known.Own == own)
        {
            return known;
        }
        var all = Walk(own, null);
        return _fleet = new Fleet(Pairings, own, all, all.Select(r => r.Key).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>The fleet of the machine <paramref name="own"/>, itself first and then the nearest, the oldest pairing first.</summary>
    /// <param name="but">One that is looked past, for who would be left without it.</param>
    public IReadOnlyList<Reached> Reach(string own, string? but = null) => but is null ? Of(own).All : Walk(own, but);

    private List<Reached> Walk(string own, string? but)
    {
        var all = new List<Reached> { new(own, null) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { own };
        if (but is not null)
        {
            seen.Add(but);
        }
        var of = Pairings.ToLookup(p => p.Key.By, p => (p.Key.Key, p.Value.At), StringComparer.Ordinal);
        for (var i = 0; i < all.Count; i++)
        {
            foreach (var (key, _) in of[all[i].Key].OrderBy(p => p.At).ThenBy(p => p.Key, StringComparer.Ordinal))
            {
                if (all.Count < MostMembers && seen.Add(key))
                {
                    all.Add(new(key, all[i].Key));
                }
            }
        }
        return all;
    }

    // The caller's own, to take from.
    private HashSet<string> Keys(string own, string? but = null) => Reach(own, but).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="key"/> is another machine of the fleet of <paramref name="own"/>.</summary>
    public bool IsIn(string own, string key) => key != own && Of(own).Keys.Contains(key);

    /// <summary>Whether the machine with that key is in the fleet or was, as far as is known here.</summary>
    public bool Knows(string key) => Machines.ContainsKey(key) || Out.ContainsKey(key);

    /// <summary>What the machine with that key is called here, or was.</summary>
    public string? NameOf(string key) => Machines.GetValueOrDefault(key)?.Name ?? Out.GetValueOrDefault(key)?.Name;

    private bool Counts(string by, string key, FleetPaired paired) =>
        !(Out.GetValueOrDefault(key) is { } other && other.Ids.Any(id => !paired.Knew.Contains(id)) && paired.At - other.At <= MuchOlder)
        // Nobody is in by this one: it says what still counts of the pairings of a machine that is back, and for that the dates will do.
        && !(Out.GetValueOrDefault(by) is { } self && self.Ids.Any(id => !paired.Stands.Contains(id)) && paired.At <= self.At);

    /// <summary>What is known already, and of <paramref name="told"/> what is not: the last <paramref name="most"/> of all. The same as before when there is nothing new.</summary>
    internal static ImmutableArray<string> Join(ImmutableArray<string> known, IEnumerable<string> told, int most)
    {
        string[] news = [.. told.Where(id => !known.Contains(id)).Distinct(StringComparer.Ordinal).Take(most)];
        return news.Length == 0 ? known : [.. known.Concat(news).TakeLast(most)];
    }

    /// <summary>A person paired <paramref name="own"/>, this machine, with <paramref name="other"/>, now. Every removal of either that is known here is from before that.</summary>
    public FleetRoll Pair(string own, FleetMachine other, DateTimeOffset now)
    {
        Pairings.TryGetValue((own, other.Key), out var before);
        return this with
        {
            Machines = Machines.SetItem(other.Key, other),
            Pairings = Pairings.SetItem((own, other.Key), new FleetPaired { At = now, Knew = All(before?.Knew, other.Key), Stands = All(before?.Stands, own) }),
        };

        // What is known here last, so that none of it finds no place.
        ImmutableArray<string> All(ImmutableArray<string>? earlier, string key)
        {
            var known = Out.GetValueOrDefault(key)?.Ids ?? [];
            return [.. (earlier ?? []).Where(id => !known.Contains(id)).TakeLast(FleetPaired.Most - known.Length), .. known];
        }
    }

    /// <summary>A person took the machine <paramref name="key"/> out, on this one, now. No pairing knows of that yet.</summary>
    /// <param name="machine">What this machine is called.</param>
    public FleetRoll TakeOut(string own, string key, string machine, DateTimeOffset now)
    {
        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(IdBytes));
        var gone = new FleetOut
        {
            Key = key, Name = NameOf(key) ?? "", At = now, By = machine, Ids = Join(Out.GetValueOrDefault(key)?.Ids ?? [], [id], MostRemovals), Own = id, Since = now,
            Unheard = [.. Reach(own).Select(r => r.Key).Where(k => k != own && k != key), .. CutOff(own, now).Where(k => k != key)],
        };
        return NoneAhead(key, now).Without(gone).Lost(own, this, [], now);
    }

    // A pairing of the machine that is dated later than now this one dated by a clock that was ahead. That says nothing of when it was, and it would count for as long as it is ahead.
    private FleetRoll NoneAhead(string key, DateTimeOffset now) =>
        this with
        {
            Pairings = Pairings.SetItems(Pairings.Where(p => (p.Key.By == key || p.Key.Key == key) && p.Value.At > now + ClocksApart).Select(p => KeyValuePair.Create(p.Key, p.Value with { At = LongAgo }))),
        };

    private bool IsFull(string own)
    {
        var members = Keys(own);
        return Out.Values.Count(o => o.Via is not [] && o.Via.All(members.Contains)) >= MostOut;
    }

    // The machines that are in the fleet by the one with that key alone, and it.
    private HashSet<string> Branch(string own, string key)
    {
        var branch = Keys(own);
        branch.ExceptWith(Keys(own, but: key));
        branch.Add(key);
        return branch;
    }

    /// <summary>The machines that went from the fleet lately by another one's word and did not come back.</summary>
    public IEnumerable<string> CutOff(string own, DateTimeOffset now)
    {
        var members = Keys(own);
        return Machines.Values.Where(m => m.LostBy.Length > 0 && now - m.LostAt < Lately && !members.Contains(m.Key)).Select(m => m.Key);
    }

    private FleetRoll Without(FleetOut gone)
    {
        // Nobody waits any more for one that a person here takes out to hear of another. One that is out by another machine's word may have been cut off by the very one it has to hear of.
        var with = gone.Own.Length > 0 && gone.Via is [] ? GiveUpOn(gone.Key) : this;
        with = with with { Out = with.Out.SetItem(gone.Key, gone) };
        return with with { Pairings = with.Pairings.RemoveRange(with.Pairings.Where(p => !with.Counts(p.Key.By, p.Key.Key, p.Value)).Select(p => p.Key)) };
    }

    // Notes by whose word the machines went that were in the fleet before. What they said of their pairings goes with them, however it was dated: one that comes back says it again.
    private FleetRoll Lost(string own, FleetRoll before, ImmutableArray<string> by, DateTimeOffset now)
    {
        var lost = before.Keys(own);
        lost.ExceptWith(Keys(own));
        return lost.Count == 0 ? this : this with
        {
            Machines = Machines.SetItems(lost.Select(k => Machines.GetValueOrDefault(k)).OfType<FleetMachine>().Select(m => KeyValuePair.Create(m.Key, m with { LostBy = by, LostAt = now }))),
            Pairings = Pairings.RemoveRange(Pairings.Keys.Where(p => lost.Contains(p.By))),
        };
    }

    /// <summary>
    /// What the machine <paramref name="from"/> said (<see cref="FleetWord"/>), over the connection that proved which one it is, as far as it may say it: first the removals, and what <paramref name="from"/> was paired with if it
    /// is in the fleet after them.
    /// </summary>
    /// <param name="word">With its entries checked for their form, and its addresses for being of use here.</param>
    /// <param name="contested">Whether it said that this machine is out, by the word of one that is not in the fleet here any more: nothing goes by that, and the person is told.</param>
    public FleetRoll Take(string own, string from, FleetWord word, DateTimeOffset now, out bool contested)
    {
        contested = false;
        var isIn = IsIn(own, from);
        var roll = this;
        foreach (var gone in word.TakenOut.Take(MostTold).Where(g => g.Key != own))
        {
            if (isIn || MayAnswer(own, from, gone.Key))
            {
                roll = roll.Hear(own, from, gone, DateOf(gone.At, word.Now, now), now);
            }
        }
        // Of this machine itself last: who says so may be out by now.
        if (isIn && word.TakenOut.FirstOrDefault(g => g.Key == own) is { Ids.Length: > 0 } self)
        {
            // As that one was paired with this machine it knew of these. So they are from before that, and from before whatever this one was paired with since.
            string[] knew = [.. word.Paired.Where(p => p.Key == own).SelectMany(p => p.Knew)];
            if (roll.Pairings.TryGetValue((own, from), out var ours))
            {
                roll = roll.StandBy(own, knew, ours.At);
            }
            if (self.Via.Any(k => k != own && roll.Knows(k) && !roll.IsIn(own, k)))
            {
                var stands = roll.StandBy(own, self.Ids, DateTimeOffset.MinValue);
                // Nor is there anything to tell when a person has paired it again since, on any machine.
                contested = stands != roll && !self.Ids.All(knew.Contains) && !roll.Pairings.Any(p => p.Key.Key == own && self.Ids.All(p.Value.Knew.Contains));
                roll = stands;
            }
            else
            {
                roll = roll.Hear(own, from, self, DateOf(self.At, word.Now, now), now);
            }
        }
        return roll.IsIn(own, from) ? roll.TakePairings(own, from, word, now) : roll;
    }

    // What was dated by the clock there, by the one here. Null where nobody can tell: that clock is days off, or it would be later than now.
    private static DateTimeOffset? DateOf(DateTimeOffset at, DateTimeOffset? there, DateTimeOffset now)
    {
        var behind = now - (there ?? now);
        if (behind.Duration() > DaysOff)
        {
            return null;
        }
        // Clocks that are about the same count as the same: the word took a moment, too.
        if (behind.Duration() > ClocksApart)
        {
            at = new(Math.Clamp(at.UtcTicks + behind.Ticks, DateTimeOffset.MinValue.Ticks, DateTimeOffset.MaxValue.Ticks), TimeSpan.Zero);
        }
        return at > now + ClocksApart ? null : at;
    }

    // Those removals of this machine end nothing that it was paired with since then. Others are told so, and when the two were paired stays as it was.
    private FleetRoll StandBy(string own, IEnumerable<string> ids, DateTimeOffset since)
    {
        string[] all = [.. ids];
        var pairings = Pairings;
        foreach (var (key, paired) in Pairings.Where(p => p.Key.By == own && p.Value.At >= since))
        {
            pairings = pairings.SetItem(key, paired.And(paired.At, [], all));
        }
        return pairings == Pairings ? this : this with { Pairings = pairings };
    }

    private FleetRoll TakePairings(string own, string from, FleetWord word, DateTimeOffset now)
    {
        var roll = this;
        foreach (var pairing in word.Paired.Take(MostTold))
        {
            var id = (from, pairing.Key);
            var isKnown = roll.Pairings.TryGetValue(id, out var before);
            var date = DateOf(pairing.At, word.Now, now) ?? LongAgo;
            // Told again, a date is not to the moment what it was, and that is no news.
            var paired = (before ?? new FleetPaired { At = date }).And(date > before?.At + ClocksApart ? date : before?.At ?? date, pairing.Knew, pairing.Stands);
            if (pairing.Key == from || !roll.Counts(from, pairing.Key, paired) || paired == before)
            {
                continue;
            }
            // Nor may one machine name so many that are out of reach here, whose removals would then have to be kept.
            if (!isKnown && (roll.IsFull(own) || roll.Pairings.Keys.Count(p => p.By == from) >= MostPairingsOfOne || roll.Keys(own) is { Count: >= MostMembers } members && !members.Contains(pairing.Key)))
            {
                break;
            }
            roll = roll with
            {
                Pairings = roll.Pairings.SetItem(id, paired),
                // One that comes in is called what it was paired as. After that it says so itself.
                Machines = pairing.Key == own || roll.IsIn(own, pairing.Key) ? roll.Machines
                    : roll.Machines.SetItem(pairing.Key, new FleetMachine { Key = pairing.Key, Name = pairing.Name, Host = pairing.Host, Address = pairing.Address }),
            };
        }
        return roll;
    }

    /// <param name="date">When it was, or null when that cannot be told.</param>
    private FleetRoll Hear(string own, string from, FleetRemoval gone, DateTimeOffset? date, DateTimeOffset now)
    {
        var known = Out.GetValueOrDefault(gone.Key);
        var isOut = gone.Key != own && !IsIn(own, gone.Key);
        if (gone.Ids.Length == 0 || isOut && known is null && IsFull(own))
        {
            return this;
        }
        var ids = isOut && known?.Ids.Length >= MostRemovals ? known.Ids : Join(known?.Ids ?? [], gone.Ids, MostRemovals);
        // One that is new here is of now when nobody can tell. Of one that is known a later date is taken, and where nobody can tell it is of now if there is a pairing left that did not know of it: whoever told of it first may have
        // given it any date, the one that is out among them.
        var isNew = known is null || ids != known.Ids;
        var at = date ?? (known is null || isNew || Without(known with { At = now }).Pairings != Pairings ? now : LongAgo);
        if (!isNew && !(at > known?.At + ClocksApart))
        {
            return this;
        }
        at = known?.At > at ? known.At : at;
        var roll = NoneAhead(gone.Key, now);
        // One that a person took out here, and nobody paired since, is out by that one, whoever says it too.
        if (known is { Via.Length: 0 } && isOut)
        {
            return roll.Without(known with { At = at, Ids = ids });
        }
        ImmutableArray<string> via = [.. gone.Via.TakeLast(MostVia - 1), from];
        // The machines of the fleet are told with every round, and the one where a person did it waits for them. Those that were cut off it may not know.
        return roll.Without(new FleetOut
        {
            Key = gone.Key, Name = NameOf(gone.Key) ?? gone.Name, At = at, By = gone.By, Via = via, Ids = ids, Since = now, Unheard = gone.Key == own ? [] : [.. CutOff(own, now).Where(k => k != from && k != gone.Key)],
        }).Lost(own, this, via, now);
    }

    /// <summary>
    /// Whether <paramref name="from"/>, which is not in the fleet here, is heard when it says that <paramref name="subject"/> is out. Of two machines that take each other out nobody here can know which one is still its
    /// person's, so both are out then: <paramref name="subject"/> is one of those that the word came by here on which <paramref name="from"/> went, or the only one that brought such a one in, and nobody paired it again since. Where a
    /// person here has taken one of those out, it is known who that was, and none of the others is answerable for it.
    /// </summary>
    private bool MayAnswer(string own, string from, string subject)
    {
        if (subject == own || IsIn(own, from) || Machines.GetValueOrDefault(from) is not { LostBy.Length: > 0 } gone || !Branch(own, subject).Overlaps(gone.LostBy))
        {
            return false;
        }
        if (gone.LostBy.Any(k => Out.GetValueOrDefault(k) is { Own.Length: > 0, Via: [] } && !IsIn(own, k)))
        {
            return false;
        }
        // By a machine that is in without it, and by when that one went here: the dates that come from the one in question say nothing.
        var others = Keys(own, but: subject);
        return !Pairings.Any(p => p.Key.Key == subject && others.Contains(p.Key.By) && p.Value.At > gone.LostAt);
    }

    /// <summary>What this machine says to another one: of its own pairings only to one of the fleet, and of the removals all it knows.</summary>
    /// <param name="address">Where a machine was reached last.</param>
    public FleetWord Word(string own, string called, bool isIn, Func<FleetMachine, string> address, DateTimeOffset now) => new()
    {
        Now = now,
        Called = isIn ? called : null,
        Paired = isIn ? [.. Pairings.Where(p => p.Key.By == own).OrderBy(p => p.Value.At).Select(p => Machines.GetValueOrDefault(p.Key.Key) is { } m
            ? new FleetPairing { Key = m.Key, Name = m.Name, Host = m.Host, Address = address(m), At = p.Value.At, Knew = [.. p.Value.Knew], Stands = [.. p.Value.Stands] } : null).OfType<FleetPairing>()] : [],
        // Only so many are read of a word, so what may be made up comes last: a person here did it, then of machines that were in the fleet, and the newest first.
        TakenOut = [.. Out.Values.OrderByDescending(o => o.Own.Length > 0).ThenByDescending(o => Machines.ContainsKey(o.Key)).ThenByDescending(o => o.Since).Select(o => new FleetRemoval { Key = o.Key, Name = o.Name, At = o.At, By = o.By, Via = [.. o.Via], Ids = [.. o.Ids] })],
    };

    /// <summary>The machine <paramref name="from"/> said <paramref name="word"/>: of each removal that it has too, it has heard.</summary>
    public FleetRoll HeardBy(string from, FleetWord word)
    {
        var roll = this;
        foreach (var gone in Out.Values.Where(o => o.Unheard.Contains(from)))
        {
            if (word.TakenOut.Any(t => t.Key == gone.Key && (gone.Own.Length > 0 ? t.Ids.Contains(gone.Own) : gone.Ids.All(t.Ids.Contains))))
            {
                roll = roll with { Out = roll.Out.SetItem(gone.Key, gone with { Unheard = gone.Unheard.Remove(from) }) };
            }
        }
        return roll;
    }

    /// <summary>The machine <paramref name="key"/> is waited for no longer (<see cref="FleetOut.Unheard"/>).</summary>
    public FleetRoll GiveUpOn(string key) =>
        this with { Out = Out.SetItems(Out.Values.Where(o => o.Unheard.Contains(key)).Select(o => KeyValuePair.Create(o.Key, o with { Unheard = o.Unheard.Remove(key) }))) };
}

/// <summary>That a person paired two machines both ways, as one of them says it.</summary>
internal sealed record FleetPaired
{
    /// <summary>How many removals a pairing says it knew of, of each of the two: more than are kept of one machine.</summary>
    public const int Most = 2 * FleetRoll.MostRemovals;

    /// <summary>When that was, by the clock of the one that says it.</summary>
    public required DateTimeOffset At { get; init; }

    /// <summary>The removals of the other machine that were known where the person did it. Any other ends the pairing.</summary>
    public ImmutableArray<string> Knew { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>The removals of the machine that says it which the pairing holds against: those it knew of then, and those that others were told of falsely.</summary>
    public ImmutableArray<string> Stands { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>What was said of this pairing and what is said now: the later date, and every removal that was known. This one itself when nothing of it is new.</summary>
    public FleetPaired And(DateTimeOffset at, IEnumerable<string> knew, IEnumerable<string> stands)
    {
        var (allKnew, allStands) = (FleetRoll.Join(Knew, knew, Most), FleetRoll.Join(Stands, stands, Most));
        return at <= At && allKnew == Knew && allStands == Stands ? this : new FleetPaired { At = at > At ? at : At, Knew = allKnew, Stands = allStands };
    }
}

/// <summary>What is known of a machine that is or was in the fleet.</summary>
internal sealed record FleetMachine
{
    /// <summary>What it is known by: it proves it on every connection.</summary>
    public required string Key { get; init; }

    /// <summary>What it is called here.</summary>
    public required string Name { get; init; }

    /// <summary>What its computer is called, which its node is found by too.</summary>
    public string? Host { get; init; }

    /// <summary>Where it was said to be when it came in, or was when it went: a hint, and empty when there was none.</summary>
    public string Address { get; init => field = value ?? ""; } = "";

    /// <summary>For one that is in the fleet no more: the machines that the word came by on which it went. Empty when a person did that here.</summary>
    public ImmutableArray<string> LostBy { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>When that was, by this machine's clock.</summary>
    public DateTimeOffset LostAt { get; init; }
}

/// <summary>That a machine was taken out of the fleet, as this machine keeps it.</summary>
internal sealed record FleetOut
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>What the machine is called on which a person did it.</summary>
    public required string By { get; init; }

    /// <summary>The machines it came by to this one, the last of them the one that said it here. Empty when a person did it on this machine.</summary>
    public ImmutableArray<string> Via { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>What the removals of this machine go by, each made where a person did it. Whoever passes one on passes its id on.</summary>
    public ImmutableArray<string> Ids { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>Which of them a person did on this machine; empty when that was on another.</summary>
    public string Own { get; init => field = value ?? ""; } = "";

    /// <summary>Since when it is known here, by this machine's clock.</summary>
    public DateTimeOffset Since { get; init; }

    /// <summary>The machines that have to hear of it and have not said yet that they know. Those of the fleet are among them where a person did it.</summary>
    public ImmutableArray<string> Unheard { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>Whether a person has dismissed the card that says who has not heard of it: they are not told again.</summary>
    public bool IsDismissed { get; init; }
}
