using System.Diagnostics;
using System.Net.NetworkInformation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Times the parts of a test node's stop (pilot #1794, item 3): each hosted service's StopAsync, and the web server's stop with the
/// TCP connections still open to the node's LAN port by state. A part of <see cref="Threshold"/> or more is written to
/// <see cref="Writer"/> (the test's output by default), so a repeat of a slow stop on CI names what held it.
/// </summary>
internal sealed class NodeStopReport
{
    /// <summary>A part that took this long or more is written; a test sets it to zero to see every part.</summary>
    public TimeSpan Threshold { get; set; } = NodeHarness.SlowPhase;

    /// <summary>Where a line goes; null writes to the running test's output.</summary>
    public Action<string>? Writer { get; set; }

    /// <summary>The LAN port whose connections are read when the stop starts; null for a node with no LAN listener.</summary>
    public int? LanPort { get; set; }

    private long _lastServiceEnded;
    private long _stopStarted;

    internal void Write(string line)
    {
        if (Writer is { } writer)
        {
            writer(line);
            return;
        }
        try
        {
            TestContext.Current.TestOutputHelper?.WriteLine(line);
        }
        catch (InvalidOperationException)
        {
            // No test is running to take it (a fixture's own teardown).
        }
    }

    internal void Service(string name, TimeSpan took, long endedAt)
    {
        Interlocked.Exchange(ref _lastServiceEnded, Math.Max(Interlocked.Read(ref _lastServiceEnded), endedAt));
        if (took >= Threshold)
        {
            Write($"test node: stop of {name} took {took.TotalSeconds:0.0} s");
        }
    }

    /// <summary>Called as the host's stop begins: remembers the time and, with a LAN port, the connections still open to it.</summary>
    internal void StopBegins()
    {
        _stopStarted = Stopwatch.GetTimestamp();
        Interlocked.Exchange(ref _lastServiceEnded, 0);
    }

    /// <summary>
    /// Called when the host's stop returned. The web server's hosted service is the first registered, so it stops last: what the
    /// stop took after the last wrapped service ended is the server's (its listeners closing and the connections it still held).
    /// </summary>
    internal void StopEnds(string connections)
    {
        var ended = Stopwatch.GetTimestamp();
        var from = Interlocked.Read(ref _lastServiceEnded);
        var server = Stopwatch.GetElapsedTime(from == 0 ? _stopStarted : from, ended);
        if (server >= Threshold)
        {
            Write($"test node: stop of the web server took {server.TotalSeconds:0.0} s; {connections}");
        }
    }

    /// <summary>The process's TCP connections to <paramref name="port"/> by state, as "connections to port N: Established 2, TimeWait 1".</summary>
    internal static string ConnectionsTo(int? port)
    {
        if (port is not { } p)
        {
            return "no LAN port (the node's socket is a Unix socket)";
        }
        try
        {
            var states = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Where(c => c.LocalEndPoint.Port == p || c.RemoteEndPoint.Port == p)
                .GroupBy(c => c.State).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal)
                .Select(g => $"{g.Key} {g.Count()}").ToList();
            return $"TCP connections to port {p}: " + (states.Count == 0 ? "none" : string.Join(", ", states));
        }
        catch (NetworkInformationException ex)
        {
            return $"TCP connections to port {p} not readable: {ex.Message}";
        }
    }

    /// <summary>Wraps every hosted service registered so far in a timer of its StopAsync.</summary>
    internal void Wrap(IServiceCollection services)
    {
        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToList();
        foreach (var descriptor in hosted)
        {
            var index = services.IndexOf(descriptor);
            services[index] = ServiceDescriptor.Singleton<IHostedService>(sp => new TimedHostedService(Create(sp, descriptor), this));
        }
    }

    /// <summary>The hosted services of a test node as the node registered them, each unwrapped from its stop timer.</summary>
    internal static IEnumerable<IHostedService> Unwrapped(IEnumerable<IHostedService> services)
        => services.Select(s => s is TimedHostedService t ? t.Inner : s);

    private static IHostedService Create(IServiceProvider sp, ServiceDescriptor d)
        => d.ImplementationFactory is { } factory ? (IHostedService)factory(sp)
            : d.ImplementationInstance is IHostedService instance ? instance
            : (IHostedService)ActivatorUtilities.CreateInstance(sp, d.ImplementationType!);

    /// <summary>A hosted service whose StopAsync is timed; <see cref="Inner"/> is the service itself.</summary>
    internal sealed class TimedHostedService(IHostedService inner, NodeStopReport report) : IHostedService, IAsyncDisposable
    {
        public IHostedService Inner { get; } = inner;

        // The container disposes what its factory returned, which is now this wrapper: the service it wraps goes with it.
        public async ValueTask DisposeAsync()
        {
            if (Inner is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync();
            }
            else if (Inner is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        public Task StartAsync(CancellationToken cancellationToken) => Inner.StartAsync(cancellationToken);

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await Inner.StopAsync(cancellationToken);
            }
            finally
            {
                var ended = Stopwatch.GetTimestamp();
                report.Service(Inner.GetType().Name, Stopwatch.GetElapsedTime(started, ended), ended);
            }
        }
    }
}
