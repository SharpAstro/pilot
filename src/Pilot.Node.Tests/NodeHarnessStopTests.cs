using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

    private sealed class Recorder : IHostedLifecycleService
    {
        public List<string> Calls { get; } = [];
        public Task StartingAsync(CancellationToken c) { Calls.Add("starting"); return Task.CompletedTask; }
        public Task StartAsync(CancellationToken c) { Calls.Add("start"); return Task.CompletedTask; }
        public Task StartedAsync(CancellationToken c) { Calls.Add("started"); return Task.CompletedTask; }
        public Task StoppingAsync(CancellationToken c) { Calls.Add("stopping"); return Task.CompletedTask; }
        public Task StopAsync(CancellationToken c) { Calls.Add("stop"); return Task.CompletedTask; }
        public Task StoppedAsync(CancellationToken c) { Calls.Add("stopped"); return Task.CompletedTask; }
    }

    /// <summary>A clock a test moves; its timestamps tick in nanoseconds so elapsed time reads exactly.</summary>
    private sealed class StepClock : TimeProvider
    {
        private long _nanos;
        public override long TimestampFrequency => 1_000_000_000;
        public override long GetTimestamp() => Interlocked.Read(ref _nanos);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _nanos, by.Ticks * 100);
    }

    /// <summary>A service that "takes" a span of the fake clock to stop; no real time passes.</summary>
    private sealed class Slow(StepClock time, TimeSpan takes) : IHostedService
    {
        public Task StartAsync(CancellationToken c) => Task.CompletedTask;
        public Task StopAsync(CancellationToken c) { time.Advance(takes); return Task.CompletedTask; }
    }

    [Fact]
    public async Task TheWrapperForwardsTheLifecycleHooksOfAService()
    {
        var recorder = new Recorder();
        var services = new ServiceCollection();
        services.AddSingleton<IHostedService>(recorder);
        new NodeStopReport().Wrap(services);
        await using var provider = services.BuildServiceProvider();
        var wrapped = provider.GetServices<IHostedService>().ShouldHaveSingleItem().ShouldBeAssignableTo<IHostedLifecycleService>().ShouldNotBeNull();

        await wrapped.StartingAsync(Ct);
        await wrapped.StartAsync(Ct);
        await wrapped.StartedAsync(Ct);
        await wrapped.StoppingAsync(Ct);
        await wrapped.StopAsync(Ct);
        await wrapped.StoppedAsync(Ct);

        recorder.Calls.ShouldBe(["starting", "start", "started", "stopping", "stop", "stopped"]);
    }

    [Fact]
    public async Task TheServersPartIsTheStopLessTheServicesAndEachServiceKeepsItsOwn()
    {
        var time = new StepClock();
        var lines = new List<string>();
        var report = new NodeStopReport { Time = time, Threshold = TimeSpan.FromSeconds(1), Writer = lines.Add };
        var services = new ServiceCollection();
        services.AddSingleton<IHostedService>(new Slow(time, TimeSpan.FromSeconds(2)));
        report.Wrap(services);
        await using var provider = services.BuildServiceProvider();
        var service = provider.GetServices<IHostedService>().Single();

        report.StopBegins();
        time.Advance(TimeSpan.FromSeconds(3)); // the web server stops first: Kestrel waits on its open connections
        await service.StopAsync(Ct);
        report.StopEnds("TCP connections to port 1: Established 2");

        lines.Count.ShouldBe(2);
        lines.ShouldContain("test node: stop of Slow took 2.0 s");
        lines.ShouldContain("test node: stop of the web server took 3.0 s; TCP connections to port 1: Established 2");
    }
}
