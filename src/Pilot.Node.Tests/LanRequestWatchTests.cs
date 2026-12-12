using System.Net;
using System.Net.Sockets;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The watch that names a slow LAN request to a test node (pilot #1794); it reads its own writer, so no wall-clock wait.</summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class LanRequestWatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static (LanRequestWatch Watch, List<string> Lines, Func<Task> Next) Watching(TimeSpan threshold)
    {
        var lines = new List<string>();
        TaskCompletionSource<bool> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var watch = new LanRequestWatch
        {
            Threshold = threshold,
            Output = line =>
            {
                lock (lines)
                {
                    lines.Add(line);
                }
                seen.TrySetResult(true);
            }
        };
        return (watch, lines, () => seen.Task.WaitAsync(Ct));
    }

    [Fact]
    public async Task ALanRequestIsNamedWithItsConnectRequestAndAnswer()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        var (watch, lines, next) = Watching(TimeSpan.Zero);
        using (watch)
        {
            using var remote = NodeClient.Remote($"127.0.0.1:{port}");
            await remote.GetNodeAsync(Ct);
            await next();
        }

        string line;
        lock (lines)
        {
            line = lines.ShouldHaveSingleItem();
        }
        line.ShouldContain($"127.0.0.1:{port}/");
        line.ShouldContain("connect ");
        line.ShouldContain("request ");
        line.ShouldContain("answer ");
    }

    [Fact]
    public async Task ARequestOnTheNodesOwnSocketIsNotNamed()
    {
        await using var node = await NodeHarness.StartAsync(Ct);
        var (watch, lines, _) = Watching(TimeSpan.Zero);
        using (watch)
        {
            await node.Client.GetNodeAsync(Ct);
        }

        lock (lines)
        {
            lines.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task AQuickRequestUnderTheThresholdIsNotNamed()
    {
        var port = FreePort();
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: port);
        var (watch, lines, _) = Watching(NodeHarness.SlowPhase);
        using (watch)
        {
            using var remote = NodeClient.Remote($"127.0.0.1:{port}");
            await remote.GetNodeAsync(Ct);
        }

        lock (lines)
        {
            lines.ShouldBeEmpty();
        }
    }
}
