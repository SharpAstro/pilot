using Pilot.Contracts;
using Pilot.TestShared;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// pilot #1250: DesignStore's atomic write renamed its temp file over the target once, and Windows refused it with "Access to the path is
/// denied" while something held the target for a moment (a merge-queue run of PR #1245). Every atomic writer of the node replaces through
/// <see cref="AtomicFile.Replace"/>, which tries again within a deadline. A fake rename stands in for the held target, and a
/// <see cref="SelfAdvancingClock"/> for the clock and the waits (pilot#1790), so none of it waits for real.
/// </summary>
public sealed class AtomicFileTests
{
    [Fact]
    public void ARenameRefusedWhileTheTargetIsHeldIsTriedAgainUntilItGoes()
    {
        var tries = 0;
        var time = new SelfAdvancingClock();
        AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            if (++tries < 3)
            {
                throw tries == 1 ? new UnauthorizedAccessException("Access to the path is denied.") : new IOException("The process cannot access the file because it is being used by another process.");
            }
        }, time: time);

        tries.ShouldBe(3);
        time.Waits.ShouldBe([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)]);
        time.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(30));
    }

    [Fact]
    public void ARefusalThatOutlastsTheDeadlineIsThrown()
    {
        var tries = 0;
        var time = new SelfAdvancingClock();

        Should.Throw<UnauthorizedAccessException>(() => AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            tries++;
            throw new UnauthorizedAccessException("Access to the path is denied.");
        }, TimeSpan.FromMilliseconds(60), time));

        // 0 ms, 10, 30 are inside the 60 ms deadline and are waited out; the refusal at 70 ms is past it and is thrown.
        tries.ShouldBe(4);
        time.Waits.ShouldBe([TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(40)]);
        time.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(70));
    }

    [Fact]
    public void TheBackoffDoublesFromTenMillisecondsAndStaysAtTwoHundredUntilTheDefaultDeadline()
    {
        var tries = 0;
        var time = new SelfAdvancingClock();

        Should.Throw<IOException>(() => AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            tries++;
            throw new IOException("The process cannot access the file because it is being used by another process.");
        }, time: time));

        int[] steps = [10, 20, 40, 80, 160, 200, 200, 200, 200, 200, 200, 200, 200, 200];
        time.Waits.ShouldBe(steps.Select(ms => TimeSpan.FromMilliseconds(ms)));
        tries.ShouldBe(steps.Length + 1);
        // The last wait is the first to end past the 2 s deadline (1910 ms before it, 2110 ms after).
        time.Elapsed.ShouldBe(TimeSpan.FromMilliseconds(2110));
        time.Elapsed.ShouldBeGreaterThanOrEqualTo(AtomicFile.Deadline);
    }

    [Fact]
    public void ATimerCallbackThatFiresAfterReplaceHasReturnedThrowsNothing()
    {
        var tries = 0;
        var time = new LateFiringClock();
        AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            if (++tries < 2)
            {
                throw new IOException("The process cannot access the file because it is being used by another process.");
            }
        }, time: time);

        time.Callbacks.Count.ShouldBe(1);
        // The wait has been disposed by now, as when the system timer fires at the moment WaitOne times out.
        Should.NotThrow(() => time.Callbacks[0]());
    }

    private sealed class LateFiringClock : TimeProvider
    {
        public List<Action> Callbacks { get; } = [];

        public override long GetTimestamp() => 0;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Callbacks.Add(() => callback(state));
            // Fire once now so the wait ends, and keep the callback to fire again after the wait is gone.
            callback(state);
            return new Spent();
        }

        private sealed class Spent : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => false;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Fact]
    public void AMissingSourceIsNoRefusalAndIsThrownAtOnce()
    {
        var tries = 0;

        Should.Throw<FileNotFoundException>(() => AtomicFile.Replace("a.tmp", "a", (_, _) =>
        {
            tries++;
            throw new FileNotFoundException("gone", "a.tmp");
        }));

        tries.ShouldBe(1);
    }

    [Fact]
    public void ARealReplacePutsTheNewTextInPlace()
    {
        var folder = Directory.CreateTempSubdirectory("p2af-").FullName;
        try
        {
            var target = Path.Combine(folder, "design.json");
            File.WriteAllText(target, "old");
            File.WriteAllText(target + ".tmp", "new");

            AtomicFile.Replace(target + ".tmp", target);

            File.ReadAllText(target).ShouldBe("new");
            File.Exists(target + ".tmp").ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
