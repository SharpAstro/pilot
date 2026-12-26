using System.Buffers.Binary;
using LAN.Lib;

namespace Pilot.Contracts;

/// <summary>An encrypted connection that did not come about, in words for the person: the other end is an older pilot, or did not prove its key, or this machine's own key cannot be read.</summary>
public sealed class SealedRefusedException(string message, Exception? inner = null) : IOException(message, inner)
{
    /// <summary>The address of what did not prove the key, which is the one to pair with when that is the machine set up anew; null when nobody was asked, as without a key of this machine's.</summary>
    public string? At { get; init; }

    /// <summary>Whether the message names another address that may be the one to pair with: what then says how to pair again says no more than that.</summary>
    public bool NamesAnother { get; init; }

    /// <summary>The one <paramref name="ex"/> was caused by, or null: HTTP and a web socket each wrap what ended their connection in an exception of their own, and a web socket's message does not say why.</summary>
    public static SealedRefusedException? In(Exception? ex)
    {
        while (ex is not null and not SealedRefusedException)
        {
            ex = ex.InnerException;
        }
        return ex as SealedRefusedException;
    }
}

/// <summary>
/// How an encrypted connection starts (<see cref="SealedStream"/> is what comes of it): the asking machine sends a hello only the paired
/// one can read, and that one's answer proves it holds the key it was paired with. No request goes out before that, so a machine that has
/// taken the other's address learns nothing.
/// <para><b>One port for both.</b> A hello is a frame, whose first byte is the zero of a small length, and a plain HTTP request starts with
/// a letter. So a node tells them apart by one byte (<see cref="FirstByte"/>), and a client that has not been paired keeps working.</para>
/// <para><b>Nobody, or somebody else.</b> A machine that cannot open a hello, as it was for another key, answers it with an empty frame. A connection that ends without an answer is of a machine that is not there:
/// at an SSH forward's end on this machine ssh takes the connection, and closes it when nothing listens over there. That one is waited for, and is no reason to pair the two again.</para>
/// </summary>
public static class SealedConnection
{
    /// <summary>What an encrypted connection starts with, and no HTTP request does.</summary>
    public const byte FirstByte = 0;

    /// <summary>How long a machine has for its half of the start: its hello, or the answer to one.</summary>
    public static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(10);

    /// <summary>A hello has 325 bytes and its answer 115; whatever is longer than this is neither.</summary>
    private const int MostInStart = 1024;

    // An answer costs a few milliseconds of a core, for whoever sends a hello: a flood of them may not take all of the machine.
    private static readonly SemaphoreSlim Answering = new(4, 4);

    // Stands for the key of a machine that has none: no hello was ever made for it.
    private static readonly Lazy<LanDeviceKey> Nobodys = new(LanDeviceKey.Create);

    /// <summary>
    /// Starts an encrypted connection to the machine that holds <paramref name="peer"/> over <paramref name="plain"/>, which is the result's from then on.
    /// </summary>
    /// <param name="own">This machine's key.</param>
    /// <param name="name">What a refusal calls the other machine.</param>
    /// <exception cref="SealedRefusedException">The other end does not talk encrypted, or did not prove the key.</exception>
    /// <exception cref="IOException">The connection ended without an answer: nobody is there.</exception>
    public static async Task<SealedStream> AskAsync(Stream plain, LanDeviceKey own, LanPeerKey peer, string name, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(StartLimit);
        using var ask = new LanSessionAsk(own, peer);
        byte[]? answer;
        try
        {
            await SealedStream.WriteFrameAsync(plain, ask.Hello, limit.Token).ConfigureAwait(false);
            answer = await ReadFrameAsync(plain, limit.Token).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            throw new SealedRefusedException($"{name} answered without encryption: an older pilot runs there than when it was paired, or another machine has its address");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SealedRefusedException($"{name} took the connection and did not answer within {StartLimit.TotalSeconds:0} s");
        }
        if (answer is null)
        {
            throw new IOException($"{name} took the connection and ended it without a word, as ssh does when no pilot runs over there");
        }
        return ask.TryOpen(answer, out var session, out _)
            ? new SealedStream(plain, plain, session)
            : throw new SealedRefusedException($"{name} did not prove the key it was paired with. If its key is a new one, pair the two again; if not, another machine may have its address");
    }

    /// <summary>
    /// Answers the hello that arrives on <paramref name="from"/>: the encrypted connection, or null for one this machine cannot open (it was meant for
    /// another key, and is answered with an empty frame) and for bytes that are no hello. Whose key it is says <see cref="SealedStream.Peer"/>, and what that machine may do is the caller's to look up,
    /// on every request: an unknown one gets a connection as anyone gets a plain one.
    /// </summary>
    /// <param name="own">This machine's key; null when it has none, and so can open no hello.</param>
    public static async Task<SealedStream?> AnswerAsync(Stream from, Stream to, LanDeviceKey? own, CancellationToken cancellationToken)
    {
        byte[]? hello;
        try
        {
            hello = await ReadFrameAsync(from, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return null;
        }
        if (hello is null)
        {
            return null;
        }
        LanSession? session;
        byte[]? answer;
        await Answering.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!LanSession.TryAnswer(own ?? Nobodys.Value, hello, static _ => true, out session, out answer, out var why) && why == LanRefusal.Altered)
            {
                answer = [];
            }
        }
        finally
        {
            Answering.Release();
        }
        if (answer is null)
        {
            return null;
        }
        try
        {
            await SealedStream.WriteFrameAsync(to, answer, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            session?.Dispose();
            throw;
        }
        return session is null ? null : new SealedStream(from, to, session);
    }

    /// <summary>One frame of the start, or null when the connection ended first.</summary>
    /// <exception cref="InvalidDataException">What arrived is too long for one: HTTP, say, whose first four letters are a length of a gigabyte.</exception>
    private static async Task<byte[]?> ReadFrameAsync(Stream from, CancellationToken cancellationToken)
    {
        var length = new byte[sizeof(int)];
        if (await from.ReadAtLeastAsync(length, length.Length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < length.Length)
        {
            return null;
        }
        var bytes = BinaryPrimitives.ReadInt32BigEndian(length);
        if (bytes is < 0 or > MostInStart)
        {
            throw new InvalidDataException("Not a frame of an encrypted connection's start");
        }
        var frame = new byte[bytes];
        return await from.ReadAtLeastAsync(frame, bytes, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) < bytes ? null : frame;
    }
}
