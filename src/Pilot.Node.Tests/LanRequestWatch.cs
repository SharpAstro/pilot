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
        public string? Failure { get; set; }
    }

    private readonly ConcurrentDictionary<Guid, Request> _requests = new();
    private readonly ConcurrentDictionary<Guid, Request> _nested = new();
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

        Hear(e.EventName, e.ActivityId, e.RelatedActivityId, e.TimeStamp, e.Payload);
    }

    /// <summary>
    /// One HTTP or Sockets event, as the listener hears it; a test feeds its own with times it chooses. An event source names
    /// every <c>...Start</c>/<c>...Stop</c> pair an activity of its own, nested in the one running (its start's related id is
    /// the parent's), so a connect and the sending of the headers each carry their own id: a nested start is tied to its
    /// request, and its stop is found by its own id.
    /// </summary>
    internal void Hear(string? name, Guid id, Guid related, DateTime at, IReadOnlyList<object?>? payload)
    {
        // The node's own socket client addresses its requests as localhost:80 (no real port), so that pair is not a LAN request.
        if (name == "RequestStart")
        {
            if (payload is { Count: >= 4 } p && p[2] is int port && port > 0 && !(port == 80 && p[1]?.ToString() == "localhost"))
            {
                _requests[id] = new Request { Start = at, Host = p[1]?.ToString() ?? "", Port = port, Path = p[3]?.ToString() ?? "" };
            }
            return;
        }

        if (name == "RequestStop")
        {
            if (_requests.TryRemove(id, out var done))
            {
                foreach (var nested in _nested.Where(n => n.Value == done))
                {
                    _nested.TryRemove(nested.Key, out _);
                }
                Report(done, at);
            }
            return;
        }

        if (name?.EndsWith("Start", StringComparison.Ordinal) == true && Owner(related) is { } parent)
        {
            _nested[id] = parent;
        }
        if (Owner(id) is not { } r)
        {
            return;
        }

        switch (name)
        {
            case "ConnectStart":
                r.ConnectStart ??= at;
                break;
            case "ConnectStop":
                r.ConnectStop = at;
                break;
            case "ConnectFailed":
                r.ConnectStop = at;
                r.Failure = string.Join(" ", payload ?? []);
                break;
            case "RequestHeadersStop":
                r.HeadersStop = at;
                break;
            case "RequestFailed":
                r.Failure = payload is { Count: > 0 } f ? f[0]?.ToString() : "failed";
                break;
        }
    }

    private Request? Owner(Guid id) =>
        id == Guid.Empty ? null : _requests.TryGetValue(id, out var r) ? r : _nested.TryGetValue(id, out var n) ? n : null;

    private void Report(Request r, DateTime end)
    {
        var total = end - r.Start;
        if (total < Threshold)
        {
            return;
        }

        // A request on a kept connection has no connect of its own, and says so rather than a 0.0 s that reads as measured.
        var connect = r.ConnectStart is { } cs && r.ConnectStop is { } ce ? $"{(ce - cs).TotalSeconds:0.0} s" : "n/a";
        var sentFrom = r.ConnectStop ?? r.Start;
        var request = r.HeadersStop is { } hs ? $"{Math.Max(0, (hs - sentFrom).TotalSeconds):0.0} s" : "n/a";
        // The answer is everything after the request was sent: the node's work and the reading of its reply.
        var answer = end - (r.HeadersStop ?? sentFrom);
        var line = $"test node LAN: {r.Host}:{r.Port}{r.Path} took {total.TotalSeconds:0.0} s (connect {connect}, request {request}, answer {answer.TotalSeconds:0.0} s)";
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
