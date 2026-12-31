using System.Globalization;
using System.Text;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2038: the spend ledger holds only the window's messages in memory (older ones stay in spend.jsonl), yet every query answers what a naive count
/// over the whole history answers, fed live and loaded from a file alike. 200,000 messages over 58 days of fake time, in memory and with no wall clock.
/// </summary>
public sealed class SpendLedgerBoundTests
{
    private const int Count = 200_000;
    private const int Sessions = 3_000;
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(25);
    private static readonly DateTimeOffset Began = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);

    private sealed record Message(int Index, string Session, string? Flight, string? Leg, string Role, int Round, string Name, string Model, string Effort, DateTimeOffset At, MessageUsage First, MessageUsage Final)
    {
        public string Id => "m" + Index.ToString(CultureInfo.InvariantCulture);

        public SpendEntry Entry => new(Session, Name, Flight, Leg, Role, Model, Effort, Round, Final, At);
    }

    private static readonly string[] Roles = ["worker", "reviewer", "planner", "fixer"];

    // A session keeps one flight, leg, role and round, as a real one does; the sessions are spread over the whole period, so each outlives the window.
    private static Message[] Generate()
    {
        var all = new Message[Count];
        for (var i = 0; i < Count; i++)
        {
            var s = i % Sessions;
            var flight = s % 11 == 0 ? null : "PIL" + (s % 10).ToString(CultureInfo.InvariantCulture);
            var leg = flight is null ? null : "leg" + (s % 3).ToString(CultureInfo.InvariantCulture);
            var first = new MessageUsage(i % 13, i % 7, i % 1000, i % 97 + 1);
            // The one that grew is fed again three messages later, so the last three never do.
            var final = i % 7 == 0 && i + 3 < Count ? new MessageUsage(first.Input, first.CacheCreation, first.CacheRead, first.Output + 40) : first;
            all[i] = new Message(i, "s" + s.ToString(CultureInfo.InvariantCulture), flight, leg, Roles[s % 4], s % 3, "n" + s.ToString(CultureInfo.InvariantCulture),
                s % 2 == 0 ? "claude-sonnet-5-5" : "claude-opus-5-5", s % 5 == 0 ? "high" : "low", Began + Step * i, first, final);
        }
        return all;
    }

    // The order the lines come: a message, and three messages later the one that grew while streaming, again.
    private static IEnumerable<(Message Message, MessageUsage Usage)> Lines(Message[] all)
    {
        for (var i = 0; i < all.Length; i++)
        {
            yield return (all[i], all[i].First);
            if (i >= 3 && (i - 3) % 7 == 0)
            {
                yield return (all[i - 3], all[i - 3].Final);
            }
        }
    }

    private static WasteMark[] Marks(Message[] all)
    {
        var end = all[^1].At;
        var marks = new List<WasteMark>();
        for (var s = 0; s < Sessions; s += 17)
        {
            marks.Add(new WasteMark(WasteKinds.NoResult, null, null, null, "s" + s.ToString(CultureInfo.InvariantCulture), 0, "ended without a commit", end.AddDays(-1)));
        }
        foreach (var flight in Enumerable.Range(0, 10))
        {
            foreach (var round in Enumerable.Range(1, 2))
            {
                foreach (var leg in Enumerable.Range(0, 3))
                {
                    marks.Add(new WasteMark(WasteKinds.Round, "PIL" + flight.ToString(CultureInfo.InvariantCulture), "leg" + leg.ToString(CultureInfo.InvariantCulture), null, null, round,
                        round == 1 ? WasteReasons.Findings : WasteReasons.Nits, end.AddDays(-3)));
                }
            }
        }
        marks.Add(new WasteMark(WasteKinds.Replanned, "PIL3", null, null, null, 0, "replanned", end));
        return [.. marks];
    }

    private static SpendMessage Spend(Message m, MessageUsage usage) => new(m.Id, usage, m.At, m.Model, m.Effort);

    private static string Line(Message m, MessageUsage u)
    {
        var text = new StringBuilder("{");
        text.Append(CultureInfo.InvariantCulture, $"\"id\":\"{m.Id}\",\"session\":\"{m.Session}\",\"name\":\"{m.Name}\",");
        if (m.Flight is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"\"flight\":\"{m.Flight}\",\"leg\":\"{m.Leg}\",");
        }
        text.Append(CultureInfo.InvariantCulture, $"\"role\":\"{m.Role}\",\"model\":\"{m.Model}\",\"effort\":\"{m.Effort}\",\"round\":{m.Round},");
        text.Append(CultureInfo.InvariantCulture, $"\"input\":{u.Input},\"output\":{u.Output},\"cacheRead\":{u.CacheRead},\"cacheWrite\":{u.CacheCreation},\"at\":\"{m.At.ToString("O", CultureInfo.InvariantCulture)}\"}}");
        return text.ToString();
    }

    private static string MarkLine(WasteMark m)
    {
        var text = new StringBuilder("{");
        text.Append(CultureInfo.InvariantCulture, $"\"mark\":\"{m.Kind}\",");
        if (m.Flight is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"\"flight\":\"{m.Flight}\",");
        }
        if (m.Leg is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"\"leg\":\"{m.Leg}\",");
        }
        if (m.Session is not null)
        {
            text.Append(CultureInfo.InvariantCulture, $"\"session\":\"{m.Session}\",");
        }
        text.Append(CultureInfo.InvariantCulture, $"\"round\":{m.Round},\"reason\":\"{m.Reason}\",\"at\":\"{m.At.ToString("O", CultureInfo.InvariantCulture)}\"}}");
        return text.ToString();
    }

    [Fact]
    public void ALedgerFedLiveHoldsTheWindowAndAnswersWhatAFullCountAnswers()
    {
        var all = Generate();
        var marks = Marks(all);
        var time = new ManualTime(all[0].At);
        var ledger = new SpendLedger(null, time);
        var fed = 0;
        foreach (var (message, usage) in Lines(all))
        {
            if (message.At > time.GetUtcNow())
            {
                time.Advance(message.At - time.GetUtcNow());
            }
            ledger.Record(message.Session, message.Name, new SessionRoleInfo(SessionRole.Worker, message.Flight, message.Leg, null), message.Role, message.Round, [Spend(message, usage)], message.At);
            if (++fed % 1000 == 0)
            {
                ledger.Held.ShouldBeLessThanOrEqualTo(InWindow(all, time.GetUtcNow() - SpendLedger.Window - SpendLedger.PruneEvery, time.GetUtcNow()));
            }
        }
        foreach (var mark in marks)
        {
            ledger.Mark(mark);
        }

        ledger.Held.ShouldBeLessThanOrEqualTo(InWindow(all, time.GetUtcNow() - SpendLedger.Window - SpendLedger.PruneEvery, time.GetUtcNow()));
        ledger.Held.ShouldBeLessThan(Count / 4);
        AssertSmall(ledger);
        AssertAnswersLikeAFullCount(ledger, all, marks, time.GetUtcNow());
    }

    [Fact]
    public void ALedgerLoadedFromItsFileHoldsTheWindowAndAnswersWhatAFullCountAnswers()
    {
        var all = Generate();
        var marks = Marks(all);
        var text = new StringBuilder();
        foreach (var (message, usage) in Lines(all))
        {
            text.Append(Line(message, usage)).Append('\n');
        }
        foreach (var mark in marks)
        {
            text.Append(MarkLine(mark)).Append('\n');
        }
        var folder = Path.Combine(Path.GetTempPath(), "pilot-spend-bound-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            var file = SpendLedger.FileIn(folder);
            File.WriteAllText(file, text.ToString());
            var now = all[^1].At;

            var ledger = new SpendLedger(file, new ManualTime(now));

            ledger.Held.ShouldBeLessThanOrEqualTo(InWindow(all, now - SpendLedger.Window, now));
            AssertSmall(ledger);
            AssertAnswersLikeAFullCount(ledger, all, marks, now);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // A held message costs its key, its usage and its time: what it shares with its session's others is held once, and there is no more than half as much room again.
    private static void AssertSmall(SpendLedger ledger)
    {
        var (origins, room) = ledger.Footprint;
        origins.ShouldBeLessThanOrEqualTo(Sessions);
        room.ShouldBeLessThanOrEqualTo(ledger.Held + ledger.Held / 2);
        System.Runtime.CompilerServices.Unsafe.SizeOf<SpendKey>().ShouldBe(16);
        System.Runtime.CompilerServices.Unsafe.SizeOf<SpendHeld>().ShouldBe(32);
    }

    [Fact]
    public void AMessageGivenAgainIsKnownByItsIdAndOneThatGrewReplacesIt()
    {
        var time = new ManualTime(Began);
        var ledger = new SpendLedger(null, time);
        var role = new SessionRoleInfo(SessionRole.Worker, "PIL1", "a", null);
        bool Give(string id, long output) => ledger.Record("s1", "n", role, "worker", 0, [new SpendMessage(id, new MessageUsage(0, 0, 0, output), Began, "claude-opus-5-5", "high")], Began);

        Give("msg_1", 10).ShouldBeTrue();
        Give("msg_1", 10).ShouldBeFalse();
        Give("msg_1", 30).ShouldBeTrue();
        Give("msg_2", 5).ShouldBeTrue();

        ledger.Held.ShouldBe(2);
        ledger.Footprint.Origins.ShouldBe(1);
        ledger.Find("msg_1").ShouldNotBeNull().Tokens.ShouldBe(30);
        ledger.Find("msg_3").ShouldBeNull();
        ledger.Sessions().ShouldHaveSingleItem().Tokens.ShouldBe(35);
        ledger.Since(Began, "s").Count.ShouldBe(2);
        ledger.Since(Began, "t").ShouldBeEmpty();

        // More than the held count has room for: held as the most that fits, and still known when it is given again.
        Give("msg_4", long.MaxValue / 200).ShouldBeTrue();
        Give("msg_4", long.MaxValue / 200).ShouldBeFalse();
        ledger.Find("msg_4").ShouldNotBeNull().Tokens.ShouldBe(uint.MaxValue);
    }

    [Fact]
    public void AWeekOfMessagesThatLeftTheWindowGivesItsRoomBack()
    {
        var time = new ManualTime(Began);
        var ledger = new SpendLedger(null, time);
        var role = new SessionRoleInfo(SessionRole.Worker, "PIL1", "a", null);
        void Give(string prefix, int count) => ledger.Record("s1", "n", role, "worker", 0,
            Enumerable.Range(0, count).Select(i => new SpendMessage(prefix + i.ToString(CultureInfo.InvariantCulture), new MessageUsage(1, 0, 0, 1), time.GetUtcNow(), null, null)), time.GetUtcNow());
        Give("busy", 20_000);
        ledger.Footprint.Room.ShouldBeGreaterThanOrEqualTo(20_000);

        time.Advance(SpendLedger.Window + SpendLedger.PruneEvery);
        Give("quiet", 10);

        ledger.Held.ShouldBe(10);
        ledger.Footprint.Room.ShouldBeLessThan(4096);
    }

    private static int InWindow(Message[] all, DateTimeOffset from, DateTimeOffset to) => all.Count(m => m.At >= from && m.At <= to);

    private static void AssertAnswersLikeAFullCount(SpendLedger ledger, Message[] all, WasteMark[] marks, DateTimeOffset now)
    {
        var entries = all.Select(m => m.Entry).ToArray();

        foreach (var window in SpendWindows.Names)
        {
            var report = ledger.Report(window, now, TimeZoneInfo.Utc, null).ShouldNotBeNull();
            var (from, to, _) = SpendWindows.Resolve(window, now, TimeZoneInfo.Utc, null).ShouldNotBeNull();
            var inside = entries.Where(e => e.At >= from && e.At < to).ToArray();
            report.Messages.ShouldBe(inside.Length, window);
            report.Tokens.ShouldBe(inside.Sum(e => e.Tokens), window);
            report.Weighted.ShouldBe(inside.Sum(e => e.Usage.WeightedTwentieths) / 20, window);
            Rows(report.Flights).ShouldBe(Naive(inside, e => e.Flight ?? "-"), window);
            Rows(report.Roles).ShouldBe(Naive(inside, e => e.Role), window);

            AssertWaste(ledger, entries, marks, window, now, from, to);
        }

        var week = SpendWindows.Resolve("week", now, TimeZoneInfo.Utc, null).ShouldNotBeNull();
        var inWeek = entries.Where(e => e.At >= week.From && e.At < week.To).ToArray();
        var total = inWeek.Sum(e => e.Usage.WeightedTwentieths);
        foreach (var flight in Enumerable.Range(0, 10).Select(f => "PIL" + f.ToString(CultureInfo.InvariantCulture)))
        {
            foreach (var leg in Enumerable.Range(0, 3).Select(l => "leg" + l.ToString(CultureInfo.InvariantCulture)))
            {
                var mine = inWeek.Where(e => e.Flight == flight && e.Leg == leg).ToArray();
                var spent = ledger.LegInWeek(flight.ToLowerInvariant(), leg, now, null);
                if (mine.Length == 0)
                {
                    spent.ShouldBeNull();
                    continue;
                }
                var latest = mine.OrderBy(e => e.At).Last();
                var got = spent.ShouldNotBeNull();
                got.Tokens.ShouldBe(mine.Sum(e => e.Tokens));
                got.Share.ShouldBe(mine.Sum(e => e.Usage.WeightedTwentieths) * 100.0 / total, 1e-9);
                got.Model.ShouldBe(latest.Model);
                got.Effort.ShouldBe(latest.Effort);
            }
        }

        var byFlight = ledger.TokensByFlight();
        var expected = entries.Where(e => e.Flight is not null).GroupBy(e => e.Flight ?? "", StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Sum(e => e.Tokens), StringComparer.OrdinalIgnoreCase);
        byFlight.Count.ShouldBe(expected.Count);
        foreach (var (flight, tokens) in expected)
        {
            byFlight[flight].ShouldBe(tokens);
            AssertFlight(ledger.FlightReport(flight.ToLowerInvariant(), now).ShouldNotBeNull(), entries.Where(e => e.Flight == flight).ToArray(), now);
        }
        ledger.FlightReport("NOPE1", now).ShouldBeNull();

        var sessions = ledger.Sessions().ToDictionary(s => s.Session);
        sessions.Count.ShouldBe(Sessions);
        foreach (var group in entries.GroupBy(e => e.Session))
        {
            var sum = sessions[group.Key];
            sum.Tokens.ShouldBe(group.Sum(e => e.Tokens));
            sum.Twentieths.ShouldBe(group.Sum(e => e.Usage.WeightedTwentieths));
            sum.FirstAt.ShouldBe(group.Min(e => e.At));
            sum.LastAt.ShouldBe(group.Max(e => e.At));
        }
    }

    private static void AssertFlight(SpendFlightReport report, SpendEntry[] mine, DateTimeOffset now)
    {
        report.Flight.ShouldBe(mine[0].Flight);
        report.From.ShouldBe(mine.Min(e => e.At));
        report.To.ShouldBe(now);
        report.Messages.ShouldBe(mine.Length);
        report.Tokens.ShouldBe(mine.Sum(e => e.Tokens));
        report.Weighted.ShouldBe(mine.Sum(e => e.Usage.WeightedTwentieths) / 20);
        var legs = mine.GroupBy(e => e.Leg ?? "-").OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        report.Legs.OrderBy(l => l.Leg, StringComparer.Ordinal).Select(l => l.Leg).ShouldBe(legs.Select(g => g.Key));
        foreach (var leg in legs)
        {
            var row = report.Legs.Single(l => l.Leg == leg.Key);
            row.Messages.ShouldBe(leg.Count());
            row.Tokens.ShouldBe(leg.Sum(e => e.Tokens));
            row.Weighted.ShouldBe(leg.Sum(e => e.Usage.WeightedTwentieths) / 20);
            row.Rounds.Select(r => (r.Round, r.Messages, r.Tokens, r.Weighted)).ToArray().ShouldBe(
                [.. leg.GroupBy(e => e.Round).OrderBy(r => r.Key).Select(r => (r.Key, r.LongCount(), r.Sum(e => e.Tokens), r.Sum(e => e.Usage.WeightedTwentieths) / 20))]);
        }
    }

    private static (string Key, long Messages, long Tokens, long Weighted)[] Rows(IEnumerable<SpendRow> rows) =>
        [.. rows.Select(r => (r.Key, r.Messages, r.Tokens, r.Weighted)).OrderBy(r => r.Key, StringComparer.Ordinal)];

    private static (string Key, long Messages, long Tokens, long Weighted)[] Naive(SpendEntry[] inside, Func<SpendEntry, string> key) =>
        [.. inside.GroupBy(key, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, g.LongCount(), g.Sum(e => e.Tokens), g.Sum(e => e.Usage.WeightedTwentieths) / 20))];

    private static void AssertWaste(SpendLedger ledger, SpendEntry[] entries, WasteMark[] marks, string window, DateTimeOffset now, DateTimeOffset from, DateTimeOffset to)
    {
        var waste = ledger.Waste(window, now, TimeZoneInfo.Utc, null).ShouldNotBeNull();
        var classified = SpendWaste.Classify(entries, marks).Where(w => w.Entry.At >= from && w.Entry.At < to).ToArray();
        waste.WindowWeighted.ShouldBe(entries.Where(e => e.At >= from && e.At < to).Sum(e => e.Usage.WeightedTwentieths) / 20, window);
        waste.WasteTokens.ShouldBe(classified.Sum(w => w.Entry.Tokens), window);
        waste.WasteWeighted.ShouldBe(classified.Sum(w => w.Entry.Usage.WeightedTwentieths) / 20, window);
        waste.Rows.Select(r => (r.Kind, r.Reason, r.Flight, r.Leg, r.Role, r.Model, r.Messages, r.Tokens)).OrderBy(r => r.ToString(), StringComparer.Ordinal).ShouldBe(
            classified.GroupBy(w => (w.Kind, w.Reason, w.Entry.Flight, w.Entry.Leg, w.Entry.Role, w.Entry.Model))
                .Select(g => (g.Key.Kind, g.Key.Reason, g.Key.Flight, g.Key.Leg, g.Key.Role, g.Key.Model, g.LongCount(), g.Sum(w => w.Entry.Tokens)))
                .OrderBy(r => r.ToString(), StringComparer.Ordinal), window);
    }
}
