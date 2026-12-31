using System.Collections.Concurrent;
using System.Text.Json;
using LAN.Lib;
using Microsoft.AspNetCore.Http.Features;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// Reads the node's grants as it starts (<see cref="NodeLan.EnsureLoadedAsync"/>), and takes out what an older pilot left of its tokens, those it had given and those it held (<see cref="NodeLan.EndHeldTokens"/>): at
/// start, and not with the first command that fails for want of one. A file that cannot be read does not stop the node.
/// </summary>
internal sealed class GrantsAtStart(NodeLan lan, ILogger<GrantsAtStart> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await lan.EnsureLoadedAsync(cancellationToken);
            lan.Sweep();
        }
        // What a damaged file, a newer pilot's or one that cannot be opened throws. Nothing counts as loaded then, so the next command from the network reads it again.
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "grants: {File} could not be read; nobody is granted anything until it can be", lan.GrantsFile);
        }
        lan.EndHeldTokens();
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The node on the LAN (<c>--lan</c>): to see what goes on here and to command it, another machine needs a grant, and there is one way to it. The two are paired (NodeLan.Pairing.cs): a person types the code of
/// each on the other, the grant is of the machine's key, and everything between them is encrypted. That holds on any network, and inside SSH, where it is the only way to a node that listens on its own loopback alone
/// (<see cref="OverSshAlone"/>): others on that machine reach the port as well. What a machine sends goes out under what it is called here (<see cref="NameOf"/>). The rules are
/// LAN.Lib's (<see cref="LanInvites{T}"/>: one ask at a time, alive only while its asker polls; <see cref="LanGrants"/>), lifted out of the chess lobby so pilot keeps them rather
/// than a copy.
/// </summary>
/// <param name="work">What other machines have this node go on with, which ends with their grants; null in a test that has none.</param>
public sealed partial class NodeLan(NodeState state, NodeOptions options, TimeProvider time, ILogger<NodeLan>? logger = null, IWorkOfMachines? work = null) : IDisposable
{
    /// <summary>Where a request from the LAN keeps what the machine is called whose grant it came with, for the commands route.</summary>
    public const string GrantNameKey = "pilot.grant";

    /// <summary>Where it keeps that machine's key (<see cref="CommandRequest.Machine"/>).</summary>
    public const string GrantMachineKey = "pilot.grant.machine";

    /// <summary>How long an ask lives without its asker reading its ticket: a client polls every second or two.</summary>
    public static readonly TimeSpan PresenceLapse = TimeSpan.FromSeconds(30);

    private readonly LanInvites<string> _asks = new(time, PresenceLapse);
    private readonly LanGrants _grants = new(new LanGrantFile(GrantsIn(options)), time);
    private readonly string _heldFile = HeldGrantFile.In(options.DataFolder);
    private readonly SshNodeFile _sshNodes = SshNodeFile.In(options.DataFolder);
    // What other machines are reading now, each with whose grant lets it (HolderOf).
    private readonly ConcurrentDictionary<HttpContext, (string Holder, IHttpRequestLifetimeFeature Request)> _reads = new();
    private readonly SemaphoreSlim _loaded = new(1, 1);
    private bool _isLoaded;
    private ITimer? _sweep;

    /// <summary>How often an ask whose asker stopped reading its ticket is looked for, so its card closes with it.</summary>
    public static readonly TimeSpan SweepEvery = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Closes the ask card once no ask waits: an asker that gave up (pilot connect stops after a while) never reads its
    /// ticket again, so without this its card stayed open, and its Allow pointed at an ask long gone (SE1's ask on DE1,
    /// 2026-10-23: refused an hour later, and a second ask folded into the stale card). Started on the first ask.
    /// </summary>
    public void Sweep()
    {
        EndPairing();
        if (_asks.Pending is null && state.Cards(openOnly: true).Any(c => c.Kind == CardKinds.PairAsked))
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the asker went away", CardKinds.PairAsked);
        }
        // Left open by a node that stopped in the middle: a pairing ends with it.
        if (Volatile.Read(ref _asking) is not { Over: false } && state.Cards(openOnly: true).Any(c => c.Kind == CardKinds.PairCode))
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the pairing ended", CardKinds.PairCode);
        }
        if (_agreed.IsEmpty && state.Cards(openOnly: true).Any(c => c.Kind == CardKinds.PairReply))
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the pairing ended", CardKinds.PairReply);
        }
    }

    private void StartSweeping() => _sweep ??= time.CreateTimer(_ => Sweep(), null, SweepEvery, SweepEvery);

    /// <summary>
    /// Whether other machines reach this node over SSH alone, as it listens on this machine's loopback only (<c>lan-loopback</c>). It is commanded and does not command back, so it is in no fleet.
    /// </summary>
    public bool OverSshAlone => options.LanLoopbackOnly;

    /// <summary>The file the node's grants are kept in.</summary>
    public string GrantsFile => GrantsIn(options);

    private static string GrantsIn(NodeOptions options) => Path.Combine(options.DataFolder, "grants.json");

    /// <summary>What a machine is told that asks this node without saying what it is called.</summary>
    public const string SaysNoName = $"An ask says what its machine is called, {MachinePrefixes.Form}. A pilot that says something else is older than this one: update it there (pilot update) and ask again";

    /// <summary>Whether a request came over TCP, from the LAN (or this machine's loopback), rather than the node's socket.</summary>
    public static bool IsRemote(HttpContext context) => context.Connection.RemoteIpAddress is not null;

    /// <summary>The port other machines pair with this node on, and reach it on (<see cref="NodeInfo.LanPort"/>); null when none can.</summary>
    public int? Port => options.Lan && !OverSshAlone ? options.LanPort : null;

    /// <summary>What this node says of itself to a machine it does not let in: what the pairing needs, and what it announces on the network anyway.</summary>
    public NodeInfo OpenInfo() => new()
    {
        Unpaired = true,
        WireVersion = NodeWire.Version,
        MachineName = Environment.MachineName,
        MachinePrefix = options.Machine,
        CanPair = options.Lan,
        LanPort = Port,
        Version = "",
        ProcessId = 0,
        StartedAt = default,
        DataFolder = "",
        SocketPath = "",
        Stream = "",
    };

    public async Task EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_isLoaded)
        {
            return;
        }
        await _loaded.WaitAsync(cancellationToken);
        try
        {
            if (!_isLoaded)
            {
                await _grants.LoadAsync(cancellationToken);
                await EndTokensAsync(cancellationToken);
                _isLoaded = true;
                OpenFleet();
            }
        }
        finally
        {
            _loaded.Release();
        }
    }

    // What an older pilot let other machines in by. No token is taken (VerifyAsync), so none stays in the list as if it were good for something.
    private async Task EndTokensAsync(CancellationToken cancellationToken)
    {
        foreach (var token in _grants.All.Where(g => g.PeerKey is null).ToArray())
        {
            var name = NameOf(token);
            try
            {
                await _grants.RevokeAsync(token.Id, cancellationToken);
                SayPairAgain(name, $"{name} commanded this machine", $"on {name}, with Pair on this machine's row of its Fleet page or with pilot connect <host:port>");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "grants: the token of {Name} could not be taken out of the list; it is not taken all the same", name);
            }
        }
    }

    /// <summary>
    /// Takes the tokens out of what this machine's user holds for other nodes, which an older pilot kept there for those over SSH, and says for each node how the two are paired. With them goes an ask for one that was
    /// waiting here.
    /// </summary>
    internal void EndHeldTokens()
    {
        const string AskedForOne = "grant-asked";
        if (state.Cards(openOnly: true).Any(c => c.Kind == AskedForOne))
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "no node gives a token any more: the asker pairs with this machine instead", AskedForOne);
        }
        try
        {
            var ssh = _sshNodes.Read();
            foreach (var held in new HeldGrantFile(_heldFile).DropTokens())
            {
                var forward = ssh.FirstOrDefault(n => held.Name is null ? Same(n.Local, held.Address) : Same(n.Name, held.Name));
                var at = NodeClient.IsEndpoint(forward?.Local ?? held.Address, out var endpoint, out var named) && named is null ? endpoint : null;
                // An older pilot kept whatever a node called itself, and this is shown.
                var name = MachinePrefixes.Normalise(forward?.Name ?? held.Name) ?? (at is null ? "a node" : $"the node at {at}");
                SayPairAgain(name, $"This machine commanded {name}", $"here, with Pair on its row of the Fleet page or with pilot connect {at ?? "<host:port>"}");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // They stay where they are, of no use to anybody, until the next start.
            logger?.LogWarning(ex, "grants: {File} could not be written, so the tokens in it stay there; none is sent to anybody", _heldFile);
        }
    }

    // One text for both, as the person reads it on a line and in the log.
    private void SayPairAgain(string name, string what, string how)
    {
        var title = $"{char.ToUpperInvariant(name[0])}{name[1..]} and this machine have to be paired now";
        var detail = $"{what} by a token, which no node takes any more. Pair the two {how}: each then shows a code to type on the other, and all that they say to each other is encrypted.";
        logger?.LogInformation("grants: {Title}. {Detail}", title, detail);
        state.RaiseCard(CardBin.Handled, CardKinds.PairAgain, Verbs.NodeTarget, title, detail);
    }

    /// <summary>
    /// The grant a request comes with, or null: that of the machine which proved its key, on an encrypted connection (<see cref="SealedPeer"/>), and nothing that a request says of itself.
    /// Asked for every request, so a pairing taken back ends at once, on connections that are open too.
    /// </summary>
    public async Task<LanGrant?> VerifyAsync(HttpContext context)
    {
        var grant = await FindAsync(context);
        context.Features.Get<LanPlaces.Place>()?.LetIn(grant is not null);
        return grant;
    }

    private async Task<LanGrant?> FindAsync(HttpContext context)
    {
        await EnsureLoadedAsync(context.RequestAborted);
        return context.Features.Get<SealedPeer>() is { } peer && _grants.TryFind(peer.Key, out var grant) ? grant : null;
    }

    /// <summary>
    /// <see cref="VerifyAsync"/> for a request that reads, which then ends when its grant does (<see cref="EndGrantAsync"/>): a window keeps the event stream open for days, and a machine that is
    /// not let in any more is to see nothing more either.
    /// </summary>
    public async Task<LanGrant?> VerifyReadAsync(HttpContext context)
    {
        if (await VerifyAsync(context) is not { } grant)
        {
            return null;
        }
        _reads[context] = (HolderOf(grant), context.Features.GetRequiredFeature<IHttpRequestLifetimeFeature>());
        context.Response.OnCompleted(() =>
        {
            _reads.TryRemove(context, out _);
            return Task.CompletedTask;
        });
        // Once more, as one taken back before this was in the list has not ended it.
        return await VerifyAsync(context);
    }

    // Whose a grant is: the machine's key, as one that is paired anew gets another grant and may read on.
    private static string HolderOf(LanGrant grant) => grant.PeerKey?.ToString() ?? grant.Id;

    // Takes a grant back, the one way it is done here: what its machine is reading just now ends with it, and what it has the node go on with. False when there is no such grant.
    private async Task<bool> EndGrantAsync(string id, PairingDoer by, CancellationToken cancellationToken)
    {
        var grant = _grants.All.FirstOrDefault(g => g.Id == id);
        var holder = grant is null ? id : HolderOf(grant);
        if (!await _grants.RevokeAsync(id, cancellationToken))
        {
            return false;
        }
        foreach (var read in _reads.Values.Where(r => r.Holder == holder))
        {
            read.Request.Abort();
        }
        if (grant?.PeerKey is not { } unpaired)
        {
            return true;
        }
        var name = _fleet.Roll.Machines.GetValueOrDefault(holder)?.Name ?? NameOf(grant);
        Unpaired?.Invoke(unpaired, name, by);
        if (work is not null)
        {
            var (jobs, schedules) = work.End(holder, name);
            if (jobs.Count + schedules.Count > 0)
            {
                string[] what = [.. jobs.Count == 0 ? [] : new[] { $"{(jobs.Count == 1 ? "job" : "jobs")} {string.Join(", ", jobs)}" }, .. schedules.Count == 0 ? [] : new[] { $"{(schedules.Count == 1 ? "schedule" : "schedules")} {string.Join(", ", schedules)}" }];
                state.RaiseCard(CardBin.Handled, CardKinds.MachineWorkEnded, Verbs.NodeTarget, $"What {name} had going here was stopped",
                    $"{name} may not command this machine any more, so {string.Join(" and ", what)}, which it had asked for, ended. Start again what you still want (pilot run, pilot schedule).");
            }
        }
        return true;
    }

    // Lets a machine command this one, the one way it is done here.
    private async Task GrantAsync(string name, LanPeerKey peer, PairingDoer by, CancellationToken cancellationToken)
    {
        var isNew = !_grants.TryFind(peer, out _);
        await _grants.GrantAsync(name, peer, cancellationToken);
        if (isNew)
        {
            Paired?.Invoke(peer, name, by);
        }
    }

    /// <summary>Called when a machine was paired that was not before: its key, what it is called here, and who did it.</summary>
    internal event Action<LanPeerKey, string, PairingDoer>? Paired;

    /// <summary>Called when a pairing was taken back, with the same.</summary>
    internal event Action<LanPeerKey, string, PairingDoer>? Unpaired;

    /// <summary>The machines that are paired with this one, each by its key and what it is called here.</summary>
    internal async Task<(LanPeerKey Key, string Name)[]> PairedAsync(CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        return PairedNow();
    }

    /// <summary>The same, once they are loaded (<see cref="EnsureLoadedAsync"/>).</summary>
    internal (LanPeerKey Key, string Name)[] PairedNow()
    {
        var held = new HeldGrantFile(_heldFile).Read();
        return [.. _grants.All.Where(g => g.PeerKey is not null).Select(g => (g.PeerKey ?? throw new InvalidOperationException("a pairing without a key"), NameOf(g, held)))
            .DistinctBy(p => p.Item1).OrderBy(p => p.Item2, StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>What the machine with the key <paramref name="peer"/> is called here; null when it is not paired with this one.</summary>
    internal async Task<string?> NameOfPairedAsync(LanPeerKey peer, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        return _grants.TryFind(peer, out var grant) ? NameOf(grant) : null;
    }

    /// <summary>Whether the machine with the key <paramref name="peer"/> is paired with this one now.</summary>
    internal bool IsPaired(LanPeerKey peer) => _isLoaded && _grants.TryFind(peer, out _);

    /// <summary>Where an ask stands; its asker is still there, as it reads.</summary>
    public GrantTicket Ticket(string id)
    {
        _asks.Seen(id);
        EndPairing();
        var outcome = _asks.OutcomeOf(id);
        if (outcome is LanInviteOutcome.Withdrawn or LanInviteOutcome.Unknown && _asks.Pending is null)
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the asker went away", CardKinds.PairAsked);
        }
        return new GrantTicket { Id = id, Outcome = outcome.ToString().ToLowerInvariant() };
    }

    /// <summary>
    /// <c>answer-grant node &lt;id&gt; deny</c>, from this machine: null when done, else why not. It refuses or stops a pairing, whichever of the two machines asked. Nothing allows one but its codes (<see cref="TypeAsync"/>).
    /// </summary>
    public string? Refuse(string id)
    {
        if (Stop(id) || StopAgreed(id))
        {
            return null;
        }
        EndPairing();
        return _asks.Answer(id, false) is null ? "that ask is not waiting any more: its asker went away, or it was answered" : null;
    }

    /// <summary>
    /// <c>revoke-grant node &lt;grant id&gt;</c>. A machine of the fleet is taken out of it, on every machine of it: any of them could let it in here again. Why nothing was revoked, or null; and for a machine of
    /// the fleet what came of it.
    /// </summary>
    /// <param name="session">The session that does it for this machine's person; null for the person.</param>
    public async Task<(string? Error, string? Way)> RevokeAsync(string id, string? session, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        if (_grants.All.FirstOrDefault(g => g.Id == id) is { PeerKey: { } peer } && await TakeOutAsync(peer, new PairingDoer(session), cancellationToken) is { } way)
        {
            return (null, way);
        }
        return (await EndGrantAsync(id, new PairingDoer(session), cancellationToken) ? null : $"there is no grant {id}", null);
    }

    /// <summary>
    /// What the machine is called that a grant is of: as the fleet has it, else as it asked. One that asked before machines were called by one name only is found by its key, and for one that nothing else is known
    /// of the name is made of its computer's (it asked as <c>user@computer</c>).
    /// </summary>
    /// <param name="held">What is held for other machines, for a caller that has read it already.</param>
    public string NameOf(LanGrant grant, IReadOnlyList<HeldGrant>? held = null)
    {
        if (grant.PeerKey?.ToString() is { } peer && Members() is var (roll, others, _) && others.Any(m => m.Key == peer) && roll.NameOf(peer) is { } name)
        {
            return name;
        }
        return MachinePrefixes.Normalise(grant.Label) ?? (grant.PeerKey is { } key ? HeldFor(key, held ?? new HeldGrantFile(_heldFile).Read())?.Name : null)
            ?? MachinePrefixes.FromName(grant.Label[(grant.Label.LastIndexOf('@') + 1)..]);
    }

    public async Task<GrantInfo[]> GrantsAsync(CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        var held = new HeldGrantFile(_heldFile).Read();
        return [.. _grants.All.Where(g => g.PeerKey is not null).Select(g =>
        {
            var (on, along) = FleetOf(g.PeerKey);
            return new GrantInfo { Id = g.Id, Name = NameOf(g, held), GrantedAt = g.GrantedAt, Key = g.PeerKey?.ToString(), Fleet = on, Along = along };
        })];
    }

    public void Dispose()
    {
        _ends.Cancel();
        _ends.Dispose();
        _sweep?.Dispose();
        _askingGate.Dispose();
        _grants.Dispose();
        _loaded.Dispose();
        _fleetGate.Dispose();
    }
}

/// <summary>Who pairs a machine with this one, or takes that back.</summary>
/// <param name="Session">The session that does it for this machine's person; null for the person.</param>
/// <param name="Other">One of <see cref="RemoteAuditDoers"/> where nobody does it at this machine.</param>
internal readonly record struct PairingDoer(string? Session = null, string? Other = null)
{
    public static readonly PairingDoer Person = new();

    public static readonly PairingDoer Fleet = new(Other: RemoteAuditDoers.Fleet);

    /// <summary>What could not be written when somebody did it, and is made up for: who that was is not known any more.</summary>
    public static readonly PairingDoer Pilot = new(Other: RemoteAuditDoers.Pilot);
}
