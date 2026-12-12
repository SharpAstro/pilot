using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A test node's quarter-hour gh line reads GitHub's budget through the reader of the test's, never with gh: one whose test ran across a
/// quarter-hour edge started <c>gh api rate_limit</c> outside Category=Slow, and the process-start guard (#933) failed pilot #1575's merge group
/// (McpNodePerCallTests, two nodes, "gh 2"). The guard fails this test too if the roll starts a process.
/// </summary>
public sealed class GhBudgetReadTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ATestNodesQuarterLineReadsTheBudgetThroughTheTestsReaderAndStartsNoGh()
    {
        await using var node = await NodeHarness.StartAsync(Ct);

        node.App.Services.GetRequiredService<GhBudgetReader>().ShouldBeSameAs(NodeHarness.NoBudgetRead);
        var log = NodeStopReport.Unwrapped(node.App.Services.GetServices<IHostedService>()).OfType<GhCallLog>().ShouldHaveSingleItem();
        await log.RollOnceAsync(Ct);
    }
}
