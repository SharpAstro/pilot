using System.Net;
using System.Net.Sockets;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The timing of a test node's stop (pilot #1794, item 3): with the threshold at zero every part is written, to a writer the test reads.</summary>
public sealed class NodeHarnessStopTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task AStopNamesEachHostedServiceAndTheServer()
    {
        var lines = new List<string>();
        var node = await NodeHarness.StartAsync(Ct);
        node.StopReport.Threshold = TimeSpan.Zero;
        node.StopReport.Writer = line => { lock (lines) { lines.Add(line); } };
        await node.DisposeAsync();

        lines.ShouldContain(l => l.StartsWith("test node: stop of SessionTracker took "));
        lines.ShouldContain(l => l.StartsWith("test node: stop of JobRunner took "));
        lines.ShouldContain(l => l.StartsWith("test node: stop of the web server took ") && l.Contains("no LAN port"));
    }

    [Fact]
    public async Task ALanNodesServerLineNamesTheConnectionsToItsPort()
    {
        var lines = new List<string>();
        var port = FreePort();
        var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        node.StopReport.Threshold = TimeSpan.Zero;
        node.StopReport.Writer = line => { lock (lines) { lines.Add(line); } };
        await node.DisposeAsync();

        lines.ShouldContain(l => l.StartsWith("test node: stop of the web server took ") && l.Contains($"TCP connections to port {port}"));
    }

    [Fact]
    public async Task AStopUnderTheThresholdWritesNothing()
    {
        var lines = new List<string>();
        var node = await NodeHarness.StartAsync(Ct);
        node.StopReport.Threshold = TimeSpan.FromDays(1);
        node.StopReport.Writer = line => { lock (lines) { lines.Add(line); } };
        await node.DisposeAsync();

        lines.ShouldBeEmpty();
    }
}
