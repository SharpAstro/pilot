using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>#1889: the node's own steady tick arriving late is the time the machine slept; the spans are kept and survive a restart.</summary>
public sealed class SleepClockTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);

    private sealed class Fixed(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static (NodeState State, TimeProvider Time, SleepClock Clock) Make()
    {
        var time = new Fixed(T0);
        var state = new NodeState(new InMemoryJournal(), time);
        return (state, time, new SleepClock(state, time));
    }

    [Fact]
    public void AJumpOfTwoHoursRecordsOneSpanFromTheLastLookPlusATick()
    {
        var (state, _, clock) = Make();
        clock.Observe(T0);
        clock.Observe(T0.AddHours(2));

        var span = state.Slept().ShouldHaveSingleItem();
        span.ShouldBe(new SleptSpan(T0 + clock.Tick, T0.AddHours(2)));
        state.SleptBetween(T0, T0.AddHours(3)).ShouldBe(TimeSpan.FromHours(2) - clock.Tick);
    }

    [Fact]
    public void ATickTwentySecondsLateRecordsNone()
    {
        var (state, _, clock) = Make();
        clock.Observe(T0);
        clock.Observe(T0.AddSeconds(35));
        clock.Observe(T0.AddSeconds(35) + clock.Tick + TimeSpan.FromSeconds(20));

        state.Slept().ShouldBeEmpty();
    }

    [Fact]
    public void TheFirstLookAfterAStartRecordsNothingWhateverTheClockSays()
    {
        var (state, _, clock) = Make();
        clock.Observe(T0.AddDays(3));

        state.Slept().ShouldBeEmpty();
        clock.Observe(T0.AddDays(3).AddSeconds(15));
        state.Slept().ShouldBeEmpty();
    }

    [Fact]
    public void ASpanIsRecordedOnceWhoeverLooksFirst()
    {
        var (state, _, clock) = Make();
        clock.Observe(T0);
        clock.Observe(T0.AddHours(1));
        clock.Observe(T0.AddHours(1));

        state.Slept().Length.ShouldBe(1);
    }

    [Fact]
    public void SleptBetweenSumsEachSpansOverlapWithTheWindow()
    {
        var (state, _, _) = Make();
        state.PutSlept(new SleptSpan(T0.AddHours(1), T0.AddHours(2)));
        state.PutSlept(new SleptSpan(T0.AddHours(4), T0.AddHours(6)));

        state.SleptBetween(T0, T0.AddHours(10)).ShouldBe(TimeSpan.FromHours(3));
        state.SleptBetween(T0.AddMinutes(90), T0.AddHours(5)).ShouldBe(TimeSpan.FromMinutes(30) + TimeSpan.FromHours(1));
        state.SleptBetween(T0.AddHours(2), T0.AddHours(4)).ShouldBe(TimeSpan.Zero);
        state.Slept().Select(s => s.From).ShouldBe([T0.AddHours(1), T0.AddHours(4)]);
    }

    [Fact]
    public void TheSpansSurviveARestartThroughTheFileAndOnesOlderThanFourteenDaysAreDropped()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var path = SleepSpansFile.FileIn(folder);
            var (first, time, _) = Make();
            first.KeepSleptIn(new SleepSpansFile(path));
            first.PutSlept(new SleptSpan(T0.AddHours(-3), T0.AddHours(-1)));
            first.PutSlept(new SleptSpan(T0.AddDays(-20), T0.AddDays(-20).AddHours(2)));
            first.Slept().ShouldHaveSingleItem("the span past fourteen days is dropped when another is put");

            var second = new NodeState(new InMemoryJournal(), time);
            second.KeepSleptIn(new SleepSpansFile(path));

            second.Slept().ShouldBe(first.Slept());
            File.Exists(path).ShouldBeTrue();
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void ABrokenFileReadsAsNoSpans()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2s-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(SleepSpansFile.FileIn(folder), "{ not json");

            new SleepSpansFile(SleepSpansFile.FileIn(folder)).Read().ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
