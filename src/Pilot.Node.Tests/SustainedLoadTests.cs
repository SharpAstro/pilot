using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A load counts as lasting only across sample times (pilot #2136).</summary>
public sealed class SustainedLoadTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    private static TimeSpan Seconds(int seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void TheSpanRunsFromTheFirstSampleOverTheLimitToTheLast()
    {
        var load = new SustainedLoad();

        load.Add(Start, 80, 15).ShouldBe(TimeSpan.Zero);
        load.Add(Start + Seconds(15), 20, 15).ShouldBe(Seconds(15));
        load.Add(Start + Seconds(60), 90, 15).ShouldBe(Seconds(60));
        load.Lasted.ShouldBe(Seconds(60));
    }

    [Theory]
    [InlineData(15d)]
    [InlineData(3d)]
    [InlineData(null)]
    public void ASampleAtOrUnderTheLimitOrNoReadingBeginsAgain(double? quiet)
    {
        var load = new SustainedLoad();
        load.Add(Start, 80, 15);
        load.Add(Start + Seconds(50), 80, 15);

        load.Add(Start + Seconds(55), quiet, 15).ShouldBe(TimeSpan.Zero);
        load.Add(Start + Seconds(60), 80, 15).ShouldBe(TimeSpan.Zero);
        load.Add(Start + Seconds(90), 80, 15).ShouldBe(Seconds(30));
    }

    [Fact]
    public void TheSameSampleReadTwiceAddsNothing()
    {
        var load = new SustainedLoad();

        load.Add(Start, 80, 15);

        load.Add(Start, 80, 15).ShouldBe(TimeSpan.Zero);
        load.Add(Start, 80, 15).ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void ALongTimeWithNoSampleBeginsAgain()
    {
        var load = new SustainedLoad();
        load.Add(Start, 80, 15);

        load.Add(Start + Seconds(45), 80, 15).ShouldBe(Seconds(45));
        load.Add(Start + Seconds(91), 80, 15).ShouldBe(TimeSpan.Zero);
        load.Add(Start + Seconds(106), 80, 15).ShouldBe(Seconds(15));
    }

    [Fact]
    public void ASpanWhoseLastSampleIsLongPastEnds()
    {
        var load = new SustainedLoad();
        load.Add(Start, 80, 15);
        load.Add(Start + Seconds(30), 80, 15);

        load.EndIfStale(Start + Seconds(75));
        load.Lasted.ShouldBe(Seconds(30));

        load.EndIfStale(Start + Seconds(76));
        load.Lasted.ShouldBe(TimeSpan.Zero);
    }

    [Fact]
    public void ASampleFromAClockSetBackBeginsAgain()
    {
        var load = new SustainedLoad();
        load.Add(Start, 80, 15);
        load.Add(Start + Seconds(30), 80, 15);

        load.Add(Start - Seconds(3600), 80, 15).ShouldBe(TimeSpan.Zero);
        load.Add(Start - Seconds(3585), 80, 15).ShouldBe(Seconds(15));
    }

    [Fact]
    public void ClearForgetsTheSpan()
    {
        var load = new SustainedLoad();
        load.Add(Start, 80, 15);
        load.Add(Start + Seconds(30), 80, 15);

        load.Clear();

        load.Lasted.ShouldBe(TimeSpan.Zero);
        load.Add(Start + Seconds(45), 80, 15).ShouldBe(TimeSpan.Zero);
    }
}
