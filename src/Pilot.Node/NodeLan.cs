using System.Collections.Concurrent;
using System.Text.Json;
using LAN.Lib;
using Microsoft.AspNetCore.Http.Features;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>Reads the node's grants as it starts (<see cref="NodeLan.EnsureLoadedAsync"/>), which ends the tokens a node on the network may not keep: at start, not on the first command from the LAN, as nobody may ever send one. A file that cannot be read does not stop the node.</summary>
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
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The node on the LAN (<c>--lan</c>): to see what goes on here and to command it, another machine needs a grant. A client there asks
/// (<c>POST /api/v1/grants</c>), which rings a card here with Allow and Deny. An Allow grants it by its key: the two are paired, and
/// everything between them is encrypted (NodeLan.Pairing.cs). Only a node that listens on loopback alone, to be reached over SSH, grants by a bearer token instead,
/// which its asker reads back once and sends with every command (<see cref="GivesTokens"/>). What a machine sends goes out under what it is called here (<see cref="NameOf"/>). The rules are
/// LAN.Lib's (<see cref="LanInvites{T}"/>: one ask at a time, alive only while its asker polls; <see cref="LanGrants"/>:
/// tokens kept as hashes, checked in constant time, revoked), lifted out of the chess lobby so pilot keeps them rather
/// than a copy.
/// </summary>
/// <param name="work">What other machines have this node go on with, which ends with their grants; null in a test that has none.</param>
public sealed partial class NodeLan(NodeState state, NodeOptions options, TimeProvider time, ILogger<NodeLan>? logger = null, IWorkOfMachines? work = null) : IDisposable
{
    public const string AskedKind = "grant-asked";

    /// <summary>Where a request from the LAN keeps what the machine is called whose grant it came with, for the commands route.</summary>
    public const string GrantNameKey = "pilot.grant";

    /// <summary>Where it keeps that machine's key (<see cref="CommandRequest.Machine"/>).</summary>
    public const string GrantMachineKey = "pilot.grant.machine";

    /// <summary>How long an ask lives without its asker reading its ticket: a client polls every second or two.</summary>
    public static readonly TimeSpan PresenceLapse = TimeSpan.FromSeconds(30);

    private readonly LanInvites<string> _asks = new(time, PresenceLapse);
    private readonly LanGrants _grants = new(new LanGrantFile(GrantsIn(options)), time);
    private readonly string _heldFile = HeldGrantFile.In(options.DataFolder);
    private readonly ConcurrentDictionary<string, string> _issued = new(StringComparer.Ordinal);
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
        if (_asks.Pending is null && state.Cards(openOnly: true).Any(c => c.Kind is AskedKind or CardKinds.PairAsked))
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the asker went away", AskedKind, CardKinds.PairAsked);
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
    /// Whether this node gives out tokens and takes them: only one that listens on this machine's loopback alone (<c>lan-loopback</c>), so that whoever reaches it comes over SSH.
    /// A token goes along with every request, and on the network anybody could read it there and use it, for as long as it is good.
    /// </summary>
    public bool GivesTokens => options.LanLoopbackOnly;

    /// <summary>The file the node's grants are kept in.</summary>
    public string GrantsFile => GrantsIn(options);

    private static string GrantsIn(NodeOptions options) => Path.Combine(options.DataFolder, "grants.json");

    /// <summary>What a machine is told that asks this node for a token, or comes with one, while it is on the network.</summary>
    public const string PairInstead = "this node is on the network, where anybody could read a token, so it gives none and takes none: pair the two machines instead "
        + "(pilot connect <host:port>, or Pair on its Fleet row), after an update of the pilot that is too old for it";

    /// <summary>What a machine is told that asks this node without saying what it is called.</summary>
    public const string SaysNoName = $"An ask says what its machine is called, {MachinePrefixes.Form}. A pilot that says something else is older than this one: update it there (pilot update) and ask again";

    /// <summary>Whether a request came over TCP, from the LAN (or this machine's loopback), rather than the node's socket.</summary>
    public static bool IsRemote(HttpContext context) => context.Connection.RemoteIpAddress is not null;

    /// <summary>The port other machines pair with this node on, and reach it on (<see cref="NodeInfo.LanPort"/>); null when none can.</summary>
    public int? Port => options.Lan && !GivesTokens ? options.LanPort : null;

    /// <summary>What this node says of itself to a machine it does not let in: what the pairing needs, and what it announces on the network anyway.</summary>
    public NodeInfo OpenInfo() => new()
    {
        Unpaired = true,
        WireVersion = NodeWire.Version,
        MachineName = Environment.MachineName,
        MachinePrefix = options.Machine,
        CanPair = options.Lan,
        GivesTokens = options.Lan && GivesTokens,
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
                if (!GivesTokens)
                {
                    await EndTokensAsync(cancellationToken);
                }
                _isLoaded = true;
                OpenFleet();
            }
        }
        finally
        {
            _loaded.Release();
        }
    }

    // What is left of the time when tokens were given on the network: none is taken there (VerifyAsync), so none stays in the list as if it were good for something.
    private async Task EndTokensAsync(CancellationToken cancellationToken)
    {
        foreach (var token in _grants.All.Where(g => g.PeerKey is null).ToArray())
        {
            try
            {
                await EndGrantAsync(token.Id, cancellationToken);
                logger?.LogInformation("grants: the token of {Label}, given {GrantedAt:yyyy-MM-dd}, has ended: this node takes none on the network; that machine pairs with it to command it again",
                    token.Label, token.GrantedAt.ToLocalTime());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger?.LogWarning(ex, "grants: the token of {Label} could not be taken out of the list; it is not taken all the same", token.Label);
            }
        }
    }

    /// <summary>
    /// The grant a request comes with, or null: the one of the machine that proved its key, on an encrypted connection (<see cref="SealedPeer"/>), else, on a node that takes
    /// tokens (<see cref="GivesTokens"/>), the one its bearer token names. Asked for every request, so a pairing taken back ends at once, on connections that are open too.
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
        if (context.Features.Get<SealedPeer>() is { } peer)
        {
            // A token beside the key gives nothing.
            if (!_grants.TryFind(peer.Key, out var paired))
            {
                return null;
            }
            // From a paired machine it is the one it had before (NodeClient.CompletePairingAsync), handed back to end here too, as nothing sends it any more.
            if (_grants.TryVerify(NodeAccessGate.BearerToken(context), out var before))
            {
                await EndGrantAsync(before.Id, context.RequestAborted);
            }
            return paired;
        }
        return GivesTokens && _grants.TryVerify(NodeAccessGate.BearerToken(context), out var grant) ? grant : null;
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

    // Whose a grant is: the machine's key, as one that is paired anew gets another grant and may read on, else the token's own id.
    private static string HolderOf(LanGrant grant) => grant.PeerKey?.ToString() ?? grant.Id;

    // Takes a grant back, the one way it is done here: what its machine is reading just now ends with it, and what it has the node go on with. False when there is no such grant.
    private async Task<bool> EndGrantAsync(string id, CancellationToken cancellationToken)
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
        if (grant?.PeerKey?.ToString() is { } machine && work is not null)
        {
            var name = _fleet.Roll.Machines.GetValueOrDefault(machine)?.Name ?? NameOf(grant);
            var (jobs, schedules) = work.End(machine, name);
            if (jobs.Count + schedules.Count > 0)
            {
                string[] what = [.. jobs.Count == 0 ? [] : new[] { $"{(jobs.Count == 1 ? "job" : "jobs")} {string.Join(", ", jobs)}" }, .. schedules.Count == 0 ? [] : new[] { $"{(schedules.Count == 1 ? "schedule" : "schedules")} {string.Join(", ", schedules)}" }];
                state.RaiseCard(CardBin.Handled, CardKinds.MachineWorkEnded, Verbs.NodeTarget, $"What {name} had going here was stopped",
                    $"{name} may not command this machine any more, so {string.Join(" and ", what)}, which it had asked for, ended. Start again what you still want (pilot run, pilot schedule).");
            }
        }
        return true;
    }

    /// <summary>An ask for control with a token, from the machine called <paramref name="name"/>: its ticket. Refused on the network (<see cref="GivesTokens"/>), and while another ask waits.</summary>
    public ResponseEnvelope<GrantTicket> Ask(string? name)
    {
        if (!GivesTokens)
        {
            return ResponseEnvelope<GrantTicket>.Fail(PairInstead, 403);
        }
        name = MachinePrefixes.Normalise(name);
        if (name is null)
        {
            return ResponseEnvelope<GrantTicket>.Fail(SaysNoName);
        }
        if (!_asks.TryOffer(name, name, out var invite))
        {
            return AnotherWaits();
        }
        // A card of an earlier ask is the earlier ask's: its Allow names that ask. Closed, so this one gets its own.
        state.CloseCardsAbout(Verbs.NodeTarget, "a newer ask came", AskedKind, CardKinds.PairAsked);
        StartSweeping();
        var card = state.RaiseCard(CardBin.Ring, AskedKind, Verbs.NodeTarget, $"{name} asks to fly flights on this node",
            $"It asks over SSH (pilot nodes add), which encrypts what it sends. Allowing lets it run any command here as {name}/… until you revoke it (pilot grants); refusing turns it away.",
            [
                new CardChoice { Label = $"Allow {name} to run commands", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [invite.Id, "allow"] },
                new CardChoice { Label = $"Refuse {name}", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [invite.Id, "deny"] },
            ], cause: invite.Id);
        return ResponseEnvelope<GrantTicket>.Ok(new GrantTicket { Id = invite.Id, Outcome = "pending", Card = card.Id });
    }

    /// <summary>Where an ask stands; its asker is still there, as it reads. The token comes with the first read after an Allow.</summary>
    public GrantTicket Ticket(string id)
    {
        _asks.Seen(id);
        EndPairing();
        var outcome = _asks.OutcomeOf(id);
        if (outcome is LanInviteOutcome.Withdrawn or LanInviteOutcome.Unknown && _asks.Pending is null)
        {
            state.CloseCardsAbout(Verbs.NodeTarget, "the asker went away", AskedKind, CardKinds.PairAsked);
        }
        return new GrantTicket
        {
            Id = id,
            Outcome = outcome.ToString().ToLowerInvariant(),
            Token = outcome == LanInviteOutcome.Accepted && _issued.TryRemove(id, out var token) ? token : null,
        };
    }

    /// <summary><c>answer-grant node &lt;id&gt; allow|deny</c>, from this machine: null when done, else why not. A pairing is refused or stopped by it, and allowed by its code only (<see cref="TypeAsync"/>).</summary>
    public async Task<string?> AnswerAsync(string id, bool allow, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        if (allow && (PairingOf(id) is not null || AskingOf(id) is not null))
        {
            return "two machines are paired by their codes: type the one that the other machine shows";
        }
        if (!allow && (Stop(id) || StopAgreed(id)))
        {
            return null;
        }
        EndPairing();
        if (_asks.Answer(id, allow) is not { } invite)
        {
            return "that ask is not waiting any more: its asker went away, or it was answered";
        }
        if (allow)
        {
            var issued = await _grants.GrantAsync(invite.Payload, cancellationToken);
            _issued[id] = issued.Token;
        }
        return null;
    }

    /// <summary>
    /// <c>revoke-grant node &lt;grant id&gt;</c>. A machine of the fleet is taken out of it, on every machine of it: any of them could let it in here again. Why nothing was revoked, or null; and for a machine of
    /// the fleet what came of it.
    /// </summary>
    public async Task<(string? Error, string? Way)> RevokeAsync(string id, CancellationToken cancellationToken)
    {
        await EnsureLoadedAsync(cancellationToken);
        if (_grants.All.FirstOrDefault(g => g.Id == id) is { PeerKey: { } peer } && await TakeOutAsync(peer, cancellationToken) is { } way)
        {
            return (null, way);
        }
        return (await EndGrantAsync(id, cancellationToken) ? null : $"there is no grant {id}", null);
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
        return [.. _grants.All.Select(g =>
        {
            var (on, along) = FleetOf(g.PeerKey);
            return new GrantInfo { Id = g.Id, Name = NameOf(g, held), GrantedAt = g.GrantedAt, Paired = g.PeerKey is not null, Key = g.PeerKey?.ToString(), Fleet = on, Along = along };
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
