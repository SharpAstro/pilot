using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>What a device shows as a remote connection begins: that its person is signed in.</summary>
public sealed record RemoteGreeting
{
    /// <summary>The token of its login (<c>FirebaseSession.TokenAsync</c>), good for an hour at most: the connection lasts no longer than it.</summary>
    public required string Login { get; init; }
}

/// <summary>What the node answers to it.</summary>
public sealed record RemoteAnswer
{
    /// <summary>Why the device may not connect, in words for its person; null when it may, and HTTP follows.</summary>
    public string? Refused { get; init; }

    /// <summary>When the connection ends at the latest, by the node's clock.</summary>
    public DateTimeOffset? Until { get; init; }
}

/// <summary>
/// How a remote connection begins: one that comes through the relay (#774; the relay itself is SharpAstro/cloud-ops, <c>pilot/relay</c>). First it is encrypted as on the LAN, so each end knows the
/// other's key (<see cref="SealedConnection"/>). Then the device shows its login, and the node says whether it may go on. Only then HTTP starts, so a device that may not connect sends no request at all.
/// <para>Both messages are a length of four bytes, big endian, and JSON.</para>
/// </summary>
public static class RemoteStart
{
    /// <summary>The relay that both ends connect to.</summary>
    public const string Relay = "wss://relay.sharpastro.app";

    /// <summary>The header in which each answer to a remote request brings a ticket for the next command, and a command its own (<c>RemoteTickets</c> on the node).</summary>
    public const string TicketHeader = "Pilot-Ticket";

    /// <summary>How long each end waits for the other's message.</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // A login has some 1,200 bytes.
    private const int Most = 8 * 1024;

    /// <summary>Under which name a node waits at the relay: the start of the hash of its key, so that who is paired with it knows the name and nobody else learns anything from it.</summary>
    public static string NameOf(LanPeerKey node) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"pilot relay {node}")))[..32];

    /// <summary>Shows the login on <paramref name="connection"/>, and returns what the node answers.</summary>
    /// <exception cref="IOException">The node ended the connection without an answer, or sent something else.</exception>
    public static async Task<RemoteAnswer> AskAsync(Stream connection, RemoteGreeting greeting, CancellationToken cancellationToken)
    {
        await WriteAsync(connection, JsonSerializer.SerializeToUtf8Bytes(greeting, PilotJsonContext.Default.RemoteGreeting), cancellationToken).ConfigureAwait(false);
        return await ReadAsync(connection, PilotJsonContext.Default.RemoteAnswer, cancellationToken).ConfigureAwait(false)
            ?? throw new IOException("The other computer ended the remote connection without saying why");
    }

    /// <summary>The login that a device shows on <paramref name="connection"/>; null when it ended, or sent something else.</summary>
    public static async Task<RemoteGreeting?> ReadGreetingAsync(Stream connection, CancellationToken cancellationToken) =>
        await ReadAsync(connection, PilotJsonContext.Default.RemoteGreeting, cancellationToken).ConfigureAwait(false) is { Login.Length: > 0 } greeting ? greeting : null;

    /// <summary>Tells the device whether it may go on.</summary>
    public static Task AnswerAsync(Stream connection, RemoteAnswer answer, CancellationToken cancellationToken) =>
        WriteAsync(connection, JsonSerializer.SerializeToUtf8Bytes(answer, PilotJsonContext.Default.RemoteAnswer), cancellationToken);

    private static async Task WriteAsync(Stream to, byte[] json, CancellationToken cancellationToken)
    {
        var message = new byte[sizeof(int) + json.Length];
        BinaryPrimitives.WriteInt32BigEndian(message, json.Length);
        json.CopyTo(message, sizeof(int));
        await to.WriteAsync(message, cancellationToken).ConfigureAwait(false);
        await to.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<T?> ReadAsync<T>(Stream from, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancellationToken) where T : class
    {
        var head = new byte[sizeof(int)];
        if (await from.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < head.Length)
        {
            return null;
        }
        var length = BinaryPrimitives.ReadInt32BigEndian(head);
        if (length is < 0 or > Most)
        {
            return null;
        }
        var json = new byte[length];
        if (await from.ReadAtLeastAsync(json, length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < length)
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize(json, type);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
