using System.Net;
using System.Net.Sockets;
using Pilot.Contracts;

namespace Pilot.Node.Flights;

/// <summary>
/// The peer was connected to and took the command, but its answer did not come within the write budget. A <see cref="TimeoutException"/>, so every
/// catch of a slow peer takes it, and not a failure of the peer: it connected.
/// </summary>
public sealed class PeerAnswerLateException(string peer, TimeSpan waited)
    : TimeoutException($"{peer} did not answer within {waited.TotalSeconds:0} s")
{
    public string Peer { get; } = peer;

    public TimeSpan Waited { get; } = waited;
}

/// <summary>A connection to the peer that was never made, so the command cannot have reached it. An <see cref="HttpRequestException"/>, so every existing catch takes it.</summary>
public sealed class PeerNeverDeliveredException(string peer, string why, Exception? inner = null)
    : HttpRequestException(HttpRequestError.ConnectionError, $"{peer}: {why}", inner)
{
    public string Peer { get; } = peer;
}

/// <summary>The peer answered, without a result envelope: that is its answer (a refusal), never a reason to ask again.</summary>
public sealed class PeerRefusedException(string message) : HttpRequestException(message);

/// <summary>What a write to a peer came to.</summary>
public abstract record PeerOutcome
{
    /// <summary>The peer answered: a made flight, a refusal, or a "still running".</summary>
    public sealed record Answered(CommandResult Result) : PeerOutcome;

    /// <summary>The peer could not be connected to (or is away): it cannot have taken the command.</summary>
    public sealed record NotConnected(string Why, bool Away = false) : PeerOutcome;

    /// <summary>The peer took the command, or may have, and has not answered, the repeat included.</summary>
    public sealed record Silent(string Peer, string Verb, TimeSpan Waited) : PeerOutcome
    {
        public string Sentence => PeerCommands.SilentSentence(Peer, Verb, Waited);
    }
}

/// <summary>
/// One way to send a write to a peer (pilot #2067): the request id is scoped to the peer, a late answer is asked again once by that id (the peer runs
/// a command once and hands the repeat the first run's answer), and what came of it is said as what the peer did.
/// </summary>
public static class PeerCommands
{
    /// <summary>The id the peer dedupes by: the caller's own, or a fresh one, scoped to the peer as <c>JobRunner.Remote</c> scopes it.</summary>
    public static string ScopedId(string? callerId, string peer) =>
        $"{(callerId is { Length: > 0 } id ? id : Guid.NewGuid().ToString("N"))}@{peer}";

    public static async Task<PeerOutcome> SendAsync(IFleetPeer peer, CommandRequest command, CancellationToken cancellationToken)
    {
        var scoped = command with { RequestId = ScopedId(command.RequestId, peer.Name) };
        var waited = TimeSpan.Zero;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new PeerOutcome.Answered(await peer.SendAsync(scoped, cancellationToken).ConfigureAwait(false));
            }
            catch (PeerRefusedException refused)
            {
                return new PeerOutcome.Answered(new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Seq = 0, Ok = false, Error = refused.Message });
            }
            catch (Exception ex) when (IsNeverDelivered(ex) && attempt == 1)
            {
                return new PeerOutcome.NotConnected(ex.Message, ex is PeerAwayException);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or System.Net.WebSockets.WebSocketException || IsNeverDelivered(ex))
            {
                // Connected, and then the answer did not come: the peer may have done it.
                waited += ex is PeerAnswerLateException late ? late.Waited : TimeSpan.Zero;
                if (attempt >= 2)
                {
                    return new PeerOutcome.Silent(peer.Name, command.Verb, waited);
                }
            }
        }
    }

    public static string SilentSentence(string peer, string verb, TimeSpan waited) =>
        $"{peer} took {verb} and has not answered{Within(waited)}: it may have done it; pilot status --node {peer} shows whether it did";

    /// <summary>
    /// " within N s" for the time a silent peer was waited on, or nothing when it was never waited on: a dropped connection (an <see cref="IOException"/>)
    /// ends at once, and "has not answered within 0 s" would read as no time given at all.
    /// </summary>
    public static string Within(TimeSpan? waited) => waited is { } w && w >= TimeSpan.FromSeconds(1) ? $" within {w.TotalSeconds:0} s" : "";

    /// <summary>A connection that was never made: the request did not reach the node, so it cannot have taken the command.</summary>
    public static bool IsNeverDelivered(Exception ex) => ex switch
    {
        PeerAwayException or PeerNeverDeliveredException => true,
        HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError } => true,
        HttpRequestException { InnerException: SocketException socket } => Refused(socket),
        SocketException socket => Refused(socket),
        // The handler's connect timeout, which .NET throws as a cancellation with a TimeoutException inside.
        OperationCanceledException { InnerException: TimeoutException } => true,
        _ => false,
    };

    private static bool Refused(SocketException socket) =>
        socket.SocketErrorCode is SocketError.ConnectionRefused or SocketError.HostNotFound or SocketError.HostUnreachable or SocketError.NetworkUnreachable;
}
