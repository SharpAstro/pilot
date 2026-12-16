using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Gui.Tests;

/// <summary>PIL1780: queued flights with the same reason on the same node form one group, and pilot status says the reason once. In memory, fixed times.</summary>
public sealed class QueuedGroupTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;

    private const string Gate71 = "held, at the latest until 10:50: the 5-hour window is 71 % spent (the limit is 100 %), so no new worker starts until it has room";
    private const string Gate98 = "held, at the latest until 10:50: the 5-hour window is 98 % spent (the limit is 100 %), so no new worker starts until it has room";

    private static QueuedFlight Q(string code, string why, DateTimeOffset? asked = null, IssuePriority? level = null, bool fromField = false) =>
        new(code, $"Title of {code}", why, false, T0, level, fromField, asked);

    private static FlightRow Flight(string code, int i) => new()
    {
        Code = code, Repo = "pilot", RepoPath = "/r/pilot", Issue = 1000 + i, Title = $"Title of {code}", Branch = $"flight/{code.ToLowerInvariant()}",
        Worktree = $"/w/{code}", Base = "origin/main", State = FlightState.Flying, CreatedAt = T0.AddMinutes(i),
    };

    private static LegRow Leg(string flight, string why) => new() { Flight = flight, Name = "leg", Order = 1, Goal = "g", DoneWhen = "d", State = LegState.Planned, Queued = why };

    private static SnapshotEvent Snapshot(params (string Code, string Why)[] queued) => new()
    {
        Seq = 1, At = T0.AddMinutes(5), Stream = "s", Sessions = [], Notes = [],
        Flights = [.. queued.Select((q, i) => Flight(q.Code, i))], Legs = [.. queued.Select(q => Leg(q.Code, q.Why))],
    };

    private static readonly string[] Five = ["PDF558", "PDF559", "PDF320", "PDF321", "PDF596"];
    private static readonly string[] Four = ["PIL1768", "TIA2710", "PIL1774", "PIL1778"];

    [Fact]
    public void TheSameReasonFormsOneGroupInAdmissionOrder()
    {
        var groups = QueuedGroup.Of([.. Five.Select(c => Q(c, Gate71))]);
        var group = groups.ShouldHaveSingleItem();
        group.Why.ShouldBe(Gate71);
        group.Members.Select(m => m.Code).ShouldBe(Five);
    }

    [Fact]
    public void ThePercentInTheStartGatesReasonSplitsTheGroups()
    {
        var groups = QueuedGroup.Of([.. Five.Select(c => Q(c, Gate71)), .. Four.Select(c => Q(c, Gate98))]);
        groups.Length.ShouldBe(2);
        groups[0].Members.Length.ShouldBe(5);
        groups[1].Members.Select(m => m.Code).ShouldBe(Four);
    }

    [Fact]
    public void TheSameTextOnTwoNodesFormsTwoGroups()
    {
        var items = new[] { ("SE1", Q("A1", Gate71)), ("DE1", Q("B1", Gate71)), ("SE1", Q("A2", Gate71)) };
        var groups = QueuedGroup.Of(items, i => i.Item1, i => i.Item2);
        groups.Length.ShouldBe(2);
        groups[0].Node.ShouldBe("SE1");
        groups[0].Members.Select(m => m.Item2.Code).ShouldBe(["A1", "A2"]);
        groups[1].Node.ShouldBe("DE1");
    }

    [Fact]
    public void OneReasonAskedAtTwoTimesIsOneGroupWithTheNewestAsOf()
    {
        var older = T0.AddMinutes(1);
        var newer = T0.AddMinutes(3);
        var group = QueuedGroup.Of([Q("A1", Gate71, newer), Q("A2", Gate71, older)]).ShouldHaveSingleItem();
        group.AskedAt.ShouldBe(newer);
        group.AsOf(Utc, T0.AddMinutes(4)).ShouldBe(FlightPhases.AsOfNote(newer, Utc, T0.AddMinutes(4)));
        group.AsOf(Utc, T0.AddMinutes(4)).ShouldBe("as of 09:03");
    }

    [Fact]
    public void AGroupOfOneIsKeptAndSaysNoCount()
    {
        var group = QueuedGroup.Of([Q("A1", Gate71), Q("B1", Gate98)]);
        group.ShouldAllBe(g => g.Members.Length == 1);
        var lines = PilotCommand.AdmissionLines(Snapshot(("A1", Gate71), ("B1", Gate98)), Utc, T0.AddMinutes(5)).ToArray();
        lines.ShouldAllBe(l => !l.StartsWith("waiting ("));
        lines.Count(l => l.StartsWith("waiting  ")).ShouldBe(2);
    }

    [Fact]
    public void APriorityMarkedMemberKeepsItsMark()
    {
        var group = QueuedGroup.Of([Q("A1", Gate71, level: IssuePriority.Urgent, fromField: true), Q("A2", Gate71)]).ShouldHaveSingleItem();
        group.Members[0].MarkName().ShouldBe("urgent");
        group.Members[1].MarkName().ShouldBeNull();
    }

    [Fact]
    public void TheStatusExamplesAreRenderedForTheIssuesNineFlightsAndAMixedQueue()
    {
        var nine = Snapshot([.. Five.Select(c => (c, Gate71)), .. Four.Select(c => (c, Gate98))]);
        const string Opus = "waiting for an Opus slot: 3 of 3 flying";
        const string Wait = "waiting for connected flight PIL1700 to land";
        var mixed = Snapshot(("PIL1768", Gate71), ("PIL1774", Gate71), ("TIA2710", Opus), ("PIL1778", Wait));
        var now = T0.AddMinutes(5);
        var text = new System.Text.StringBuilder();
        foreach (var (name, snapshot) in new[] { ("The issue's nine flights in two groups", nine), ("A mixed queue (one group of two, two of one)", mixed) })
        {
            text.AppendLine(name).AppendLine().AppendLine("pilot status:").AppendLine("```");
            foreach (var line in PilotCommand.AdmissionLines(snapshot, Utc, now))
            {
                text.AppendLine(line);
            }
            text.AppendLine("```").AppendLine().AppendLine("markdown status:").AppendLine("```");
            var markdown = StatusMarkdown.Build(snapshot, now: now, zone: Utc);
            text.AppendLine(string.Join('\n', markdown.Split('\n').Where(l => l.TrimStart().StartsWith("- ") || l.StartsWith("  ")).Where(l => l.Contains("waiting") || l.StartsWith("  "))));
            text.AppendLine("```").AppendLine();
        }
        PilotCommand.AdmissionLines(nine, Utc, now).Count(l => l.StartsWith("waiting (")).ShouldBe(2);
        PilotCommand.AdmissionLines(mixed, Utc, now).Count(l => l.StartsWith("waiting (")).ShouldBe(1);
        if (Environment.GetEnvironmentVariable("PILOT_JOB_ARTIFACTS") is { Length: > 0 } dir)
        {
            File.WriteAllText(Path.Combine(dir, "status-examples.txt"), text.ToString());
        }
    }
}
