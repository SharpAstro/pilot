using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>
/// The remote connections of this node (#774): a paired device of the person's that is on another network, joined with this machine by the relay (<see cref="RelayLine"/>). The person allows them in the
/// settings, and until then nobody can connect.
/// <para><b>What a device has to pass here</b>, whatever the relay has looked at before: it proves the key it was paired with, it is not switched off, and its person is signed in as this machine's own
/// account (<see cref="LoginCheck"/>). Then each request has to be for something that is open remotely (<see cref="RemoteGate"/>, <see cref="RemoteRules"/>), and a command brings a fresh ticket
/// (<see cref="RemoteTickets"/>).</para>
/// <para><b>Everything has its line in the audit log</b> (<see cref="RemoteAudit"/>) before it is done. While the log cannot be written there are no remote connections.</para>
/// </summary>
internal sealed class RemoteAccess : IDisposable
{
    /// <summary>How many connections a device may have open: a window opens a few at once.</summary>
    private const int MostOpen = 8;

    /// <summary>How long a connection lasts at most, whatever its login says.</summary>
    private static readonly TimeSpan Longest = TimeSpan.FromHours(1);

    /// <summary>How long after the log could not be written it is tried again.</summary>
    private static readonly TimeSpan TryLogAgain = TimeSpan.FromSeconds(30);

    // What is counted for a device over all its connections.
    private sealed class Counted(TimeProvider time)
    {
        public RemoteTickets Tickets { get; } = new(time);

        public RemotePace Connections { get; } = new(12, TimeSpan.FromSeconds(10), time);

        public RemotePace Requests { get; } = new(120, TimeSpan.FromMilliseconds(250), time);

        public RemotePace Commands { get; } = new(10, TimeSpan.FromSeconds(3), time);
    }

    private readonly NodeOptions _options;
    private readonly NodeState _state;
    private readonly NodeLan _lan;
    private readonly GitHubSignIn _signIn;
    private readonly RemoteAudit _audit;
    private readonly RemoteDevices _devices;
    private readonly LoginCheck _logins;
    private readonly RemoteListener _listener;
    private readonly IWorkOfMachines? _work;
    private readonly TimeProvider _time;
    private readonly ILogger<RemoteAccess>? _logger;

    private readonly ConcurrentDictionary<RemoteConnection, byte> _open = new();
    private readonly ConcurrentDictionary<LanPeerKey, Counted> _counted = new();
    private readonly Lock _gate = new();
    private readonly bool _wasOn;
    private volatile bool _on;
    private DateTimeOffset _logTriedAt;
    private int _logDown;

    // The ends of connections that have no line yet: one that cannot be written waits here until the log takes lines again. What is in it when pilot ends is the next start's to write.
    private readonly Queue<RemoteAuditEntry> _ends = new();

    // Tries that came to nothing have a line each up to this pace. Beyond it they are counted, and the next line has the count: whoever keeps trying does not decide how long the log gets.
    private readonly RemotePace _tries;
    private int _onlyCounted;

    // Tells of what had no line at once (TellRest), whoever comes in between, and whether remote connections are on or off.
    private readonly ITimer _rest;

    public RemoteAccess(NodeOptions options, NodeState state, NodeLan lan, GitHubSignIn signIn, RemoteAudit audit, RemoteDevices devices, LoginCheck logins, RemoteListener listener, TimeProvider time,
        ILogger<RemoteAccess>? logger = null, IWorkOfMachines? work = null)
    {
        (_options, _state, _lan, _signIn, _audit, _devices, _logins, _listener, _time, _logger, _work) = (options, state, lan, signIn, audit, devices, logins, listener, time, logger, work);
        _on = _wasOn = options.Saved?.RemoteConnections ?? false;
        _tries = new RemotePace(30, TimeSpan.FromSeconds(5), time);
        _rest = time.CreateTimer(_ => TellRest(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Approvals = new RemoteApprovals(state, options, time, TryWrite) { InClaude = options.Saved?.RemoteApproveInClaude ?? false };
        _lan.Paired += OnPaired;
        _lan.Unpaired += OnUnpaired;
        _signIn.Changed += OnSignIn;
    }

    /// <summary>How long a connection has until it is decided whether it may go on.</summary>
    internal TimeSpan StartLimit { get; set; } = SealedConnection.StartLimit + RemoteStart.Limit;

    /// <summary>How long what had no line at once waits for the next try to give it one: the end of a connection that could not be written, and the tries that were only counted, when none came that has the count.</summary>
    internal TimeSpan TellRestAfter { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Whether the person allows remote connections.</summary>
    public bool On => _on;

    /// <summary>Whether a device could connect now, as far as this machine goes: the person allows it, and the audit log can be written (which is tried again now and then).</summary>
    public bool IsOpen => _on && LogIsUp();

    /// <summary>Called when <see cref="IsOpen"/> may have changed: whoever waits at the relay looks again whether to.</summary>
    public event Action? Changed;

    /// <summary>What waits for the person's approval.</summary>
    public RemoteApprovals Approvals { get; }

    /// <summary>The start of a key's fingerprint, as it is shown and logged.</summary>
    public static string ShortOf(LanPeerKey key)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())));
        return $"{hash[..4]} {hash[4..8]}";
    }

    /// <summary>
    /// Allows remote connections, or ends them all. Off holds whatever comes of the log. On needs its line in it, which says who may connect from now on: null once it is on; else why it is not.
    /// </summary>
    /// <param name="by">The session that does it for the person; null for the person.</param>
    public async Task<string?> SwitchAsync(bool on, string? by, CancellationToken cancellationToken)
    {
        if (on && await LoadPairedAsync(cancellationToken) is { } unread)
        {
            return unread;
        }
        return Switch(on, by);
    }

    // Null once it is known which machines are paired, else why it is not.
    private async Task<string?> LoadPairedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _lan.EnsureLoadedAsync(cancellationToken);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "remote: which machines are paired cannot be read");
            return $"which machines are paired with {_options.Machine} cannot be read ({ex.Message})";
        }
    }

    // How things stand as they are allowed, for the log. What changes about that later has a line each, so whoever reads it knows at every point.
    // Unread is why it is not known which devices are paired; the rest is known all the same.
    private string WhoMay(string? unread = null)
    {
        var login = _signIn.AccountName is { } account ? $"signed in with GitHub as {account}" : "not signed in with GitHub, so nobody gets in";
        return $"{unread ?? Devices()}; {login}{(Approvals.InClaude ? "; approval in the Claude app is on" : "")}";

        string Devices()
        {
            string[] may = [.. _lan.PairedNow().Where(d => Kept(d.Key) is { Off: false }).Select(d => d.Name)];
            return may.Length == 0 ? "no device may connect yet" : $"{string.Join(", ", may)} may connect";
        }
    }

    private string? Switch(bool on, string? by)
    {
        RemoteAuditException? failed = null;
        lock (_gate)
        {
            if (_on == on)
            {
                return null;
            }
            if (!on)
            {
                _on = false;
                EndAll("remote connections were switched off");
            }
            try
            {
                _audit.Write(Change($"Remote connections switched {(on ? "on" : "off")}", by) with { Why = on ? WhoMay() : null });
                _on = on;
            }
            catch (RemoteAuditException ex)
            {
                failed = ex;
            }
        }
        if (failed is not null)
        {
            LogFailed(failed);
        }
        if (!on)
        {
            Approvals.Withdraw(device: null, "remote connections were switched off");
            Approvals.EndSession(device: null, "remote connections were switched off", by);
        }
        Changed?.Invoke();
        return on ? failed?.Message : null;
    }

    /// <summary>Has what needs the person's approval asked in the Claude app too, or not any more. Off holds whatever comes of the log. On needs its line in it: null once it is on; else why it is not.</summary>
    /// <param name="by">The session that does it for the person; null for the person.</param>
    public string? AskInClaude(bool on, string? by)
    {
        if (Approvals.InClaude == on)
        {
            return null;
        }
        if (!on)
        {
            Approvals.InClaude = false;
        }
        var why = TryWrite(Change($"Approval in the Claude app switched {(on ? "on" : "off")}", by));
        if (on && why is null)
        {
            Approvals.InClaude = true;
        }
        return on ? why : null;
    }

    /// <summary>
    /// Writes that pilot started with remote connections on: the setting may have been changed in the file while it did not run. What a pilot before this one left open when it ended is over: what waited for the
    /// person, and the connections that it did not come to write the end of.
    /// </summary>
    public async Task SayStartedAsync(CancellationToken cancellationToken)
    {
        Approvals.CloseOld();
        var unread = await LoadPairedAsync(cancellationToken);
        try
        {
            var before = _audit.Read(most: 1000).Entries;
            foreach (var left in before.Where(e => e.Result == RemoteAuditResults.Waiting))
            {
                TryWrite(left with { Kind = RemoteAuditKinds.Result, Of = left.No, Sent = null, Result = RemoteAuditResults.Refused, Why = RemoteApprovals.StartedAnew });
            }
            // Nobody is connected yet, so those are over, whether pilot crashed, the computer went off or the disk was full.
            foreach (var left in _audit.WithoutEnd)
            {
                SayEnd(left.Device, left.Key, left.No, "its end could not be written at the time");
            }
            foreach (var device in _devices.LeftOpen())
            {
                // It was still there when the last line was written.
                _devices.Change(device, kept => kept with { Ended = before.FirstOrDefault()?.At ?? _time.GetUtcNow() });
            }
        }
        catch (RemoteAuditException ex)
        {
            LogFailed(ex);
        }
        catch (IOException ex)
        {
            _logger?.LogWarning("remote: {Why}", ex.Message);
        }
        // Whoever switched them on since, or off again, has a line of that.
        if (_wasOn && _on)
        {
            TryWrite(Change("pilot started, with remote connections on", by: null) with { Why = WhoMay(unread), Doer = RemoteAuditDoers.Pilot });
        }
    }

    /// <summary>Writes that this machine asks the relay for access; null when it is written, else why it is not.</summary>
    public string? SayAsked(string? by)
    {
        try
        {
            _audit.Write(Change("Access to the relay requested", by));
            return null;
        }
        catch (RemoteAuditException ex)
        {
            LogFailed(ex);
            return ex.Message;
        }
    }

    /// <summary>Lets the device called <paramref name="name"/> connect remotely, or not any more, which ends what it has open. Null when that is done; else why it is not.</summary>
    public async Task<string?> AllowAsync(string name, bool allowed, string? by, CancellationToken cancellationToken)
    {
        if (await FindAsync(name, cancellationToken) is not (var device, var called))
        {
            return $"no device called {name} is paired with {_options.Machine}";
        }
        try
        {
            // Off is done first and written after, so that no failure of the log keeps a device in. What it has running here ends too: whoever has the device may have started it.
            string[] ended = [];
            if (!allowed)
            {
                _devices.Change(device, kept => kept with { Off = true });
                End(device, $"{called} was switched off for remote connections");
                Approvals.Withdraw(device, $"{called} was switched off for remote connections");
                Approvals.EndSession(device, $"{called} was switched off for remote connections", by);
                ended = [.. _work?.EndJobs(device.ToString(), $"{called} being switched off for remote connections") ?? []];
            }
            _audit.Write(Change($"{called} switched {(allowed ? "on" : "off")}{(ended.Length == 0 ? "" : $", and its jobs were ended: {string.Join(", ", ended)}")}", by) with { Key = ShortOf(device) });
            if (allowed)
            {
                _devices.Change(device, kept => kept with { Off = false });
            }
            return null;
        }
        catch (RemoteAuditException ex)
        {
            LogFailed(ex);
            return ex.Message;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Ends what the device called <paramref name="name"/> has open. It may connect again. Null when that is done; else why it is not.</summary>
    public async Task<string?> DisconnectAsync(string name, string? by, CancellationToken cancellationToken)
    {
        if (await FindAsync(name, cancellationToken) is not (var device, var called))
        {
            return $"no device called {name} is paired with {_options.Machine}";
        }
        if (_open.Keys.All(c => c.Peer.Key != device))
        {
            return $"{called} is not connected";
        }
        // First of all, since it may connect again at once.
        Approvals.EndSession(device, "it was disconnected at this computer", by);
        End(device, "ended at this computer");
        TryWrite(Change($"{called} disconnected", by) with { Key = ShortOf(device) });
        return null;
    }

    /// <summary>Has the device called <paramref name="name"/> ask again for what the person allowed it for its session. Null when that is done; else why it is not.</summary>
    public async Task<string?> RevokeAsync(string name, string? by, CancellationToken cancellationToken) =>
        await FindAsync(name, cancellationToken) is not (var device, var called) ? $"no device called {name} is paired with {_options.Machine}"
        : Approvals.EndSession(device, "taken back at this computer", by) ? null : $"{called} asks for everything already";

    private async Task<(LanPeerKey, string)?> FindAsync(string name, CancellationToken cancellationToken) =>
        (await _lan.PairedAsync(cancellationToken)).Where(d => string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).Select(d => ((LanPeerKey, string)?)d).FirstOrDefault();

    /// <summary>
    /// Serves a connection that the relay joined with this node, until it is over: finds out which device it is and whether it may connect, tells it, and hands it to the server. However that ends, the audit log
    /// has a line of it.
    /// </summary>
    /// <param name="plain">What the relay passes on. It is this method's from here on.</param>
    public async Task ServeAsync(Stream plain, CancellationToken cancellationToken)
    {
        await using var _ = plain;
        if (await LetInAsync(plain, cancellationToken) is not { } connection)
        {
            return;
        }
        var peer = connection.Peer;
        try
        {
            _open[connection] = 0;
            Approvals.Came(peer.Key);
            _devices.Change(peer.Key, kept => kept with { Connected = peer.Since, Ended = null });
            // Switched off while it was let in: whoever did that ended what was open then, and this was not.
            if (StillOut(peer) is { } gone)
            {
                connection.End(gone);
            }
            else if (!_listener.Arrive(connection))
            {
                connection.End("pilot is stopping");
            }
            using var over = new CancellationTokenSource(Rest(peer.Until, peer.Since), _time);
            await using var ends = over.Token.Register(() => connection.End("its login is over"));
            await using var stops = cancellationToken.Register(() => connection.End("remote connections stopped"));
            await connection.Ended;
        }
        catch (IOException ex)
        {
            // What is kept of the devices could not be written.
            connection.End(ex.Message);
        }
        finally
        {
            Ended(connection);
        }
    }

    // Finds out which device it is and whether it may connect, and tells it. Null when it may not, and when it was gone before that: the audit log says so then.
    private async Task<RemoteConnection?> LetInAsync(Stream plain, CancellationToken cancellationToken)
    {
        using var limit = new CancellationTokenSource(StartLimit, _time);
        using var begins = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        (LanPeerKey? device, string? name, RemotePeer? peer, var isSaid) = (null, null, null, false);
        try
        {
            var stream = await SealedConnection.AnswerAsync(plain, plain, OwnKey(), begins.Token);
            if (stream is null)
            {
                SayTried(null, null, RemoteAuditResults.Refused, "it asked for another computer, or did not say who it is");
                return null;
            }
            device = stream.Peer;
            name = await _lan.NameOfPairedAsync(device, begins.Token);
            var greeting = await RemoteStart.ReadGreetingAsync(stream, begins.Token);
            var (why, until) = await MayConnectAsync(device, name, greeting, begins.Token);
            if (why is null && name is not null)
            {
                var (since, line) = (_time.GetUtcNow(), 0L);
                why = Try(() => line = _audit.Write(new RemoteAuditEntry
                {
                    No = 0, At = default, Kind = RemoteAuditKinds.Connect, Device = name, Key = ShortOf(device), What = "Connected", Result = RemoteAuditResults.Allowed,
                }));
                isSaid = true;
                if (why is null)
                {
                    peer = new RemotePeer(device, name, since, until) { Line = line };
                }
                else
                {
                    // Not let in, as that has no line: it is one of the tries that are told of later.
                    Count(1);
                }
            }
            else
            {
                isSaid = true;
                SayTried(device, name, RemoteAuditResults.Refused, why ?? "");
            }
            await RemoteStart.AnswerAsync(stream, new RemoteAnswer { Refused = why, Until = why is null ? until : null }, begins.Token);
            if (peer is null)
            {
                await stream.DisposeAsync();
                return null;
            }
            return new RemoteConnection(stream, peer);
        }
        catch (Exception ex)
        {
            var isOurs = ex is not (OperationCanceledException or IOException or ObjectDisposedException or WebSocketException);
            var what = cancellationToken.IsCancellationRequested ? "pilot stopped" : limit.IsCancellationRequested ? "it took too long and was cut off" : isOurs ? "an error here ended it" : BrokeOff(ex);
            var words = $"{what} before {(device is null ? "it said who it is" : "it was let in")}";
            if (peer is not null)
            {
                SayEnd(peer, words);
            }
            else if (!isSaid)
            {
                SayTried(device, name, RemoteAuditResults.Failed, words);
            }
            if (isOurs)
            {
                // The node's own log has where it was.
                throw;
            }
            _logger?.LogInformation("remote: a connection ended as it began: {Why}", ex.Message);
            return null;
        }
    }

    // What broke a connection, in words for the log.
    private static string BrokeOff(Exception ex) => ex is SealedAlteredException ? "what arrived was not what the device had sent, so it was cut off" : "the connection broke off";

    /// <summary>How long a login is still good for: nothing when it ended while the device was let in, and never less, which no timer takes.</summary>
    internal static TimeSpan Rest(DateTimeOffset until, DateTimeOffset now) => until > now ? until - now : TimeSpan.Zero;

    private void Ended(RemoteConnection connection)
    {
        _open.TryRemove(connection, out var _);
        var peer = connection.Peer;
        SayEnd(peer, connection.Why ?? (connection.Broke is { } broke ? BrokeOff(broke) : null));
        try
        {
            if (_open.Keys.All(c => c.Peer.Key != peer.Key))
            {
                Approvals.Left(peer.Key);
                _devices.Change(peer.Key, kept => kept with { Ended = _time.GetUtcNow() });
            }
        }
        catch (IOException ex)
        {
            _logger?.LogWarning("remote: {Why}", ex.Message);
        }
    }

    private void SayEnd(RemotePeer peer, string? why) => SayEnd(peer.Name, peer.ShortKey, peer.Line,
        $"after {Words(_time.GetUtcNow() - peer.Since)}, {peer.Requests} {(peer.Requests == 1 ? "request" : "requests")}{(why is null ? "" : $"; {why}")}");

    // The end of the connection that began with that line. It waits before it is written, so none is lost to whoever finds the log working again just then.
    private void SayEnd(string? name, string? key, long line, string why)
    {
        lock (_ends)
        {
            _ends.Enqueue(new RemoteAuditEntry
            {
                No = 0, At = default, Kind = RemoteAuditKinds.Disconnect, Device = name, Key = key, What = "Disconnected", Result = RemoteAuditResults.Allowed, Why = why, Of = line,
            });
        }
        TellEnds();
    }

    private void TellEnds()
    {
        if (Try(WriteEnds) is not null)
        {
            _rest.Change(TellRestAfter, Timeout.InfiniteTimeSpan);
        }
    }

    private void WriteEnds()
    {
        lock (_ends)
        {
            while (_ends.TryPeek(out var end))
            {
                _audit.Write(end);
                _ends.Dequeue();
            }
        }
    }

    private static string Words(TimeSpan time) => time.TotalMinutes < 1 ? $"{Math.Max(0, (int)time.TotalSeconds)} s" : $"{(int)time.TotalMinutes} min";

    // Why the device may not connect; or until when it may.
    private async Task<(string? Why, DateTimeOffset Until)> MayConnectAsync(LanPeerKey device, string? name, RemoteGreeting? greeting, CancellationToken cancellationToken)
    {
        if (name is null)
        {
            return ($"it is not paired with {_options.Machine}: pair the two in person first", default);
        }
        if (Barred(device, name) is { } barred)
        {
            return (barred, default);
        }
        var counted = CountedOf(device);
        if (!counted.Connections.Take() || _open.Keys.Count(c => c.Peer.Key == device) >= MostOpen)
        {
            return ("it connects too often: wait a minute", default);
        }
        if (greeting is null)
        {
            return ("it showed no login", default);
        }
        var login = await _logins.ReadAsync(greeting.Login, cancellationToken);
        if (login.Why is { } why)
        {
            return (why, default);
        }
        if (_signIn.AccountNumber is not { } own)
        {
            return ($"{_options.Machine} is not signed in with GitHub", default);
        }
        var longest = _time.GetUtcNow() + Longest;
        return login.Account == own ? (null, login.Until < longest ? login.Until : longest) : ($"its login is of another GitHub account than {_options.Machine} is signed in as", default);
    }

    // Why nothing of this device goes on now, whatever it asks; null when it may.
    private string? Barred(LanPeerKey device, string name)
    {
        if (!_on)
        {
            return $"remote connections are switched off on {_options.Machine}";
        }
        if (!LogIsUp())
        {
            return $"the audit log of {_options.Machine} cannot be written, so there are no remote connections";
        }
        try
        {
            return _devices.Of(device).Off ? $"{name} is switched off for remote connections on {_options.Machine}" : null;
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
    }

    // The same for a device that is connected.
    private string? StillOut(RemotePeer peer) =>
        !_lan.IsPaired(peer.Key) ? $"it is not paired with {_options.Machine} any more" : Barred(peer.Key, peer.Name);

    /// <summary>What becomes of a request (<see cref="Enter"/>): why it is refused, with its HTTP status and whether the connection ends with it; or the number of its line in the audit log.</summary>
    /// <param name="No">0 for a command's, whose line is written once it is read (<see cref="Take"/>), and <see cref="InTheLineBefore"/> for what is only read again.</param>
    public readonly record struct Entered(string? Refused, int Status = 0, bool Ends = false, long No = 0);

    /// <summary>In place of a line's number: the same was read over the same connection before, and the line of that stands for this too (<see cref="RemotePeer.LineStandsFor"/>).</summary>
    private const long InTheLineBefore = -1;

    /// <summary>Looks at a request before anything else does. Whatever comes of that is in the audit log when this returns, and so is a request that goes on.</summary>
    public Entered Enter(RemotePeer peer, HttpContext context)
    {
        peer.Count(_time.GetUtcNow());
        var sent = PlainText.Line($"{context.Request.Method} {context.Request.Path}{context.Request.QueryString}");
        var what = RemoteGate.WhatOf(context.GetEndpoint());
        if (!CountedOf(peer.Key).Requests.Take())
        {
            const string TooMuch = "it asks too much: wait a minute";
            TryWrite(Asked(peer, what is { Length: > 0 } ? what : sent, sent) with { Result = RemoteAuditResults.Refused, Why = TooMuch });
            return new Entered(TooMuch, StatusCodes.Status429TooManyRequests, Ends: true);
        }
        if (StillOut(peer) is { } gone)
        {
            TryWrite(Asked(peer, what is { Length: > 0 } ? what : sent, sent) with { Result = RemoteAuditResults.Refused, Why = gone });
            return new Entered(gone, StatusCodes.Status403Forbidden, Ends: true);
        }
        if (what is null)
        {
            const string NotOpen = "this is not possible remotely";
            TryWrite(Asked(peer, sent, sent) with { Result = RemoteAuditResults.Refused, Why = NotOpen });
            return new Entered(NotOpen, StatusCodes.Status403Forbidden);
        }
        var read = ReadOf(context);
        if (read is not null && peer.HasLineFor(read, _time))
        {
            return new Entered(null, No: InTheLineBefore);
        }
        try
        {
            var no = what == RemoteGate.Commands ? 0 : _audit.Write(Asked(peer, what, sent));
            if (read is not null)
            {
                peer.HasLineFrom(read, _time);
            }
            return new Entered(null, No: no);
        }
        catch (RemoteAuditException ex)
        {
            return new Entered(LogFailed(ex, peer), StatusCodes.Status503ServiceUnavailable, Ends: true);
        }
    }

    // What a request reads, all it asks for included: another filter is another read. Null for a command, and for the live view, whose beginning has a line each time.
    private static string? ReadOf(HttpContext context) =>
        RemoteGate.WhatOf(context.GetEndpoint()) is { } what && what != RemoteGate.Commands && HttpMethods.IsGet(context.Request.Method) && context.Request.Headers.Upgrade.Count == 0
            ? $"{what} {context.Request.Path}{AskedFor(context.Request)}" : null;

    // The chat's cursor is left out: it moves with every entry, and the page that is open still reads the same.
    private static QueryString AskedFor(HttpRequest request) =>
        request.Path.Equals(NodeWire.ChatRoute)
            ? QueryString.Create(request.Query.Where(part => !part.Key.Equals("after", StringComparison.OrdinalIgnoreCase)))
            : request.QueryString;

    /// <summary>Writes how a request ended that went on and was then not answered as it should: refused further on, or failed.</summary>
    /// <param name="no">Its line; 0 for what was sent as a command and was none.</param>
    public void Left(RemotePeer peer, long no, bool failed, int status, HttpContext context)
    {
        var sent = PlainText.Line($"{context.Request.Method} {context.Request.Path}");
        var entry = Asked(peer, no == 0 ? "Sent a command that cannot be read" : sent, sent) with
        {
            Result = failed || status >= StatusCodes.Status500InternalServerError ? RemoteAuditResults.Failed : RemoteAuditResults.Refused, Why = failed ? "it failed here" : $"answered with {status}",
        };
        // What was read again has a line of its own when it went wrong, as the one that stood for it says what became of the first. And none that went wrong stands for the next.
        TryWrite(no <= 0 ? entry : entry with { Kind = RemoteAuditKinds.Result, Of = no, Sent = null });
        if (ReadOf(context) is { } read)
        {
            peer.HasNoLineFor(read);
        }
    }

    /// <summary>A ticket for the device's next command.</summary>
    public string Ticket(RemotePeer peer) => CountedOf(peer.Key).Tickets.Give();

    /// <summary>What becomes of a command (<see cref="Take"/>).</summary>
    /// <param name="Refused">Why it is refused, with its HTTP status.</param>
    /// <param name="No">Its line in the audit log, under which <see cref="SettleAsync"/> writes what came of it.</param>
    /// <param name="Waits">What the person is asked about it first, which <see cref="RemoteApprovals.Ask"/> does.</param>
    /// <param name="Command">The command as it goes on.</param>
    /// <param name="Allowed">That the person allowed such things for the device's session, and when; null for what needs no approval.</param>
    public readonly record struct Taken(int Status, string? Refused, long No, RemoteQuestion? Waits, CommandRequest Command, string? Allowed = null);

    /// <summary>Takes a command that came remotely. Its line is in the audit log when this returns, or it is refused.</summary>
    public Taken Take(RemotePeer peer, CommandRequest command, string? ticket)
    {
        var ruling = RemoteRules.Of(command, _state);
        var asked = Asked(peer, PlainText.Line(RemoteRules.WordsOf(command, _state), most: 1000), PlainText.Line($"{command.Verb} {command.Target}"));
        var (status, why) = !CountedOf(peer.Key).Commands.Take() ? (StatusCodes.Status429TooManyRequests, "too many commands: wait a minute")
            : !CountedOf(peer.Key).Tickets.Take(ticket) ? (StatusCodes.Status409Conflict, RemoteTickets.TooLate)
            : (StatusCodes.Status403Forbidden, ruling.Why);
        var allowed = why is null && ruling.Question is { } question ? Approvals.AllowedFor(peer.Key, question) : null;
        try
        {
            var no = _audit.Write(why is not null ? asked with { Result = RemoteAuditResults.Refused, Why = why }
                : ruling.Question is null ? asked
                : allowed is not null ? asked with { Why = allowed }
                : asked with { Result = RemoteAuditResults.Waiting });
            return allowed is null ? new Taken(status, why, no, ruling.Question, command) : new Taken(status, null, no, null, (ruling.Question?.As ?? command) with { IsApproved = true }, allowed);
        }
        catch (RemoteAuditException ex)
        {
            return new Taken(StatusCodes.Status503ServiceUnavailable, LogFailed(ex, peer), 0, null, command);
        }
    }

    /// <summary>Waits for what comes of the command that was taken, and writes it.</summary>
    public async Task SettleAsync(RemotePeer peer, Taken taken, Task<CommandResult> run)
    {
        var (command, no) = (taken.Command, taken.No);
        string result, why;
        try
        {
            var came = await run;
            (result, why) = (came.Ok ? RemoteAuditResults.Allowed : RemoteAuditResults.Refused, came.Error ?? came.Waiting ?? $"{taken.Allowed}{RemoteApprovals.Job(command, came.Made)}");
        }
        catch (Exception ex)
        {
            // Whoever waits for the answer is told by the route.
            (result, why) = (RemoteAuditResults.Failed, ex is OperationCanceledException ? "pilot stopped before it was done" : ex.Message);
        }
        TryWrite(Asked(peer, PlainText.Line($"{command.Verb} {command.Target}"), null) with { Kind = RemoteAuditKinds.Result, Of = no, Result = result, Why = why.Length == 0 ? null : PlainText.Line(why) });
    }

    /// <summary>How the remote connections stand, for this machine's person.</summary>
    public async Task<RemotePage> PageAsync(RelayLine line, int audited, CancellationToken cancellationToken)
    {
        var paired = await _lan.PairedAsync(cancellationToken);
        var connected = _open.Keys.Select(c => c.Peer).ToLookup(p => p.Key);
        var devices = paired.Select(d =>
        {
            var kept = Kept(d.Key);
            var now = connected[d.Key].OrderBy(p => p.Since).ToArray();
            return new RemoteDevice
            {
                Name = d.Name, Key = ShortOf(d.Key), Allowed = kept is { Off: false },
                ConnectedSince = now.FirstOrDefault()?.Since, LastRequest = now.Max(p => p.LastRequest),
                LastConnected = now.Length > 0 ? null : kept?.Connected, LastEnded = now.Length > 0 ? null : kept?.Ended, May = Approvals.MayOf(d.Key),
            };
        }).ToArray();
        var (state, said, since) = !_on ? (RemoteStates.Off, "", null)
            : !LogIsUp() ? (RemoteStates.NoLog, _audit.Problem ?? "", null)
            : devices.Where(d => d.ConnectedSince is not null).MinBy(d => d.ConnectedSince) is { } first ? (RemoteStates.Connected, "", first.ConnectedSince)
            : line.Status;
        var (entries, count) = ((RemoteAuditEntry[])[], 0L);
        try
        {
            (entries, count) = (audited > 0 ? _audit.Read(most: audited).Entries : [], _audit.Count);
        }
        catch (RemoteAuditException ex)
        {
            (state, said, since) = _on ? (RemoteStates.NoLog, ex.Message, null) : (state, said, since);
        }
        return new RemotePage
        {
            On = _on, State = state, Line = said, Fix = state == RemoteStates.Refused ? line.Fix : null, Since = since, Devices = devices, Audit = entries, AuditCount = count, AuditFolder = _audit.Folder,
            Steps = [_signIn.Check() with { Title = "Signed in with GitHub" }, line.Step(), Paired(paired)],
        };
    }

    private static SetupCheck Paired((LanPeerKey Key, string Name)[] paired) => new()
    {
        Key = "remote-paired", Title = "A paired device", Ok = paired.Length > 0,
        Line = paired.Length > 0 ? string.Join(", ", paired.Select(p => p.Name)) : "pair it on the Fleet page, with the device beside you",
    };

    private KeptDevice? Kept(LanPeerKey device)
    {
        try
        {
            return _devices.Of(device);
        }
        catch (IOException)
        {
            return null;
        }
    }

    private Counted CountedOf(LanPeerKey device) => _counted.GetOrAdd(device, _ => new Counted(_time));

    // Under the gate, where the switch is: a device that is paired just as they are allowed is in that line (WhoMay) or has its own.
    private bool IsOnNow()
    {
        lock (_gate)
        {
            return _on;
        }
    }

    private void OnPaired(LanPeerKey device, string name, PairingDoer by)
    {
        if (IsOnNow())
        {
            TryWrite(Change($"{name} paired{(Kept(device) is { Off: false } ? ", so it may connect" : "; it stays switched off")}", by.Session) with { Key = ShortOf(device), Doer = by.Other });
        }
    }

    private void OnUnpaired(LanPeerKey device, string name, PairingDoer by)
    {
        Approvals.EndSession(device, "its pairing was taken back", by.Session, by.Other);
        End(device, "its pairing was taken back");
        Approvals.Withdraw(device, "its pairing was taken back");
        if (IsOnNow())
        {
            TryWrite(Change($"{name} unpaired", by.Session) with { Key = ShortOf(device), Doer = by.Other });
        }
    }

    // Whose logins count is as much a part of who may connect as the devices are.
    private void OnSignIn(SignInChange change)
    {
        if (IsOnNow())
        {
            TryWrite(Change(change.IsIn ? $"Signed in with GitHub as {change.Account}" : $"Signed out of GitHub ({change.Account})", change.Session)
                with { Why = change.Why, Doer = change.Why is null ? null : RemoteAuditDoers.Pilot });
        }
    }

    private void End(LanPeerKey device, string why)
    {
        foreach (var connection in _open.Keys.Where(c => c.Peer.Key == device))
        {
            connection.End(why);
        }
    }

    private void EndAll(string why, RemotePeer? but = null)
    {
        foreach (var connection in _open.Keys.Where(c => c.Peer != but))
        {
            connection.End(why);
        }
    }

    // The log is full or gone, whichever line it was that could not be written: nobody stays connected. The one that asks just now is told why, and its connection ends with that answer.
    private string LogFailed(RemoteAuditException ex, RemotePeer? asks = null)
    {
        // Once for each failure: the end of each connection wants a line too, and that one's failure must not take the answer from the one that asks.
        if (Interlocked.Exchange(ref _logDown, 1) == 0)
        {
            _logger?.LogError("remote: {Why}; the remote connections are ended", ex.Message);
            EndAll("the audit log cannot be written", but: asks);
            Changed?.Invoke();
        }
        return $"the audit log of {_options.Machine} cannot be written, so there are no remote connections";
    }

    private bool LogIsUp()
    {
        if (IsLogFine())
        {
            return true;
        }
        lock (_gate)
        {
            if (IsLogFine())
            {
                return true;
            }
            // Tried now and then, and at once where another line got through.
            if (_audit.Problem is not null && _time.GetUtcNow() - _logTriedAt < TryLogAgain)
            {
                return false;
            }
            _logTriedAt = _time.GetUtcNow();
            try
            {
                // Who may connect may have changed meanwhile, without a line.
                _audit.Write(Change("The audit log can be written again", by: null) with { Why = $"every remote connection was ended when it could not be; {WhoMay()}", Doer = RemoteAuditDoers.Pilot });
                WriteEnds();
                Interlocked.Exchange(ref _logDown, 0);
            }
            catch (RemoteAuditException)
            {
                return false;
            }
        }
        // Whoever waited for it need not wait any longer.
        Changed?.Invoke();
        return true;
    }

    private bool IsLogFine() => _audit.Problem is null && Volatile.Read(ref _logDown) == 0;

    // For what has happened already, or is refused anyway: a line that cannot be written ends the connections, and changes nothing about it. Why it is not written, or null.
    private string? TryWrite(RemoteAuditEntry entry) => Try(() => _audit.Write(entry));

    private string? Try(Action write)
    {
        try
        {
            write();
            return null;
        }
        catch (RemoteAuditException ex)
        {
            return LogFailed(ex);
        }
    }

    private static RemoteAuditEntry Asked(RemotePeer peer, string what, string? sent) => new()
    {
        No = 0, At = default, Kind = RemoteAuditKinds.Request, Device = peer.Name, Key = peer.ShortKey, What = what, Sent = sent, Result = RemoteAuditResults.Allowed,
    };

    private void SayTried(LanPeerKey? device, string? name, string result, string why)
    {
        if (_tries.Take())
        {
            WriteTried(device, name, result, why, Interlocked.Exchange(ref _onlyCounted, 0));
        }
        else
        {
            Count(1);
        }
    }

    // Tries that have no line: the next line of one says how many they are, and when none comes they get a line of their own.
    private void Count(int more)
    {
        if (more > 0 && Interlocked.Add(ref _onlyCounted, more) == more)
        {
            _rest.Change(TellRestAfter, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Writes the ends that wait for the log, and how many tries were only counted since the last line of one, where there are any.</summary>
    public void TellRest()
    {
        TellEnds();
        if (Interlocked.Exchange(ref _onlyCounted, 0) is > 0 and var more)
        {
            WriteTried(null, null, RemoteAuditResults.Refused, why: null, more);
        }
    }

    private void WriteTried(LanPeerKey? device, string? name, string result, string? why, int more)
    {
        var counted = more == 0 ? null : $"{more} more {(more == 1 ? "try was" : "tries were")} only counted since the line before";
        if (TryWrite(new RemoteAuditEntry
            {
                No = 0, At = default, Kind = RemoteAuditKinds.Connect, Device = name, Key = device is null ? null : ShortOf(device), What = "Tried to connect", Result = result,
                Why = why is null || counted is null ? why ?? counted : $"{why}; {counted}",
            }) is not null)
        {
            // This one has none now either.
            Count(more + (why is null ? 0 : 1));
        }
    }

    private static RemoteAuditEntry Change(string what, string? by) => new() { No = 0, At = default, Kind = RemoteAuditKinds.Change, What = what, By = by, Result = RemoteAuditResults.Changed };

    // Null when this node has none that it can use; then no device can prove itself to it.
    private LanDeviceKey? OwnKey()
    {
        try
        {
            return DeviceKeys.For(_options.DataFolder).Read();
        }
        catch (DeviceKeyException ex)
        {
            _logger?.LogWarning("remote: {Why}", ex.Message);
            return null;
        }
    }

    public void Dispose()
    {
        _lan.Paired -= OnPaired;
        _lan.Unpaired -= OnUnpaired;
        _signIn.Changed -= OnSignIn;
        _rest.Dispose();
    }
}
