using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// #2038, the whole-state bound: after the retention sweeps the snapshot holds only the window's jobs and cards, at a size the window sets and not the history. In memory
/// against a fake clock, no process and no wall-clock wait; the snapshot goes to a temp folder the test removes.
/// </summary>
public sealed class StateBoundTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Window = TimeSpan.FromDays(3);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "p2sb-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class MemoryJournal : INodeJournal
    {
        public NodeHistory Load() => new("stream", null, []);

        public void Append(NodeEvent nodeEvent, ReadOnlyMemory<byte> json)
        {
        }
    }

    // Raises jobs and cards at a steady rate over the days, sweeps, writes the snapshot to its own folder and returns its size with the rows it holds.
    private async Task<(long Bytes, SnapshotEvent Snapshot, int Jobs, int Cards)> Run(string name, int days, int jobs, int cards)
    {
        var folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        var clock = new Clock(Start);
        var state = new NodeState(new MemoryJournal(), clock) { JobRecords = new JobRecords(folder), CardRecords = new CardRecords(folder) };
        var span = TimeSpan.FromDays(days);
        // Jobs and cards interleave in time: whichever is next by its own step goes first.
        int j = 0, c = 0;
        while (j < jobs || c < cards)
        {
            var nextJob = j < jobs ? span * (j + 1) / jobs : TimeSpan.MaxValue;
            var nextCard = c < cards ? span * (c + 1) / cards : TimeSpan.MaxValue;
            if (nextJob <= nextCard)
            {
                j++;
                var at = Start + nextJob;
                clock.Now = at;
                state.PutJob(new JobRow
                {
                    Id = $"j{j}", Command = "dotnet test", Cwd = "/r", State = j % 3000 == 0 ? JobState.Running : JobState.Succeeded, Timeout = TimeSpan.FromMinutes(10),
                    StartedAt = at, EndedAt = j % 3000 == 0 ? null : at.AddMinutes(1), LogPath = Path.Combine(folder, "jobs", $"j{j}.log"),
                });
            }
            else
            {
                c++;
                clock.Now = Start + nextCard;
                var card = state.RaiseCard(CardBin.ForYou, "update", $"node/update/{c}", $"Update {c}");
                if (c % 2500 != 0)
                {
                    state.CloseCard(card.Id, "handled", "cli").ShouldBeTrue();
                }
            }
        }
        clock.Now = Start + span + TimeSpan.FromHours(1);
        await new JobRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct);
        await new CardRetentionSweep(state, clock) { Pause = TimeSpan.Zero, After = () => Window }.SweepAsync(Ct);

        var snapshot = state.Snapshot();
        var path = Path.Combine(folder, FileJournal.SnapshotFile);
        File.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes<NodeEvent>(snapshot, PilotJsonContext.Default.NodeEvent));
        var read = (JsonSerializer.Deserialize(File.ReadAllBytes(path), PilotJsonContext.Default.NodeEvent) as SnapshotEvent).ShouldNotBeNull();
        return (new FileInfo(path).Length, read, read.Jobs.Length, read.Cards.Length);
    }

    // 15,000 jobs and 22,000 cards, most kept as files by the sweeps: over the 5 s of an ordinary test, so it runs with the slow ones.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task TheSnapshotHoldsOnlyTheWindowsRowsAtASizeTheWindowSetsNotTheHistory()
    {
        var (bytes, snapshot, jobs, cards) = await Run("long", days: 60, jobs: 15_000, cards: 22_000);

        // The window is 3 of 60 days: about a twentieth of the rows, plus the few still running or open.
        var now = Start + TimeSpan.FromDays(60) + TimeSpan.FromHours(1);
        snapshot.Jobs.ShouldAllBe(j => j.State == JobState.Running || (j.EndedAt ?? j.StartedAt) > now - Window);
        snapshot.Cards.ShouldAllBe(c => c.State == CardState.Open || (c.ClosedAt ?? c.At) > now - Window);
        jobs.ShouldBeInRange(700, 850);
        cards.ShouldBeInRange(1_000, 1_300);

        // The same rate over a third of the history leaves the same window, so the same rows and about the same bytes.
        var (shortBytes, _, shortJobs, shortCards) = await Run("short", days: 20, jobs: 5_000, cards: 7_333);
        shortJobs.ShouldBeInRange(jobs - 100, jobs + 100);
        shortCards.ShouldBeInRange(cards - 150, cards + 150);
        ((double)bytes / shortBytes).ShouldBeInRange(0.8, 1.25);

        // And far below what the whole history would take.
        bytes.ShouldBeLessThan(2_000_000);
    }
}
