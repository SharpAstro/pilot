using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>Why a paired machine that is not on this network cannot be reached remotely either, in words for the person.</summary>
public sealed class RemoteWayException(string message, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>The part of the message that is about the remote connection alone, for who says by themselves which machine it is about and that it is not on this network.</summary>
    public string Remotely { get; init; } = message;

    /// <summary>The one <paramref name="ex"/> was caused by, or null: HTTP and a web socket each wrap what ended their connection in an exception of their own.</summary>
    public static RemoteWayException? In(Exception? ex)
    {
        while (ex is not null and not RemoteWayException)
        {
            ex = ex.InnerException;
        }
        return ex as RemoteWayException;
    }
}

/// <summary>How a paired machine is reached that is not on this network (#774).</summary>
public interface IRemoteWay
{
    /// <summary>A connection to the machine that holds <paramref name="peer"/>, on which HTTP can begin. Null where this machine has no such way, as it is not registered with the relay: nobody is asked then.</summary>
    /// <param name="name">What that machine is called here.</param>
    /// <exception cref="RemoteWayException">It did not come about.</exception>
    Task<Stream?> OpenAsync(LanPeerKey peer, string name, CancellationToken cancellationToken);

    /// <summary>Whether this machine has such a way at all now, asked of nobody but itself. Where it has none, what needs one keeps its old answer.</summary>
    Task<bool> IsSetUpAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The way of this machine's windows and its command line: through its own node (<see cref="NodeWire.RemoteToRoute"/>), which has the login and the certificate that the relay asks for. The node connects to the other machine,
/// encrypted to the key that the two are paired with, and hands on what is said. So no other program of this machine needs the login, and all of them together ask the relay no more often than one.
/// </summary>
/// <param name="socketPath">The socket of this machine's node.</param>
public sealed class OwnNodeWay(string socketPath) : IRemoteWay
{
    // How long this machine's own node has to say whether it is set up. One that runs says it at once.
    private static readonly TimeSpan OwnNodeLimit = TimeSpan.FromSeconds(5);

    // For as long as this lives: what it opens outlasts the request it was opened with.
    private readonly HttpMessageInvoker _node = new(NodeSocket.CreateHandler(socketPath));

    public async Task<Stream?> OpenAsync(LanPeerKey peer, string name, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NodeSocket.BaseAddress, NodeWire.RemoteToRequest(peer, name)));
        request.Headers.Connection.Add("Upgrade");
        request.Headers.Upgrade.Add(new ProductHeaderValue(NodeWire.RemoteToProtocol));
        HttpResponseMessage answer;
        try
        {
            answer = await _node.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            // This machine's node does not run.
            return null;
        }
        if (answer.StatusCode == HttpStatusCode.SwitchingProtocols)
        {
            return await answer.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        using (answer)
        {
            // An older node knows nothing of it, and one that is not registered has no way.
            if (answer.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
            {
                return null;
            }
            throw new RemoteWayException(await WhyAsync(answer, cancellationToken).ConfigureAwait(false));
        }
    }

    // The route with nothing asked of it: it says 412 where this machine is not set up, and else that it is asked for as an upgrade.
    public async Task<bool> IsSetUpAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(NodeSocket.BaseAddress, NodeWire.RemoteToRoute));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(OwnNodeLimit);
        try
        {
            using var answer = await _node.SendAsync(request, limit.Token).ConfigureAwait(false);
            return answer.StatusCode == HttpStatusCode.UpgradeRequired;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException || ex is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // This machine's node does not run.
            return false;
        }
    }

    private static async Task<string> WhyAsync(HttpResponseMessage answer, CancellationToken cancellationToken)
    {
        try
        {
            if (await answer.Content.ReadFromJsonAsync(PilotJsonContext.Default.ResponseEnvelopeCommandResult, cancellationToken).ConfigureAwait(false) is { Error: { Length: > 0 } why })
            {
                return why;
            }
        }
        catch (JsonException)
        {
            // Said by its status.
        }
        return $"this computer's pilot answered with status {(int)answer.StatusCode}";
    }
}
