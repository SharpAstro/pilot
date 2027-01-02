using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Flights;

namespace Pilot.Node.Remote;

/// <summary>
/// Has this node wait at the relay while the person allows remote connections (#774). The node connects to the relay, so it opens no port. There it keeps a few connections waiting, each of which the relay
/// joins with a device that asks for this node, and another takes its place. How the two talk is written in SharpAstro/cloud-ops, <c>pilot/relay/README.md</c>.
/// <para>The relay is not trusted with anything. What it passes on is between this node and the device (<see cref="RemoteAccess"/>), and it could at worst pass on nothing.</para>
/// </summary>
/// <param name="relay">Where it is (<see cref="RemoteStart.Relay"/>).</param>
/// <param name="wake">Says that the network changed, so what waits is most likely dead.</param>
internal sealed class RelayLine(Uri relay, NodeOptions options, RemoteAccess access, GitHubSignIn signIn, RelayPass pass, TimeProvider time, IWakeSignal? wake = null, ILogger<RelayLine>? logger = null) : BackgroundService
{
    /// <summary>How many connections wait at once: a device that opens two finds both.</summary>
    internal const int Waiting = 2;

    /// <summary>The first word of the relay on a connection: a device is at the other end from now on.</summary>
    private static ReadOnlySpan<byte> Joined => "joined"u8;

    private static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan LongestPause = TimeSpan.FromSeconds(60);

    /// <summary>How long after a refusal it asks again: it is the person who has to do something, and they may have done it elsewhere.</summary>
    private static readonly TimeSpan AfterRefusal = TimeSpan.FromMinutes(5);

    /// <summary>What a connection lasts at least that ended for a good reason.</summary>
    private static readonly TimeSpan Lasts = TimeSpan.FromSeconds(30);

    /// <summary>The relay's word for a machine that was taken off its list while it waited.</summary>
    private const WebSocketCloseStatus OffTheList = (WebSocketCloseStatus)4003;

    private readonly RelayDoor _door = new(relay, options, signIn, pass);
    private readonly Lock _gate = new();
    private readonly (string State, string Line, DateTimeOffset? Since)[] _slots = [.. Enumerable.Repeat((RemoteStates.Connecting, "", (DateTimeOffset?)null), Waiting)];
    private readonly ConcurrentDictionary<Task, byte> _served = new();
    private CancellationTokenSource _look = new();

    // Why this machine's key cannot be read, once that was so.
    private volatile string? _noKey;

    /// <summary>How it stands with the relay: one of <see cref="RemoteStates"/>, that in words, and since when.</summary>
    public (string State, string Line, DateTimeOffset? Since) Status
    {
        get
        {
            lock (_gate)
            {
                var ready = _slots.Where(s => s.State == RemoteStates.Ready).ToArray();
                return ready.Length > 0 ? ready.MinBy(s => s.Since) : _slots.FirstOrDefault(s => s.State != RemoteStates.Connecting) is { State: not null } known ? known : _slots[0];
            }
        }
    }

    /// <summary>The step that helps when it is refused: the sign-in, or the relay's own. Null when it is not refused, and for a key that cannot be read, where the line says what to do.</summary>
    public string? Fix => Status is not { State: RemoteStates.Refused, Line: var line } || line == _noKey ? null : line == RelayDoor.NoLogin || signIn.AccountNumber is null ? SignInKeys.Check : RemoteKeys.Access;

    /// <summary>The step that has the relay let this machine in, as the settings show it.</summary>
    public SetupCheck Step()
    {
        var row = new SetupCheck { Key = RemoteKeys.Access, Title = "Registered with the relay", Ok = false, Optional = true, Line = "it connects your devices with this computer", Fix = "Request access", Runs = "reads files" };
        var (certificate, why) = pass.Read();
        using (certificate)
        {
            if (certificate is not null)
            {
                return row with
                {
                    Ok = true, Fix = pass.EndsSoonOn(certificate) is null ? null : row.Fix,
                    Line = pass.EndsSoonOn(certificate) is { } end ? $"its certificate ends on {end.ToLocalTime():d MMMM yyyy}: request access again before that" : "",
                };
            }
        }
        return why is not null ? row with { Line = $"{why}: request access again" }
            : pass.AskedAt is { } at && NameOfNode() is { } node ? row with { Line = $"requested at {at.ToLocalTime():HH:mm}. Approve it with this command, in cloud-ops", Fix = null, ByHand = [pass.Command(node)] }
            : row;
    }

    /// <summary>Asks the relay for access: makes the request that the person approves. Null when it is made; else why it is not.</summary>
    /// <param name="by">The session that does it for the person; null for the person.</param>
    public async Task<string?> AskAsync(string? by, CancellationToken cancellationToken)
    {
        try
        {
            // The name at the relay is made of the key that this machine is paired with, so there has to be one.
            await DeviceKeys.For(options.DataFolder).ReadOrMakeAsync(cancellationToken);
        }
        catch (DeviceKeyException ex)
        {
            return ex.Message;
        }
        if (access.SayAsked(by) is { } unsaid)
        {
            return unsaid;
        }
        var why = pass.Ask();
        LookAgain();
        return why;
    }

    /// <summary>What is still missing before remote connections can be allowed; null when nothing is.</summary>
    public string? Missing()
    {
        if (signIn.AccountNumber is null)
        {
            return $"{options.Machine} is not signed in with GitHub yet (pilot settings setup {SignInKeys.Check})";
        }
        var (certificate, why) = pass.Read();
        using (certificate)
        {
            return certificate is not null ? null : $"{options.Machine} is not registered with the relay yet{(why is null ? "" : $", as {why}")} (pilot settings setup {RemoteKeys.Access})";
        }
    }

    /// <summary>Tries at once what it would only try later: something has changed.</summary>
    public void LookAgain()
    {
        CancellationTokenSource before;
        lock (_gate)
        {
            (before, _look) = (_look, new CancellationTokenSource());
        }
        before.Cancel();
        before.Dispose();
    }

    private CancellationToken Look
    {
        get
        {
            lock (_gate)
            {
                return _look.Token;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await access.SayStartedAsync(stoppingToken);
        access.Changed += LookAgain;
        using var network = wake?.Subscribe(LookAgain);
        try
        {
            await Task.WhenAll(Enumerable.Range(0, Waiting).Select(slot => KeepWaitingAsync(slot, stoppingToken)));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The node stops.
        }
        finally
        {
            access.Changed -= LookAgain;
            access.Approvals.Withdraw(device: null, "pilot stopped");
            access.Approvals.EndSession(device: null, "pilot stopped", doer: RemoteAuditDoers.Pilot);
            // Each says in the audit log that it ended.
            await Task.WhenAll(_served.Keys);
            access.TellRest();
        }
    }

    // One of the connections that wait: opens it, waits for a device, hands that over and begins again.
    private async Task KeepWaitingAsync(int slot, CancellationToken stopping)
    {
        var pause = FirstPause;
        while (!stopping.IsCancellationRequested)
        {
            var look = Look;
            var wait = Timeout.InfiniteTimeSpan;
            if (access.IsOpen)
            {
                var (state, line, again) = await TryToWaitAsync(slot, look, stopping);
                if (state is null)
                {
                    pause = FirstPause;
                    continue;
                }
                wait = again ?? Jittered(pause);
                pause = again is null ? TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, LongestPause.Ticks)) : FirstPause;
                Say(slot, state, line, state == RemoteStates.NoNetwork ? $"{line}, next try in {Math.Max(1, (int)wait.TotalSeconds)} s" : line);
            }
            else
            {
                Set(slot, RemoteStates.Connecting, "", null);
                // Tries the log again now and then.
                wait = access.On ? TimeSpan.FromSeconds(30) : Timeout.InfiniteTimeSpan;
            }
            using var either = CancellationTokenSource.CreateLinkedTokenSource(look, stopping);
            try
            {
                await Task.Delay(wait, time, either.Token);
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                pause = FirstPause;
            }
        }
    }

    private static TimeSpan Jittered(TimeSpan pause) => pause * (0.8 + 0.4 * Random.Shared.NextDouble());

    // One try, whatever goes wrong in it: an error that got out of the loop would stop the whole node, and again at each start, as the switch stays on.
    private async Task<(string? State, string Line, TimeSpan? Again)> TryToWaitAsync(int slot, CancellationToken look, CancellationToken stopping)
    {
        try
        {
            return await WaitForDeviceAsync(slot, look, stopping);
        }
        catch (DeviceKeyException ex)
        {
            _noKey = ex.Message;
            return (RemoteStates.Refused, ex.Message, AfterRefusal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            var why = $"It failed: {PlainText.Line(ex.Message)}";
            lock (_gate)
            {
                // Once, and not at every try.
                if (!_slots[slot].Line.StartsWith(why, StringComparison.Ordinal))
                {
                    logger?.LogError(ex, "remote: the wait at the relay failed");
                }
            }
            return (RemoteStates.NoNetwork, why, null);
        }
    }

    // Null once a device came, or the connection has to be opened anew at once; else how it failed, and when to try again if not after the usual pause.
    private async Task<(string? State, string Line, TimeSpan? Again)> WaitForDeviceAsync(int slot, CancellationToken look, CancellationToken stopping)
    {
        using var ends = CancellationTokenSource.CreateLinkedTokenSource(look, stopping);
        RelayPlace place;
        try
        {
            place = await _door.OpenAsync(static own => $"wait/{RemoteStart.NameOf(own)}", ends.Token);
        }
        catch (OperationCanceledException) when (look.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            return (null, "", null);
        }
        if (place.Socket is not { } socket)
        {
            return (place.State, place.Line, place.State == RemoteStates.Refused ? AfterRefusal : null);
        }
        var handed = false;
        try
        {
            var opened = time.GetTimestamp();
            Set(slot, RemoteStates.Ready, "", time.GetUtcNow());
            if (await IsJoinedAsync(socket, ends.Token))
            {
                handed = true;
                Serve(place, stopping);
                return (null, "", null);
            }
            if (socket.CloseStatus is OffTheList)
            {
                return (RemoteStates.Refused, RelayDoor.RefusedHere, AfterRefusal);
            }
            // Its login was over, or the relay began anew: it is opened again, with a new login where that is due. One that ended at once is no such case, and is not opened as fast as it ends.
            return time.GetElapsedTime(opened) < Lasts ? (RemoteStates.NoNetwork, "The relay ended the connection", null) : (null, "", null);
        }
        catch (OperationCanceledException) when (look.IsCancellationRequested && !stopping.IsCancellationRequested)
        {
            return (null, "", null);
        }
        finally
        {
            if (!handed)
            {
                place.Dispose();
            }
        }
    }

    // True once a device is at the other end; false when the connection ended first.
    internal static async Task<bool> IsJoinedAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var word = new byte[16];
        try
        {
            var said = await socket.ReceiveAsync(word.AsMemory(), cancellationToken);
            return said is { MessageType: WebSocketMessageType.Text, EndOfMessage: true } && word.AsSpan(0, said.Count).SequenceEqual(Joined);
        }
        // A connection that died with its network ends the receive as cancelled, by the keep-alive and not by anybody here.
        catch (Exception ex) when (ex is WebSocketException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    // Beside the loop, which has the next one wait meanwhile.
    private void Serve(RelayPlace place, CancellationToken stopping)
    {
        var serving = ServeAsync(place, stopping);
        _served[serving] = 0;
        _ = serving.ContinueWith(done => _served.TryRemove(done, out _), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task ServeAsync(RelayPlace place, CancellationToken stopping)
    {
        try
        {
            await access.ServeAsync(place.Stream(), stopping);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "remote: a connection failed");
        }
        finally
        {
            place.Dispose();
        }
    }

    private void Set(int slot, string state, string line, DateTimeOffset? since)
    {
        lock (_gate)
        {
            _slots[slot] = (state, line, since);
        }
    }

    // The log has each new state once, and not every try.
    private void Say(int slot, string state, string what, string line)
    {
        lock (_gate)
        {
            var before = _slots[slot];
            var isNew = before.State != state || !before.Line.StartsWith(what, StringComparison.Ordinal);
            _slots[slot] = (state, line, isNew ? time.GetUtcNow() : before.Since);
            if (slot == 0 && isNew)
            {
                logger?.LogWarning("remote: {What}", what);
            }
        }
    }

    private string? NameOfNode()
    {
        try
        {
            return DeviceKeys.For(options.DataFolder).Read() is { } own ? RemoteStart.NameOf(own.Public) : null;
        }
        catch (DeviceKeyException)
        {
            return null;
        }
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            _look.Dispose();
        }
        base.Dispose();
    }
}
