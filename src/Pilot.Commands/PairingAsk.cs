using System.Text.Json;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Commands;

/// <summary>
/// The asking side of a pairing with the node at <paramref name="endpoint"/>: the two machines show each other their keys, a person compares on both screens the code
/// that is made of them, and what proves that node from then on is kept here in a token's place (<see cref="PairedNode"/>). The other side is the node's (NodeLan.Pairing.cs).
/// </summary>
/// <param name="name">What the node calls itself in the clear, which is where the person looks for its card. It is kept under the name it gives once the two talk encrypted.</param>
/// <param name="same">Has this machine's person compare the code: null when both screens show it, else why nothing is paired. Cancelled once the answer is of no use any more.</param>
internal sealed class PairingAsk(string endpoint, string name, HeldGrants held, TimeProvider clock, Func<string, CancellationToken, Task<string?>> same)
{
    /// <summary>How long the first encrypted requests may take.</summary>
    private static readonly TimeSpan FirstRequests = TimeSpan.FromSeconds(20);

    /// <summary>How the ask ended, and what to tell the person about it.</summary>
    internal readonly record struct Result(bool Paired, string Said);

    private static Result Not(string why) => new(false, why);

    /// <summary>
    /// Where the codes this machine shows when it asks are counted, in the data folder <paramref name="grants"/> is in. Each <c>pilot connect</c> is a process
    /// of its own, so a count kept in memory would start over with each. The node, which is asked, keeps a count of its own.
    /// </summary>
    internal static string CodesFileBeside(string grants) => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(grants)) ?? "", "pairing-codes.txt");

    /// <summary>Asks as <paramref name="label"/>, and waits for both people's answers.</summary>
    /// <param name="asked">Told the code once the node's card shows it.</param>
    public async Task<Result> RunAsync(string label, Func<string, Task> asked, CancellationToken cancellationToken)
    {
        LanDeviceKey own;
        try
        {
            own = await held.Keys.ReadOrMakeAsync(cancellationToken);
        }
        catch (DeviceKeyException ex)
        {
            return Not(ex.Message);
        }
        // In the clear, as neither side knows the other yet: what is said here is what the two people check.
        using var plain = NodeClient.Remote(endpoint);
        LanPairingCandidate node;
        string id;
        try
        {
            var offered = await plain.AskPairingAsync(label, cancellationToken);
            if (offered is not { Success: true, Response: { Commitment: { } commitment } ticket })
            {
                return Not($"refused: {offered.Error ?? $"{name} did not start a pairing"}");
            }
            id = ticket.Id;
            var asker = new LanPairingAsker(own, new LanPairingLimit(clock, CodesFileBeside(held.FilePath)));
            byte[]? key;
            LanRefusal why;
            try
            {
                if (!asker.TryShowKey(commitment, out key, out why))
                {
                    return Not(Words(why));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Not($"this machine could not count the code it would show, so it showed none: {ex.Message}");
            }
            var shown = await plain.ShowPairingKeyAsync(id, key, cancellationToken);
            if (shown is not { Success: true, Response.Reveal: { } reveal })
            {
                return Not($"refused: {shown.Error ?? $"{name} did not show its key"}");
            }
            if (!asker.TryFinish(reveal, out var candidate, out why))
            {
                return Not(Words(why));
            }
            node = candidate;
        }
        catch (Exception ex) when (Unanswered(ex, cancellationToken))
        {
            return Not($"{name} stopped answering at {endpoint}: {ex.Message}");
        }
        if (node.Peer == own.Public)
        {
            return Not($"{name} at {endpoint} is this machine's own node, which it reaches without a pairing");
        }
        var code = PairedNode.ShowCode(node.Code);
        await asked(code);
        return await BothSaySoAsync(plain, id, code, cancellationToken) is { } no ? Not(no) : await KeepAsync(id, node.Peer, cancellationToken);
    }

    // Waits for this machine's person and the node's at once: null when both said yes, else what to say. The node's ask stands only while its ticket is read.
    private async Task<string?> BothSaySoAsync(NodeClient plain, string id, string code, CancellationToken cancellationToken)
    {
        using var over = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var here = same(code, over.Token);
        try
        {
            var until = clock.GetUtcNow() + LanAsk.DefaultTimeout;
            var there = false;
            while (true)
            {
                if (here.IsCompleted && await here is { } no)
                {
                    return $"not paired: {no}. {(there ? $"{name} has allowed it already, so take that back there: pilot grants, then pilot grants revoke" : $"Refuse the card on {name}")}";
                }
                if (there && here.IsCompleted)
                {
                    return null;
                }
                if (clock.GetUtcNow() >= until)
                {
                    return $"not paired: {(there ? "nobody compared the codes on this machine" : $"no answer from {name}")} within {LanAsk.DefaultTimeout.TotalMinutes:0} minutes; ask again when somebody is at both";
                }
                var wait = Task.Delay(LanAsk.DefaultInterval, clock, over.Token);
                await (here.IsCompleted ? wait : Task.WhenAny(here, wait));
                cancellationToken.ThrowIfCancellationRequested();
                if (there)
                {
                    continue;
                }
                switch (await OutcomeAsync(plain, id, cancellationToken))
                {
                    case "accepted":
                        there = true;
                        break;
                    case "declined":
                        return $"denied by {name}'s person";
                    case "withdrawn" or "unknown":
                        return $"the ask lapsed on {name}; ask again";
                }
            }
        }
        finally
        {
            await over.CancelAsync();
            await ((Task)here).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // A read that does not come through is no answer: the next one may.
    private static async Task<string?> OutcomeAsync(NodeClient plain, string id, CancellationToken cancellationToken)
    {
        try
        {
            return (await plain.GrantTicketAsync(id, cancellationToken)).Response?.Outcome;
        }
        catch (Exception ex) when (Unanswered(ex, cancellationToken))
        {
            return null;
        }
    }

    // Both said yes. What was held stays until the two have talked encrypted: a network that lets no such connection through must not cost the token.
    private async Task<Result> KeepAsync(string id, LanPeerKey peer, CancellationToken cancellationToken)
    {
        var pairing = PairedNode.Held(peer, clock.GetUtcNow());
        using var paired = held.Connect(endpoint, new HeldLookup(name, pairing));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(FirstRequests);
        try
        {
            var info = await paired.GetNodeAsync(limit.Token);
            var called = HeldGrants.NameOf(info) ?? name;
            var ticket = await paired.CompletePairingAsync(id, formerToken: null, limit.Token);
            if (ticket.Response?.Outcome != "accepted")
            {
                return Not($"both allowed it, and {called} does not know this machine over the encrypted connection; what was held before is kept. Ask again");
            }
            var note = held.SavePaired(called, endpoint, pairing, info.MachineName) is not { } token || await EndedAsync(paired, id, token, limit.Token)
                ? "" : $". The token this machine had there before is still good: take it back on {called} (pilot grants)";
            return new Result(true, $"paired: commands go to {called} ({endpoint}) with --node {called} (or PILOT_NODE={called}), and everything between the two machines is encrypted{note}");
        }
        catch (Exception ex) when (Unanswered(ex, cancellationToken))
        {
            return Not($"both allowed it, but no encrypted connection to {name} came about, so what was held before is kept: {Innermost(ex)}");
        }
    }

    private static async Task<bool> EndedAsync(NodeClient paired, string id, string token, CancellationToken cancellationToken)
    {
        try
        {
            return (await paired.CompletePairingAsync(id, token, cancellationToken)).Success;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            return false;
        }
    }

    private string Words(LanRefusal why) => why switch
    {
        LanRefusal.TooOften => "this machine has shown as many pairing codes as it may for now; try again in a minute",
        LanRefusal.Altered => $"what {name} showed is not what it had said it would show, so somebody may be between the two machines; nothing was kept",
        _ => $"{name} pairs in a way that this pilot does not know ({why}): update the older of the two",
    };

    private static bool Unanswered(Exception ex, CancellationToken cancellationToken) =>
        ex is HttpRequestException or IOException or JsonException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested;

    // Why a connection was refused, without the address that HttpClient puts behind it, which the sentence has already.
    private static string Innermost(Exception ex) => SealedRefusedException.In(ex)?.Message ?? ex.GetBaseException().Message;
}
