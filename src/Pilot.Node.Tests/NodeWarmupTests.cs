using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The node warm-up (pilot #2010): its line and that it finished before a test ran.</summary>
public sealed class NodeWarmupTests(NodeWarmup warmup)
{
    [Fact]
    public void TheLineNamesEachPhaseAndTheProcessReadings()
    {
        var phases = new List<(string, TimeSpan)>
        {
            ("start", TimeSpan.FromSeconds(3.2)), ("command", TimeSpan.FromSeconds(0.5)), ("PR look", TimeSpan.FromSeconds(0.1)), ("stop", TimeSpan.FromSeconds(0.3)),
        };
        var readings = new WarmupReadings(TimeSpan.FromSeconds(4.0), TimeSpan.FromSeconds(3.0), 9100, TimeSpan.FromSeconds(2.5), 88);

        NodeWarmup.Line(phases, readings).ShouldBe(
            "node warm-up: 4.0 s (start 3.2 s, command 0.5 s, PR look 0.1 s, stop 0.3 s); process CPU 3.0 s (0.75 cores), JIT 9,100 methods in 2.5 s, 88 assemblies loaded");
    }

    [Fact]
    public void TheWarmUpHadFinishedBeforeThisTestRan()
    {
        warmup.Result.ShouldNotBeNull();
        warmup.Result.ShouldStartWith("node warm-up:");
        warmup.Succeeded.ShouldBeTrue(warmup.Result);
    }
}
