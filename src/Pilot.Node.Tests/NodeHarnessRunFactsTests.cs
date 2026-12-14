using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A node a test builds begins its run record with the facts the harness gives, never its test host's job (pilot #1840).</summary>
public sealed class NodeHarnessRunFactsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AHarnessNodeBeginsItsRecordWithTheHarnessFactsAndNoJob()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        var own = NodeExitRecord.For(node.Options.DataFolder).Own.ShouldNotBeNull();

        own.StartedHow.ShouldBe(NodeHarness.RunFactsStartedHow);
        own.Job.ShouldBeNull();
        node.State.Cards().ShouldNotContain(c => c.Kind == NodeLifecycleLog.JobKind);
    }
}
