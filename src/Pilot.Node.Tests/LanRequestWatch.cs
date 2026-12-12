using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net.NetworkInformation;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// Watches the process's HTTP requests to a test node's LAN port, through the HTTP client's own telemetry (the System.Net.Http
/// and System.Net.Sockets event sources, with TplEventSource keyword 0x80 so one request's events share an ActivityId), so
/// <c>NodeClient</c> is not changed. A request taking <see cref="Threshold"/> or more is written to the running test's output
/// with its route, where it spent the time (connect, the request, the answer) and the process's TCP connections to that port
/// by state: a test over its limit that waited with no lag and no GC then names the request (pilot #1794). Requests over the
/// node's unix socket have no port and are skipped.
/// </summary>
internal sealed class LanRequestWatch : EventListener
{
    private sealed class Request
    {
        public required DateTime Start { get; init; }
        public required string Host { get; init; }
        public required int Port { get; init; }
        public required string Path { get; init; }
        public DateTime? ConnectStart { get; set; }
        public DateTime? ConnectStop { get; set; }
        public DateTime? HeadersStop { get; set; }
        public DateTime? ResponseStart { get; set; }
        public string? Failure { get; set; }
    }

    private readonly ConcurrentDictionary<Guid, Request> _requests = new();
    private EventSource? _tpl;

    /// <summary>A request this long or more is written; the same threshold as the node's start and stop phases.</summary>
    internal TimeSpan Threshold { get; set; } = NodeHarness.SlowPhase;

    /// <summary>Where a line goes; the running test's output unless a test sets its own.</summary>
    internal Action<string> Output { get; set; } = line =>
    {
        try
        {
            TestContext.Current.TestOutputHelper?.WriteLine(line);
        }
        catch (InvalidOperationException)
        {
            // No test is running to take it.
        }
    };

    protected override void OnEventSourceCreated(EventSource source)
    {
        switch (source.Name)
        {
            case "System.Net.Http":
            case "System.Net.Sockets":
                EnableEvents(source, EventLevel.Informational, EventKeywords.All);
                break;
            case "System.Threading.Tasks.TplEventSource":
                _tpl = source;
                EnableEvents(source, EventLevel.Informational, (EventKeywords)0x80);
                break;
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventSource.Name is not ("System.Net.Http" or "System.Net.Sockets"))
        {
            return;
        }

        var id = e.ActivityId;
        var at = e.TimeStamp;
        switch (e.EventName)
        {
            // The node's own socket client addresses its requests as localhost:80 (no real port), so that pair is not a LAN request.
            case "RequestStart" when e.Payload is { Count: >= 4 } p && p[2] is int port && port > 0 && !(port == 80 && p[1]?.ToString() == "localhost"):
                _requests[id] = new Request { Start = at, Host = p[1]?.ToString() ?? "", Port = port, Path = p[3]?.ToString() ?? "" };
                break;
            case "ConnectStart" when _requests.TryGetValue(id, out var r):
                r.ConnectStart ??= at;
                break;
            case "ConnectStop" when _requests.TryGetValue(id, out var r):
                r.ConnectStop = at;
                break;
            case "ConnectFailed" when _requests.TryGetValue(id, out var r):
                r.ConnectStop = at;
                r.Failure = string.Join(" ", e.Payload ?? []);
                break;
            case "RequestHeadersStop" when _requests.TryGetValue(id, out var r):
                r.HeadersStop = at;
                break;
            case "ResponseHeadersStart" when _requests.TryGetValue(id, out var r):
                r.ResponseStart ??= at;
                break;
            case "RequestFailed" when _requests.TryGetValue(id, out var r):
                r.Failure = e.Payload is { Count: > 0 } f ? f[0]?.ToString() : "failed";
                break;
            case "RequestStop" when _requests.TryRemove(id, out var r):
                Report(r, at);
                break;
        }
    }

    private void Report(Request r, DateTime end)
    {
        var total = end - r.Start;
        if (total < Threshold)
        {
            return;
        }

        var connect = r.ConnectStart is { } cs && r.ConnectStop is { } ce ? ce - cs : TimeSpan.Zero;
        var sent = r.HeadersStop is { } hs ? hs - (r.ConnectStop ?? r.Start) : TimeSpan.Zero;
        var answer = end - (r.ResponseStart ?? r.HeadersStop ?? r.ConnectStop ?? r.Start);
        var line = $"test node LAN: {r.Host}:{r.Port}{r.Path} took {total.TotalSeconds:0.0} s (connect {connect.TotalSeconds:0.0} s, request {Math.Max(0, sent.TotalSeconds):0.0} s, answer {answer.TotalSeconds:0.0} s)";
        if (r.Failure is not null)
        {
            line += $", failed: {r.Failure}";
        }
        line += $"; tcp to :{r.Port} {Connections(r.Port)}";
        Output(line);
    }

    private static string Connections(int port)
    {
        try
        {
            var states = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections()
                .Where(c => c.LocalEndPoint.Port == port || c.RemoteEndPoint.Port == port)
                .GroupBy(c => c.State).OrderBy(g => g.Key.ToString())
                .Select(g => $"{g.Key} {g.Count()}");
            var text = string.Join(", ", states);
            return text.Length == 0 ? "none" : text;
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return "unreadable";
        }
    }

    public override void Dispose()
    {
        if (_tpl is not null)
        {
            DisableEvents(_tpl);
        }
        base.Dispose();
    }
}

/// <summary>Starts the watch once for every class of <see cref="ClientGrantsCollection"/>, so no test carries code for it.</summary>
public sealed class LanRequestWatchFixture : IDisposable
{
    private readonly LanRequestWatch _watch = new();

    public void Dispose() => _watch.Dispose();
}
