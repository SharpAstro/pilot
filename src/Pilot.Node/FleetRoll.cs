using System.Collections.Immutable;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Who is in the fleet, worked out from what persons did: which two machines were paired both ways (<see cref="Pairings"/>), and which one was taken out (<see cref="Out"/>). No machine says who is in it.
/// <para><b>A pairing counts</b> while it is later than the removal of either of its two. <b>The fleet</b> is whoever is reached from this machine over pairings that count (<see cref="Reach"/>). So one that came in
/// through a machine alone goes with it, and does not come back with it.</para>
/// <para><b>Who may say what</b> (<see cref="Take"/>). Of its pairings each machine says its own, over the connection that proves which one it is, and nobody says another's. A removal any machine of the fleet may say, and
/// each passes on those it knows. One that is not in it is heard on one thing only: that whoever took it out here is out itself (<see cref="MayAnswer"/>).</para>
/// <para><b>Who has to hear of a removal</b> (<see cref="FleetOut.Unheard"/>): the machines that were in the fleet with the one that is out, and those that went from it lately and not by a person here. The one that is out
/// could have cut them off, and commands them for as long as they do not know.</para>
/// <para>A removal is kept for good, so that no pairing from before it counts again, whoever tells of it. What one machine can have written here is limited, and what a person did here is not.</para>
/// </summary>
internal sealed record FleetRoll
{
    /// <summary>More machines than one person has.</summary>
    public const int MostMembers = 100;

    /// <summary>How many pairings are kept of one other machine.</summary>
    public const int MostPairingsOfOne = 100;

    /// <summary>
    /// With as many removals as this, no pairing of another machine is taken any more, so that no more come up: a removal of a machine that is known here is always taken, and one of another up to that.
    /// </summary>
    public const int MostOut = 1_000;

    /// <summary>How many entries are read of one word: more than an honest one has.</summary>
    public const int MostTold = 2_000;

    /// <summary>How many bytes are read of one word (<see cref="OpenRoutes.ReadsAtMost"/>). With as many removals as there may be (<see cref="MostOut"/>), each with all that it came by, one has some 1.5 MB.</summary>
    public const int MostInWord = 4 * 1024 * 1024;

    /// <summary>How many machines are kept of those that a word came by, the last ones.</summary>
    public const int MostVia = 8;

    /// <summary>How many dates are kept of one removal that were ahead of the clock here (<see cref="FleetOut.Ahead"/>), the last ones.</summary>
    public const int MostAhead = 8;

    /// <summary>For how long one that went from the fleet by another machine's word is told of removals.</summary>
    public static readonly TimeSpan Lately = TimeSpan.FromDays(90);

    /// <summary>How far apart the clocks of two machines may be. What is dated later than that is no pairing, and a removal is dated back to it, once for each such date (<see cref="FleetOut.Ahead"/>).</summary>
    public static readonly TimeSpan ClocksApart = TimeSpan.FromMinutes(5);

    public static readonly FleetRoll Empty = new();

    /// <summary>What is known of each machine that is in the fleet or was, by its key.</summary>
    public ImmutableDictionary<string, FleetMachine> Machines { get; init; } = ImmutableDictionary.Create<string, FleetMachine>(StringComparer.Ordinal);

    /// <summary>When a person paired two machines both ways, by the machine that says so and the other one. Only those that count.</summary>
    public ImmutableDictionary<(string By, string Key), FleetPaired> Pairings { get; init; } = ImmutableDictionary<(string, string), FleetPaired>.Empty;

    /// <summary>The machines that were taken out, by their keys. One that was paired again since is here as well.</summary>
    public ImmutableDictionary<string, FleetOut> Out { get; init; } = ImmutableDictionary.Create<string, FleetOut>(StringComparer.Ordinal);

    /// <summary>One machine of the fleet, and the one whose pairing brought it in; null for this machine.</summary>
    public readonly record struct Reached(string Key, string? Through);

    /// <summary>The fleet of the machine <paramref name="own"/>, itself first and then the nearest, the oldest pairing first.</summary>
    /// <param name="but">One that is looked past, for who would be left without it.</param>
    public IReadOnlyList<Reached> Reach(string own, string? but = null)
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

    private HashSet<string> Keys(string own, string? but = null) => Reach(own, but).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>Whether <paramref name="key"/> is another machine of the fleet of <paramref name="own"/>.</summary>
    public bool IsIn(string own, string key) => key != own && Reach(own).Any(r => r.Key == key);

    /// <summary>Whether the machine with that key is in the fleet or was, as far as is known here.</summary>
    public bool Knows(string key) => Machines.ContainsKey(key) || Out.ContainsKey(key);

    /// <summary>What the machine with that key is called here, or was.</summary>
    public string? NameOf(string key) => Machines.GetValueOrDefault(key)?.Name ?? Out.GetValueOrDefault(key)?.Name;

    private bool Counts(string by, string key, FleetPaired paired) => !(Out.GetValueOrDefault(by)?.At >= paired.Stands) && !(Out.GetValueOrDefault(key)?.At >= paired.At);

    // The date that a removal of the machine key must not be before to end the pairing; null where it is none of its own.
    private static DateTimeOffset? EndsAt(string key, (string By, string Key) of, FleetPaired paired) => of.By == key ? paired.Stands : of.Key == key ? paired.At : null;

    // That date for all pairings of the machine that count.
    private DateTimeOffset? Newest(string key) => Pairings.Select(p => EndsAt(key, p.Key, p.Value)).Max();

    /// <summary>A person paired <paramref name="own"/>, this machine, with <paramref name="other"/>, now. It is later than every removal of either that is known here, so it counts.</summary>
    public FleetRoll Pair(string own, FleetMachine other, DateTimeOffset now)
    {
        var at = Later(now, Out.GetValueOrDefault(other.Key)?.At);
        return this with { Machines = Machines.SetItem(other.Key, other), Pairings = Pairings.SetItem((own, other.Key), new(at, Later(at, Out.GetValueOrDefault(own)?.At))) };
    }

    /// <summary>A person took the machine <paramref name="key"/> out, on this one, now. It is later than every pairing of it that is known here.</summary>
    /// <param name="machine">What this machine is called.</param>
    public FleetRoll TakeOut(string own, string key, string machine, DateTimeOffset now)
    {
        var gone = new FleetOut
        {
            Key = key, Name = NameOf(key) ?? "", At = Later(now, Newest(key), Out.GetValueOrDefault(key)?.At), By = machine, Ahead = Out.GetValueOrDefault(key)?.Ahead ?? [],
            Unheard = [.. Reach(own).Select(r => r.Key).Where(k => k != own && k != key), .. CutOff(own, now).Where(k => k != key)],
        };
        return Without(gone).Lost(own, this, [], now);
    }

    private static DateTimeOffset Later(DateTimeOffset now, params ReadOnlySpan<DateTimeOffset?> known)
    {
        foreach (var at in known)
        {
            now = at >= now ? at.Value.AddTicks(1) : now;
        }
        return now;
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
        // Nobody waits any more for one that is out itself to hear of another.
        var with = this with { Out = Out.SetItems(Out.Values.Where(o => o.Unheard.Contains(gone.Key)).Select(o => KeyValuePair.Create(o.Key, o with { Unheard = o.Unheard.Remove(gone.Key) }))).SetItem(gone.Key, gone) };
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
    /// <param name="contested">Whether it said that this machine is out, by the word of one that is out here itself: nothing goes by that, and the person is told.</param>
    public FleetRoll Take(string own, string from, FleetWord word, DateTimeOffset now, out bool contested)
    {
        contested = false;
        var isIn = IsIn(own, from);
        var roll = this;
        foreach (var gone in word.TakenOut.Take(MostTold).Where(g => g.Key != own))
        {
            if (isIn || MayAnswer(own, from, gone.Key))
            {
                roll = roll.Hear(own, from, gone, now);
            }
        }
        // Of this machine itself last: who says so may be out by now.
        if (isIn && word.TakenOut.FirstOrDefault(g => g.Key == own) is { } self && !(roll.Out.GetValueOrDefault(own)?.At >= self.At))
        {
            if (self.Via.Any(k => roll.Out.ContainsKey(k) && !roll.IsIn(own, k)))
            {
                contested = !(roll.Newest(own) > self.At);
                roll = roll.StandBy(own, self.At, now);
            }
            else
            {
                roll = roll.Hear(own, from, self, now);
            }
        }
        return roll.IsIn(own, from) ? roll.TakePairings(own, from, word, now) : roll;
    }

    // This machine was not taken out, whatever others were told: what it was paired with it still is, and says so in a way that counts there too. When the two were paired stays as it was: the other one may be out by now, which is not
    // known here yet.
    private FleetRoll StandBy(string own, DateTimeOffset at, DateTimeOffset now) =>
        at > now + ClocksApart ? this
            : this with { Pairings = Pairings.SetItems(Pairings.Where(p => p.Key.By == own && p.Value.Stands <= at).Select(p => KeyValuePair.Create(p.Key, p.Value with { Stands = at.AddTicks(1) }))) };

    private FleetRoll TakePairings(string own, string from, FleetWord word, DateTimeOffset now)
    {
        var roll = this;
        foreach (var pairing in word.Paired.Take(MostTold))
        {
            var id = (from, pairing.Key);
            var isKnown = roll.Pairings.TryGetValue(id, out var before);
            var paired = new FleetPaired(pairing.At, pairing.Stands is { } stands && stands > pairing.At && stands <= now + ClocksApart ? stands : pairing.At);
            paired = isKnown ? new(paired.At > before.At ? paired.At : before.At, paired.Stands > before.Stands ? paired.Stands : before.Stands) : paired;
            if (pairing.Key == from || pairing.At > now + ClocksApart || !roll.Counts(from, pairing.Key, paired) || isKnown && paired == before)
            {
                continue;
            }
            if (!isKnown && (roll.Out.Count >= MostOut || roll.Pairings.Keys.Count(p => p.By == from) >= MostPairingsOfOne))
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

    private FleetRoll Hear(string own, string from, FleetRemoval gone, DateTimeOffset now)
    {
        var (known, newest, latest) = (Out.GetValueOrDefault(gone.Key), Newest(gone.Key), now + ClocksApart);
        // Told with that date before, which was ahead of the clock then, and it counted. Dated back to a later now each time it would be news each time, and would end what a person paired since.
        if (known?.Ahead.Contains(gone.At) == true && (gone.At > latest || newest is not null))
        {
            return this;
        }
        // Never dated back so far that a pairing which is known here would count again.
        var last = newest > latest ? newest.Value : latest;
        var at = gone.At > last ? last : gone.At;
        if (known?.At >= at || !Knows(gone.Key) && Out.Count >= MostOut)
        {
            return this;
        }
        ImmutableArray<DateTimeOffset> ahead = at < gone.At ? [.. (known?.Ahead ?? []).TakeLast(MostAhead - 1), gone.At] : known?.Ahead ?? [];
        // A pairing of it that is dated later than now this machine dated by a clock that was ahead. It ends as well, as it would outlast each removal until then.
        var roll = this with { Pairings = Pairings.RemoveRange(Pairings.Where(p => EndsAt(gone.Key, p.Key, p.Value) > latest).Select(p => p.Key)) };
        // One that a person took out here, and nobody paired since, is out by that one, whoever says it too.
        if (known is { Via.Length: 0 } && !IsIn(own, gone.Key))
        {
            return roll.Without(known with { At = at, Ahead = ahead });
        }
        ImmutableArray<string> via = [.. gone.Via.TakeLast(MostVia - 1), from];
        // The machines of the fleet are told with every round, and the one where a person did it waits for them. Those that were cut off it may not know.
        return roll.Without(new FleetOut { Key = gone.Key, Name = NameOf(gone.Key) ?? gone.Name, At = at, By = gone.By, Via = via, Ahead = ahead, Unheard = gone.Key == own ? [] : [.. CutOff(own, now).Where(k => k != from && k != gone.Key)] })
            .Lost(own, this, via, now);
    }

    /// <summary>
    /// Whether <paramref name="from"/>, which is not in the fleet here, is heard when it says that <paramref name="subject"/> is out. Of two machines that take each other out nobody here can know which one is still its
    /// person's, so both are out then: <paramref name="subject"/> is one of those that the word came by here on which <paramref name="from"/> went, or the only one that brought such a one in, and nobody paired it again since.
    /// </summary>
    private bool MayAnswer(string own, string from, string subject)
    {
        if (subject == own || IsIn(own, from) || Machines.GetValueOrDefault(from) is not { LostBy.Length: > 0 } gone || !Branch(own, subject).Overlaps(gone.LostBy))
        {
            return false;
        }
        // By a machine that is in without it, and by when that one went here: the dates that come from the one in question say nothing.
        var others = Keys(own, but: subject);
        return !Pairings.Any(p => p.Key.Key == subject && others.Contains(p.Key.By) && p.Value.At > gone.LostAt);
    }

    /// <summary>What this machine says to another one: of its own pairings only to one of the fleet, and of the removals all it knows.</summary>
    /// <param name="address">Where a machine was reached last.</param>
    public FleetWord Word(string own, string called, bool isIn, Func<FleetMachine, string> address) => new()
    {
        Called = isIn ? called : null,
        Paired = isIn ? [.. Pairings.Where(p => p.Key.By == own).OrderBy(p => p.Value.At).Select(p => Machines.GetValueOrDefault(p.Key.Key) is { } m
            ? new FleetPairing { Key = m.Key, Name = m.Name, Host = m.Host, Address = address(m), At = p.Value.At, Stands = p.Value.StandsLonger } : null).OfType<FleetPairing>()] : [],
        TakenOut = [.. Out.Values.OrderBy(o => o.At).Select(o => new FleetRemoval { Key = o.Key, Name = o.Name, At = o.At, By = o.By, Via = [.. o.Via], Ahead = [.. o.Ahead] })],
    };

    /// <summary>The machine <paramref name="from"/> said <paramref name="word"/>: of each removal that it has too, it has heard.</summary>
    public FleetRoll HeardBy(string from, FleetWord word)
    {
        var roll = this;
        foreach (var gone in Out.Values.Where(o => o.Unheard.Contains(from)))
        {
            if (word.TakenOut.Any(t => t.Key == gone.Key && (t.At >= gone.At || t.Ahead.Contains(gone.At))))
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

/// <summary>When a person paired two machines both ways, as one of them says it.</summary>
/// <param name="At">When that was. A removal of the other machine ends it unless it is from before.</param>
/// <param name="Stands">The same date for a removal of the machine that says it. It is later than <paramref name="At"/> where that one stood by its pairings, as others were told falsely that it is out (<see cref="FleetPairing.Stands"/>).</param>
internal readonly record struct FleetPaired(DateTimeOffset At, DateTimeOffset Stands)
{
    /// <summary><see cref="Stands"/> where it says more than <see cref="At"/>.</summary>
    public DateTimeOffset? StandsLonger => Stands > At ? Stands : null;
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

    /// <summary>The dates others told it with that were ahead of the clock here, as they told them. <see cref="At"/> is when each was taken for, and it is no news with any of them again.</summary>
    public ImmutableArray<DateTimeOffset> Ahead { get; init => field = value.IsDefault ? [] : value; } = [];

    /// <summary>The machines that have to hear of it and have not said yet that they know. Those of the fleet are among them where a person did it.</summary>
    public ImmutableArray<string> Unheard { get; init => field = value.IsDefault ? [] : value; } = [];
}
