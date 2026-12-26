using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;

namespace Pilot.Node;

/// <summary>
/// The asking side of a pairing (NodeLan.Pairing.cs has the asked one): this node asks another, shows the code to type over there, and takes the one that the other machine then shows. The node does it and no program that
/// is started for it, so that the person has one place to type it, whoever asked, and no program is told more than what is on the card.
/// </summary>
public sealed partial class NodeLan
{
    /// <summary>How long the first encrypted requests may take.</summary>
    private static readonly TimeSpan FirstRequests = TimeSpan.FromSeconds(20);

    // Counted in a file beside what is held, so that a node that starts again does not start the count over.
    private readonly LanPairingLimit _codesShown = new(time, Path.Combine(options.DataFolder, "pairing-codes.txt"));
    private readonly SemaphoreSlim _askingGate = new(1, 1);
    private readonly CancellationTokenSource _ends = new();
    private Asking? _asking;

    private Asking? AskingOf(string id) => Volatile.Read(ref _asking) is { Over: false } asking && asking.Id == id ? asking : null;

    // Not a record: what it holds is not to be printed by accident.
    private sealed class Asking(string id, string name, string endpoint, LanPairingCandidate who, bool bothWays, string? oneWay, string card, DateTimeOffset at)
    {
        public string Id => id;

        /// <summary>What the asked machine is called.</summary>
        public string Name => name;

        public string Endpoint => endpoint;

        public LanPeerKey Peer => who.Peer;

        public LanCodeEntry Entry { get; } = new(who.Reply);

        public bool BothWays => bothWays;

        /// <summary>Why the pairing goes one way only; null when it goes both.</summary>
        public string? OneWay => oneWay;

        public string Card => card;

        public DateTimeOffset At => at;

        /// <summary>Set once the right code was typed: the other machine's ask has done its part, and is not read any more.</summary>
        public volatile bool Typed;

        public volatile bool Over;
    }

    /// <summary>
    /// <c>pair node &lt;host:port&gt;</c>: asks the node there to be paired with this one. The id of the card with the code to type over there, or why there is none. Whoever asks for it, an assistant too: it comes to nothing
    /// unless a person types a code on each machine.
    /// </summary>
    public async Task<(string? Error, string? Card)> PairAsync(string endpoint, CancellationToken cancellationToken)
    {
        if (!NodeClient.IsEndpoint(endpoint, out var target))
        {
            return ($"a node is asked at host:port, and not at {endpoint}", null);
        }
        await _askingGate.WaitAsync(cancellationToken);
        try
        {
            EndPairing();
            if (Volatile.Read(ref _asking) is { Over: false } open)
            {
                return (open.Endpoint == target ? null : $"this machine is being paired with {open.Name} just now: finish that, or stop it on its card", open.Card);
            }
            return await AskAsync(target, cancellationToken);
        }
        finally
        {
            _askingGate.Release();
        }
    }

    private async Task<(string? Error, string? Card)> AskAsync(string target, CancellationToken cancellationToken)
    {
        LanDeviceKey own;
        try
        {
            own = await DeviceKeys.For(options.DataFolder).ReadOrMakeAsync(cancellationToken);
        }
        catch (DeviceKeyException ex)
        {
            return (ex.Message, null);
        }
        await EnsureLoadedAsync(cancellationToken);
        // In the clear, as neither side knows the other yet: the codes are what says that nobody changed any of it.
        var plain = NodeClient.Remote(target);
        var watched = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(FirstRequests);
            var there = await plain.GetNodeAsync(limit.Token);
            if (HeldGrants.NameOf(there) is not { } name)
            {
                return ($"what answers at {target} gives no name ({MachinePrefixes.Form}), so it is not paired with", null);
            }
            if (there.CanPair != true || there.WireVersion < NodeWire.PairsByTyping)
            {
                return ($"the pilot on {name} is older than this one's way of pairing: update it there (pilot update) and ask again", null);
            }
            // One that was added over SSH is known here by the name it was given, which is the one it gives itself.
            var ssh = _sshNodes.AtForward(target);
            if (ssh is not null && !Same(ssh.Name, name))
            {
                return ($"the node behind ssh {ssh.Target} is called {name}, and was added as {ssh.Name}: give it that name there (pilot settings set machine), or add it anew by the one it has (pilot nodes remove {ssh.Name} first)", null);
            }
            if (Same(name, options.Machine))
            {
                return ($"the node at {target} is called {name}, as this one is: when it is another machine, give one of the two another name (pilot settings set machine) and ask again", null);
            }
            var oneWay = OneWay(there, ssh is not null, name);
            var offered = await plain.AskPairingAsync(options.Machine, bothWays: oneWay is null, limit.Token);
            if (offered is not { Success: true, Response: { Commitment: { } commitment } ticket } || !IsTicket(ticket.Id))
            {
                return (NotBegun(offered.StatusCode, name), null);
            }
            var asker = new LanPairingAsker(own, _codesShown);
            if (!asker.TryShowKey(commitment, out var key, out var why))
            {
                return (Words(why, name), null);
            }
            var shown = await plain.ShowPairingKeyAsync(ticket.Id, key, limit.Token);
            if (shown is not { Success: true, Response.Reveal: { } reveal })
            {
                return (NotShown(shown.StatusCode, name), null);
            }
            if (!asker.TryFinish(reveal, out var who, out why))
            {
                return (Words(why, name), null);
            }
            if (who.Peer == own.Public)
            {
                return ($"{name} at {target} is this machine's own node", null);
            }
            // Paired one way it is in no fleet, so it cannot have the place of one that is: that one keeps its name on all of them.
            if (oneWay is not null && FleetNames(key: who.Peer.ToString()).Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return ($"another machine of the fleet is called {name}: give one of the two another name (pilot settings set machine), or take that one out first (pilot grants)", null);
            }
            var code = PairedNode.ShowCode(who.Code);
            var takesPlace = PlaceTakenBy(name, who.Peer, oneWay is null);
            var warning = takesPlace?.Warning;
            state.CloseCardsAbout(Verbs.NodeTarget, "a newer pairing came", CardKinds.PairCode);
            var card = state.RaiseCard(CardBin.Ring, CardKinds.PairCode, Verbs.NodeTarget, $"Pairing with {name}: type {code} there",
                $"{name} says that {options.Machine} wants to pair with it, and takes this code there. It then shows one of its own, which is typed here. {(ssh is null ? "" : $"To type it from here, {ssh.TypeCode(who.Code)}. ")}"
                + (oneWay is null ? $"That {OneFleet(name, who.Peer.ToString())}." : $"This machine may then run any command on {name}, and everything between the two is encrypted. It goes one way only: {oneWay}."),
                CodeChoices(ticket.Id, name, "Stop the pairing", oneWay is null, takesPlace?.Goes),
                summary: warning, thisMachineOnly: true, pairing: new PairingRow { Name = name, Show = code, Waits = true, Warning = warning });
            var asking = new Asking(ticket.Id, name, target, who, oneWay is null, oneWay, card.Id, time.GetUtcNow());
            Volatile.Write(ref _asking, asking);
            StartSweeping();
            watched = true;
            _ = WatchAsync(asking, plain);
            return (null, card.Id);
        }
        catch (Exception ex) when (Unanswered(ex, cancellationToken))
        {
            return ($"no node answers at {target}: start it, or check the address ({(ex is OperationCanceledException ? $"nothing came within {FirstRequests.TotalSeconds:0} s" : NodeClient.WhyNot(ex))})", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ($"this machine could not count the code it would show, so it showed none: {ex.Message}", null);
        }
        finally
        {
            if (!watched)
            {
                plain.Dispose();
            }
        }
    }

    // The two answers to a pairing's card, on either machine: the other one's code, and no.
    private static CardChoice[] CodeChoices(string id, string name, string no, bool bothWays, string? goes) =>
    [
        new CardChoice { Label = $"Pair with {name}", AsksFor = $"The code that {name} shows", Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "code"], Consequence = ConsequenceOf(name, bothWays, goes) },
        new CardChoice { Label = no, Verb = Verbs.AnswerGrant, Target = Verbs.NodeTarget, Args = [id, "deny"] },
    ];

    // Why this node is not to be commanded in return from the one it pairs with; null when it is, which takes two nodes that reach each other.
    private string? OneWay(NodeInfo there, bool overSsh, string name) =>
        overSsh ? $"{name} is reached over SSH, which does not lead back here"
        : there.LanPort is null ? $"{name} is reached over SSH only"
        : Port is null ? "this machine's own node is not on the network (pilot settings set lan on)"
        : null;

    // Until the right code was typed here, any machine may be answering in the other one's place, and whoever sits here does what pilot's window says. So nothing that comes from there is shown but its name, which has a form: why it does
    // not go on is said here, by the status it answers with.
    private static string NotBegun(int status, string name) => status switch
    {
        409 => $"{name} did not begin a pairing: another machine is asking it just now, or it is called as this one is. Look at pilot's window there, and ask again shortly",
        429 => TooOftenThere(name),
        _ => $"{name} did not begin a pairing (status {status}): update the pilot there (pilot update) and ask again",
    };

    private string NotShown(int status, string name) => status switch
    {
        409 => $"{name} knows another machine that is called {options.Machine}: give one of the two another name (pilot settings set machine), or take that one out there first (pilot grants)",
        410 => $"the ask lapsed on {name}: ask again",
        429 => TooOftenThere(name),
        _ => $"{name} did not go on with the pairing (status {status}): update the pilot there (pilot update) and ask again",
    };

    private static string TooOftenThere(string name) => $"{name} has shown as many pairing codes as it may for now; try again in a minute";

    // What the asked machine calls the ask by goes into the card's answers and into what is logged of them.
    private static bool IsTicket(string id) => id.Length is > 0 and <= 64 && id.All(char.IsAsciiHexDigit);

    private static string Words(LanRefusal why, string name) => why switch
    {
        LanRefusal.TooOften => "this machine has shown as many pairing codes as it may for now; try again in a minute",
        LanRefusal.Altered => $"what {name} showed is not what it had said it would show, so somebody may be between the two machines; nothing was kept",
        _ => $"{name} pairs in a way that this pilot does not know ({why}): update the older of the two",
    };

    // The ask stands over there only while its ticket is read, and ends here when it ends there. A read that does not come through is no answer: the next one may.
    private async Task WatchAsync(Asking asking, NodeClient plain)
    {
        using var client = plain;
        try
        {
            while (!asking.Over)
            {
                await Task.Delay(LanAsk.DefaultInterval, time, _ends.Token);
                EndPairing();
                if (asking.Over)
                {
                    return;
                }
                if (Dismissed(asking.Card))
                {
                    End(asking, "stopped here, and nothing was let in");
                    return;
                }
                // From then on it ends here only: with the connection that comes about, or as whoever sits here stops it when none does.
                if (asking.Typed)
                {
                    continue;
                }
                string? outcome = null;
                try
                {
                    outcome = (await client.GrantTicketAsync(asking.Id, _ends.Token)).Response?.Outcome;
                }
                catch (Exception ex) when (Unanswered(ex, _ends.Token))
                {
                    // Asked again with the next one.
                }
                if (asking.Typed)
                {
                    continue;
                }
                switch (outcome)
                {
                    case "declined":
                        End(asking, $"{asking.Name} refused, or the code was typed wrong there three times");
                        return;
                    case "withdrawn" or "unknown":
                        End(asking, $"the ask lapsed on {asking.Name}: ask again");
                        return;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // The node stops, and the pairing with it.
        }
    }

    private void End(Asking asking, string outcome)
    {
        asking.Over = true;
        EndCard(asking.Card, outcome);
    }

    // The code that the asked machine shows once this one's was typed right there. That it is right says both: that its person typed it, and that nobody is between the two.
    private async Task<(string? Error, string? Way, bool Over)> TypeReplyAsync(Asking asking, string typed, CancellationToken cancellationToken)
    {
        if (!asking.Entry.TryEnter(typed, out var left))
        {
            if (left > 0)
            {
                return (WrongCode(asking.Name, left), null, false);
            }
            End(asking, WrongTooOften);
            return ($"{WrongTooOften}. Nothing was let in here; ask again", null, true);
        }
        asking.Typed = true;
        await _askingGate.WaitAsync(cancellationToken);
        try
        {
            return asking.Over ? (NotWaiting, null, true) : await FinishThereAsync(asking, cancellationToken);
        }
        finally
        {
            _askingGate.Release();
        }
    }

    // Both codes were typed. What was held for that name stays until the two have talked encrypted: a network that lets no such connection through must not cost it.
    private async Task<(string? Error, string? Way, bool Over)> FinishThereAsync(Asking asking, CancellationToken cancellationToken)
    {
        var (name, endpoint) = (asking.Name, asking.Endpoint);
        var pairing = PairedNode.Held(asking.Peer, time.GetUtcNow());
        var held = new HeldGrants(_heldFile);
        using var paired = NodeClient.Remote(endpoint, pairing, name, DeviceKeys.For(options.DataFolder));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(FirstRequests);
        try
        {
            var info = await AskBack(paired, limit.Token);
            if (HeldGrants.NameOf(info) is var says && !Same(says, name))
            {
                End(asking, $"over the encrypted connection {name} says that it is called {says ?? "nothing that is a name"}, so nothing was kept");
                return ($"the code is right, but over the encrypted connection {name} says that it is called {says ?? "nothing that is a name"}: nothing was kept", null, true);
            }
            if (asking.Over)
            {
                return (NotWaiting, null, true);
            }
            var ended = await paired.PairBackAsync(new PairBack { Id = asking.Id, Name = options.Machine, Host = Environment.MachineName, Port = asking.BothWays ? Port : null }, limit.Token);
            if (ended is not { Success: true, Response: { } back })
            {
                var refused = PlainText.Line(ended.Error ?? "it did not say why");
                End(asking, $"{name} did not let this machine in: {refused}");
                return ($"the code is right, but {name} did not let this machine in: {refused}", null, true);
            }
            if (asking.BothWays)
            {
                await LetInBothWaysAsync(held, name, endpoint, pairing, info.MachineName, asking.Peer, cancellationToken);
            }
            else
            {
                await EndCommandersAsync(name, asking.Peer, cancellationToken);
                held.SavePaired(name, endpoint, pairing, NodeTargets.IsHostName(info.MachineName) ? info.MachineName : null);
            }
            var said = $"paired{(asking.BothWays ? " both ways" : "")}: commands go to {name} ({endpoint}) with --node {name}, and everything between the two machines is encrypted"
                + (asking.OneWay is { } oneWay ? $". One way only: {oneWay}"
                    : $". {name} commands this machine with --node {options.Machine}, and every other machine that either is in a fleet with follows by itself"
                        + (back.Unreached is { } why ? $", but did not reach it just now ({why}): look at the firewall here, which has to let port {Port} in (pilot settings)" : ""));
            End(asking, said);
            logger?.LogInformation("lan: paired with {Node} at {Address}{BothWays}", name, endpoint, asking.BothWays ? ", both ways" : "");
            return (null, said, false);
        }
        catch (Exception ex) when (Unanswered(ex, cancellationToken))
        {
            // The code stays right: typed again it is tried again, for as long as the pairing lives.
            return ($"the code is right, but no encrypted connection to {name} came about, so nothing was kept yet ({NodeClient.WhyNot(ex)}): type it again to try again", null, false);
        }
    }

    /// <summary><c>answer-grant node &lt;id&gt; deny</c> for a pairing this node asked for: it is over here, and lapses over there as nobody reads it any more. False when that is none, or over.</summary>
    private bool Stop(string id)
    {
        if (AskingOf(id) is not { } asking)
        {
            return false;
        }
        End(asking, "stopped here, and nothing was let in");
        return true;
    }
}
