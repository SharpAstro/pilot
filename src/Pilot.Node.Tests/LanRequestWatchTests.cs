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
        // A fresh client opens its own connection, so the Sockets connect events were heard and the part is measured, not "n/a".
        line.ShouldMatch(@"\(connect \d+\.\d s, request \d+\.\d s, answer \d+\.\d s\)");
    }

    private static readonly DateTime T0 = new(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void EachPartIsTheSpanBetweenItsEvents()
    {
        var (watch, lines, _) = Watching(TimeSpan.Zero);
        using (watch)
        {
            Guid request = Guid.NewGuid(), connect = Guid.NewGuid(), headers = Guid.NewGuid();
            watch.Hear("RequestStart", request, Guid.Empty, T0, ["http", "127.0.0.1", 5123, "/api/node", 1, 1, 0]);
            // The connect is an activity nested in the request's: its start names the request as related, its stop only itself.
            watch.Hear("ConnectStart", connect, request, T0.AddSeconds(1), ["InterNetworkV4:16:..."]);
            watch.Hear("ConnectStop", connect, Guid.Empty, T0.AddSeconds(3), []);
            // The headers are sent in a nested activity too.
            watch.Hear("RequestHeadersStart", headers, request, T0.AddSeconds(3.2), []);
            watch.Hear("RequestHeadersStop", headers, Guid.Empty, T0.AddSeconds(4), [200]);
            watch.Hear("RequestStop", request, Guid.Empty, T0.AddSeconds(7.5), [200]);
        }

        // The watch also hears the process's real requests, so only the fed port's line is read.
        lines.Where(l => l.Contains(":5123/")).ShouldHaveSingleItem().ShouldStartWith(
            "test node LAN: 127.0.0.1:5123/api/node took 7.5 s (connect 2.0 s, request 1.0 s, answer 3.5 s); tcp to :5123 ");
    }

    [Fact]
    public void ARequestWithNoConnectSaysSoRatherThanZero()
    {
        var (watch, lines, _) = Watching(TimeSpan.Zero);
        using (watch)
        {
            Guid request = Guid.NewGuid(), headers = Guid.NewGuid();
            watch.Hear("RequestStart", request, Guid.Empty, T0, ["http", "127.0.0.1", 5123, "/api/node", 1, 1, 0]);
            watch.Hear("RequestHeadersStart", headers, request, T0.AddSeconds(0.1), []);
            watch.Hear("RequestHeadersStop", headers, Guid.Empty, T0.AddSeconds(0.5), [200]);
            watch.Hear("RequestStop", request, Guid.Empty, T0.AddSeconds(2), [200]);
        }

        lines.Where(l => l.Contains(":5123/")).ShouldHaveSingleItem().ShouldContain("took 2.0 s (connect n/a, request 0.5 s, answer 1.5 s)");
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
