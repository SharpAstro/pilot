using System.Net;
using System.Net.WebSockets;
using LAN.Lib;
using Pilot.Contracts;

namespace Pilot.Node.Remote;

/// <summary>A connection at the relay, or why there is none.</summary>
internal sealed class RelayPlace(ClientWebSocket? socket, IDisposable? certificate, string login = "") : IDisposable
{
    /// <summary>The connection; null where there is none.</summary>
    public ClientWebSocket? Socket => socket;

    /// <summary>The token of this machine's login that it was opened with. Another machine is shown the same.</summary>
    public string Login => login;

    /// <summary>One of <see cref="RemoteStates"/> where there is none: the relay or the sign-in refuses this machine, or it was not reached.</summary>
    public string? State { get; private init; }

    /// <summary>The same in words.</summary>
    public string Line { get; private init; } = "";

    /// <summary>What the relay answered; null where it was not asked, or not reached.</summary>
    public HttpStatusCode? Status { get; private init; }

    public static RelayPlace None(string state, string line, HttpStatusCode? status = null) => new(null, null) { State = state, Line = line, Status = status };

    /// <summary>What goes over it from the moment that two are joined. It is disposed with this.</summary>
    public Stream Stream() => WebSocketStream.Create(socket ?? throw new InvalidOperationException("there is no connection"), WebSocketMessageType.Binary, TimeSpan.FromSeconds(2));

    public void Dispose()
    {
        socket?.Dispose();
        certificate?.Dispose();
    }
}

/// <summary>
/// Opens connections at the relay, as this machine: with its certificate and its login. Whoever waits there for a device goes through it (<see cref="RelayLine"/>), and whoever asks for another machine
/// (<see cref="RemoteCaller"/>). What the relay answers is written in SharpAstro/cloud-ops, <c>pilot/relay/README.md</c>.
/// </summary>
/// <param name="relay">Where it is (<see cref="RemoteStart.Relay"/>).</param>
internal sealed class RelayDoor(Uri relay, NodeOptions options, GitHubSignIn signIn, RelayPass pass)
{
    public const string RefusedHere = "The relay refused this computer: request access again. Your devices stay paired";
    public const string NoLogin = "The relay does not take this computer's login: sign in with GitHub again";

    private static readonly TimeSpan ConnectLimit = TimeSpan.FromSeconds(20);

    // Cloudflare answers these itself, so they cost nothing and keep the relay asleep. Without them a connection that died with the network would be waited on for hours.
    private static readonly TimeSpan AreYouThere = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan NoAnswer = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Whether this machine can go to the relay at all: it is signed in with GitHub, and has asked for a certificate and got one. Whether that is still good shows when it is used. A relay without encryption, a test's, asks for none.
    /// </summary>
    public bool IsSetUp => signIn.AccountNumber is not null && (relay.Scheme != Uri.UriSchemeWss || File.Exists(pass.CertificateFile));

    /// <summary>Opens a connection at <paramref name="path"/>, which goes by this machine's own key.</summary>
    /// <exception cref="DeviceKeyException">That key cannot be read.</exception>
    public async Task<RelayPlace> OpenAsync(Func<LanPeerKey, string> path, CancellationToken cancellationToken)
    {
        var (token, refused) = await signIn.TokenAsync(cancellationToken);
        if (token is null)
        {
            return refused is null ? RelayPlace.None(RemoteStates.NoNetwork, "Google did not answer") : RelayPlace.None(RemoteStates.Refused, refused);
        }
        var own = DeviceKeys.For(options.DataFolder).Read();
        var (certificate, why) = pass.Read();
        if (own is null || certificate is null && relay.Scheme == Uri.UriSchemeWss)
        {
            certificate?.Dispose();
            return RelayPlace.None(RemoteStates.Refused, $"{why ?? $"{options.Machine} is not registered with the relay"}: request access");
        }
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            socket.Options.CollectHttpResponseDetails = true;
            (socket.Options.KeepAliveInterval, socket.Options.KeepAliveTimeout) = (AreYouThere, NoAnswer);
            if (certificate is not null)
            {
                socket.Options.ClientCertificates.Add(certificate);
            }
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(ConnectLimit);
            await socket.ConnectAsync(new Uri(relay, path(own.Public)), limit.Token);
            return new RelayPlace(socket, certificate, token);
        }
        catch (Exception ex) when (ex is WebSocketException or HttpRequestException or OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var status = socket.HttpStatusCode;
            socket.Dispose();
            certificate?.Dispose();
            return status switch
            {
                HttpStatusCode.Unauthorized => RelayPlace.None(RemoteStates.Refused, NoLogin, status),
                HttpStatusCode.Forbidden => RelayPlace.None(RemoteStates.Refused, RefusedHere, status),
                // It was reached, and was too busy or being renewed.
                HttpStatusCode.ServiceUnavailable or HttpStatusCode.TooManyRequests or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway => RelayPlace.None(RemoteStates.NoNetwork, "The relay is busy", status),
                0 => RelayPlace.None(RemoteStates.NoNetwork, "No network"),
                var other => RelayPlace.None(RemoteStates.NoNetwork, $"The relay answered {(int)other}", status),
            };
        }
        catch
        {
            socket.Dispose();
            certificate?.Dispose();
            throw;
        }
    }
}
