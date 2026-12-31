using System.IO.Pipelines;
using System.Text;
using System.Threading.Channels;
using LAN.Lib;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// An encrypted connection by itself, with nothing but streams between its two ends: how it starts, what it carries, and that it ends rather than
/// hand out a message that was changed, left out, sent twice or cut on the way.
/// </summary>
public sealed class SealedConnectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>What one end wrote, a write at a time, for the other end to read as the test hands it on.</summary>
    private sealed class Wire : Stream
    {
        private readonly Channel<byte[]> _handed = Channel.CreateUnbounded<byte[]>();
        private ReadOnlyMemory<byte> _rest;

        /// <summary>What was written and not taken yet; a write is handed on at once while this is null.</summary>
        public Queue<byte[]>? Held { get; set; }

        /// <summary>What a write does before anything else, a failure say.</summary>
        public Func<CancellationToken, Task>? Before { get; set; }

        /// <summary>What a read fails with; null while it does not.</summary>
        public Exception? ReadFails { get; set; }

        public void Hand(byte[] bytes) => _handed.Writer.TryWrite(bytes).ShouldBeTrue();

        public void End() => _handed.Writer.TryComplete();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Before is { } before)
            {
                await before(cancellationToken);
            }
            if (Held is { } held)
            {
                held.Enqueue(buffer.ToArray());
            }
            else
            {
                Hand(buffer.ToArray());
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (ReadFails is { } why)
            {
                throw why;
            }
            while (_rest.IsEmpty)
            {
                if (!await _handed.Reader.WaitToReadAsync(cancellationToken))
                {
                    return 0;
                }
                if (_handed.Reader.TryRead(out var next))
                {
                    _rest = next;
                }
            }
            var count = Math.Min(buffer.Length, _rest.Length);
            _rest[..count].CopyTo(buffer);
            _rest = _rest[count..];
            return count;
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Two wires as the one stream a socket is.</summary>
    private sealed class Both(Stream from, Stream to) : Stream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => from.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => to.WriteAsync(buffer, cancellationToken);
        public override Task FlushAsync(CancellationToken cancellationToken) => to.FlushAsync(cancellationToken);
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed record Ends(SealedStream Asker, SealedStream Answerer, Wire ToAnswerer, Wire ToAsker, LanDeviceKey AskerKey, LanDeviceKey AnswererKey);

    private static async Task<Ends> ConnectAsync()
    {
        var (asker, answerer) = (LanDeviceKey.Create(), LanDeviceKey.Create());
        var (there, back) = (new Wire(), new Wire());
        var answering = SealedConnection.AnswerAsync(there, back, answerer, Ct);
        var asked = await SealedConnection.AskAsync(new Both(back, there), asker, answerer.Public, "SE1", Ct);
        return new Ends(asked, (await answering).ShouldNotBeNull(), there, back, asker, answerer);
    }

    private static byte[] Bytes(int count)
    {
        var bytes = new byte[count];
        new Random(count).NextBytes(bytes);
        return bytes;
    }

    private static async Task<string> TextAsync(Stream from)
    {
        var buffer = new byte[256];
        return Encoding.UTF8.GetString(buffer, 0, await from.ReadAsync(buffer, Ct));
    }

    [Fact]
    public async Task EachEndKnowsTheOtherByItsKeyAndReadsWhatItWrote()
    {
        var ends = await ConnectAsync();

        ends.Asker.Peer.ShouldBe(ends.AnswererKey.Public);
        ends.Answerer.Peer.ShouldBe(ends.AskerKey.Public);
        await ends.Asker.WriteAsync("there"u8.ToArray(), Ct);
        (await TextAsync(ends.Answerer)).ShouldBe("there");
        await ends.Answerer.WriteAsync("and back"u8.ToArray(), Ct);
        (await TextAsync(ends.Asker)).ShouldBe("and back");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(SealedStream.MostInOne)]
    [InlineData(SealedStream.MostInOne + 1)]
    [InlineData(1_000_000)]
    public async Task WhatIsWrittenArrivesWholeInWhateverPiecesItIsRead(int size)
    {
        var ends = await ConnectAsync();
        var sent = Bytes(size);

        await ends.Asker.WriteAsync(sent, Ct);

        var got = new MemoryStream();
        var buffer = new byte[7_001];
        while (got.Length < size)
        {
            got.Write(buffer, 0, await ends.Answerer.ReadAsync(buffer, Ct));
        }
        got.ToArray().SequenceEqual(sent).ShouldBeTrue();
    }

    [Fact]
    public async Task NothingThatIsSaidCanBeReadOnTheWay()
    {
        var ends = await ConnectAsync();
        ends.ToAnswerer.Held = [];

        await ends.Asker.WriteAsync("POST /api/v1/commands"u8.ToArray(), Ct);

        var frame = ends.ToAnswerer.Held.Dequeue();
        frame.Length.ShouldBe(sizeof(int) + LanSession.Overhead + "POST /api/v1/commands".Length);
        frame.AsSpan().IndexOf("commands"u8).ShouldBe(-1);
    }

    [Fact]
    public async Task ACancelledReadLosesNothing()
    {
        var ends = await ConnectAsync();
        ends.ToAnswerer.Held = [];
        await ends.Asker.WriteAsync("whole"u8.ToArray(), Ct);
        var frame = ends.ToAnswerer.Held.Dequeue();

        // Half of it, and a reader that gives up while it waits for the rest: Kestrel and HttpClient both do.
        ends.ToAnswerer.Hand(frame[..10]);
        using (var given = CancellationTokenSource.CreateLinkedTokenSource(Ct))
        {
            var reading = ends.Answerer.ReadAsync(new byte[64], given.Token).AsTask();
            reading.IsCompleted.ShouldBeFalse();
            await given.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(reading);
        }
        ends.ToAnswerer.Hand(frame[10..]);

        (await TextAsync(ends.Answerer)).ShouldBe("whole");
    }

    [Fact]
    public async Task AReadOfNothingWaitsUntilThereIsSomething()
    {
        var ends = await ConnectAsync();

        var waiting = ends.Answerer.ReadAsync(Memory<byte>.Empty, Ct).AsTask();
        waiting.IsCompleted.ShouldBeFalse();
        await ends.Asker.WriteAsync("now"u8.ToArray(), Ct);

        (await waiting).ShouldBe(0);
        (await TextAsync(ends.Answerer)).ShouldBe("now");
    }

    public enum Harm { Changed, LeftOut, Twice, Swapped, Injected }

    [Theory]
    [InlineData(Harm.Changed)]
    [InlineData(Harm.LeftOut)]
    [InlineData(Harm.Twice)]
    [InlineData(Harm.Swapped)]
    [InlineData(Harm.Injected)]
    public async Task WhatWasTamperedWithIsNeverReadNorAnythingAfterIt(Harm harm)
    {
        var ends = await ConnectAsync();
        ends.ToAnswerer.Held = [];
        await ends.Asker.WriteAsync("first"u8.ToArray(), Ct);
        await ends.Asker.WriteAsync("second"u8.ToArray(), Ct);
        await ends.Asker.WriteAsync("third"u8.ToArray(), Ct);
        var (first, second, third) = (ends.ToAnswerer.Held.Dequeue(), ends.ToAnswerer.Held.Dequeue(), ends.ToAnswerer.Held.Dequeue());

        ends.ToAnswerer.Hand(first);
        (await TextAsync(ends.Answerer)).ShouldBe("first");
        byte[] changed = [.. second[..^1], (byte)(second[^1] ^ 1)];
        byte[][] handed = harm switch
        {
            Harm.Changed => [changed, third],
            Harm.LeftOut => [third],
            Harm.Twice => [first, second, third],
            Harm.Swapped => [third, second],
            _ => ["GET / HTTP/1.1\r\n\r\n"u8.ToArray(), second, third],
        };
        Array.ForEach(handed, ends.ToAnswerer.Hand);

        await Should.ThrowAsync<SealedAlteredException>(ends.Answerer.ReadAsync(new byte[64], Ct).AsTask());
        await Should.ThrowAsync<SealedAlteredException>(ends.Answerer.ReadAsync(new byte[64], Ct).AsTask());
        ends.Answerer.Broke.ShouldBeOfType<SealedAlteredException>();
    }

    [Fact]
    public async Task AnEndBetweenTwoMessagesIsAnEndAndOneInsideAMessageIsAnError()
    {
        var ended = await ConnectAsync();
        await ended.Asker.WriteAsync("all of it"u8.ToArray(), Ct);
        ended.ToAnswerer.End();
        (await TextAsync(ended.Answerer)).ShouldBe("all of it");
        (await ended.Answerer.ReadAsync(new byte[64], Ct)).ShouldBe(0);

        var cut = await ConnectAsync();
        cut.ToAnswerer.Held = [];
        await cut.Asker.WriteAsync("some of it"u8.ToArray(), Ct);
        cut.ToAnswerer.Hand(cut.ToAnswerer.Held.Dequeue()[..20]);
        cut.ToAnswerer.End();
        // Nobody has to have changed anything for that.
        (await Should.ThrowAsync<IOException>(cut.Answerer.ReadAsync(new byte[64], Ct).AsTask())).ShouldNotBeOfType<SealedAlteredException>();
    }

    [Fact]
    public async Task WhoeverReadsOnAfterTheEndIsToldTheEndAgain()
    {
        var ends = await ConnectAsync();
        ends.ToAnswerer.End();

        (await ends.Answerer.ReadAsync(new byte[1], Ct)).ShouldBe(0);
        // As a web socket does that is closed: it has no answer to another read but an error.
        ends.ToAnswerer.ReadFails = new NotSupportedException("The base stream is not readable.");
        (await ends.Answerer.ReadAsync(new byte[1], Ct)).ShouldBe(0);
        // What this end was just about to say comes to nothing, and that is no break either.
        ends.ToAsker.Before = _ => throw new IOException("nobody is there any more");
        await Should.ThrowAsync<IOException>(ends.Answerer.WriteAsync(new byte[1], Ct).AsTask());
        ends.Answerer.Broke.ShouldBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhatBrokeItIsThereForWhoeverOnlyHearsThatItIsOver(bool asItIsRead)
    {
        var ends = await ConnectAsync();
        var why = new IOException("the network is gone");
        using var given = new CancellationTokenSource();
        var waits = ends.Answerer.ReadAsync(new byte[1], given.Token).AsTask();
        await given.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(waits);
        // Whoever gives up a read breaks nothing.
        ends.Answerer.Broke.ShouldBeNull();

        (ends.ToAnswerer.ReadFails, ends.ToAsker.Before) = (why, _ => throw why);
        (await Should.ThrowAsync<IOException>(asItIsRead ? ends.Answerer.ReadAsync(new byte[1], Ct).AsTask() : ends.Answerer.WriteAsync(new byte[1], Ct).AsTask())).ShouldBeSameAs(why);

        ends.Answerer.Broke.ShouldBeSameAs(why);
        // What comes of it later does not hide it.
        ends.ToAnswerer.ReadFails = new IOException("something else");
        await Should.ThrowAsync<IOException>(ends.Answerer.ReadAsync(new byte[1], Ct).AsTask());
        ends.Answerer.Broke.ShouldBeSameAs(why);
    }

    [Fact]
    public async Task AfterAWriteThatWasCutShortNothingMoreGoesOut()
    {
        var ends = await ConnectAsync();
        ends.ToAnswerer.Before = _ => throw new IOException("the cable");
        await Should.ThrowAsync<IOException>(ends.Asker.WriteAsync("lost"u8.ToArray(), Ct).AsTask());
        ends.ToAnswerer.Before = null;

        // Nobody can say how much of the lost one arrived, so the next would not open there.
        await Should.ThrowAsync<IOException>(ends.Asker.WriteAsync("next"u8.ToArray(), Ct).AsTask());
    }

    [Fact]
    public async Task WritesAtOnceGoOutOneAfterTheOther()
    {
        var ends = await ConnectAsync();
        ends.ToAnswerer.Before = _ => Task.Delay(1, Ct);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => ends.Asker.WriteAsync(new byte[] { (byte)i }, Ct).AsTask()));

        var got = new byte[20];
        await ends.Answerer.ReadExactlyAsync(got, Ct);
        got.Order().ShouldBe(Enumerable.Range(0, 20).Select(i => (byte)i));
    }

    [Fact]
    public async Task AConnectionEndsWhenItsKeysHaveCarriedAsMuchAsTheyMay()
    {
        var (own, peer) = (LanDeviceKey.Create(), LanDeviceKey.Create());
        using var ask = new LanSessionAsk(own, peer.Public);
        LanSession.TryAnswer(peer, ask.Hello, _ => true, out _, out var answer, out _).ShouldBeTrue();
        ask.TryOpen(answer, out var session, out _).ShouldBeTrue();
        var wire = new Wire();
        await using var stream = new SealedStream(wire, wire, session.ShouldNotBeNull(), mostBytes: 10);

        await stream.WriteAsync(new byte[10], Ct);
        (await Should.ThrowAsync<IOException>(stream.WriteAsync(new byte[1], Ct).AsTask())).Message.ShouldContain("as much as its keys are good for");
    }

    [Fact]
    public async Task AMachineWithAnotherKeyIsRefused()
    {
        var (own, paired, other) = (LanDeviceKey.Create(), LanDeviceKey.Create(), LanDeviceKey.Create());
        var (there, back) = (new Wire(), new Wire());
        var answering = SealedConnection.AnswerAsync(there, back, other, Ct);
        var asking = SealedConnection.AskAsync(new Both(back, there), own, paired.Public, "SE1", Ct);

        // It cannot even read the hello, and says so: somebody is there, who is not the one that is asked for.
        (await answering).ShouldBeNull();
        (await Should.ThrowAsync<SealedRefusedException>(asking)).Message.ShouldStartWith("SE1 did not prove the key it was paired with");
    }

    [Fact]
    public async Task AMachineWithNoKeySaysThatItIsNotTheOneThatIsAskedFor()
    {
        var (own, paired) = (LanDeviceKey.Create(), LanDeviceKey.Create());
        var (there, back) = (new Wire(), new Wire());
        var answering = SealedConnection.AnswerAsync(there, back, own: null, Ct);

        (await Should.ThrowAsync<SealedRefusedException>(SealedConnection.AskAsync(new Both(back, there), own, paired.Public, "SE1", Ct))).Message.ShouldStartWith("SE1 did not prove the key it was paired with");

        (await answering).ShouldBeNull();
    }

    [Fact]
    public async Task ANodeThatDoesNotTalkEncryptedIsRefusedInWords()
    {
        var (own, paired) = (LanDeviceKey.Create(), LanDeviceKey.Create());
        var (there, back) = (new Wire(), new Wire());
        back.Hand("HTTP/1.1 400 Bad Request\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        back.End();

        var refused = await Should.ThrowAsync<SealedRefusedException>(SealedConnection.AskAsync(new Both(back, there), own, paired.Public, "SE1", Ct));

        refused.Message.ShouldContain("answered without encryption");
    }

    /// <summary>ssh takes the connection to a node that is not running, and closes it. It is waited for as one that refuses the connection is, and nobody is told to pair the two again.</summary>
    [Fact]
    public async Task AConnectionThatEndsWithoutAnAnswerIsOfNobody()
    {
        var (own, paired) = (LanDeviceKey.Create(), LanDeviceKey.Create());
        var (there, back) = (new Wire(), new Wire());
        back.End();

        var ended = await Should.ThrowAsync<IOException>(SealedConnection.AskAsync(new Both(back, there), own, paired.Public, "SE1", Ct));

        SealedRefusedException.In(ended).ShouldBeNull();
        ended.Message.ShouldStartWith("SE1 took the connection and ended it without a word");
    }

    [Fact]
    public async Task WhatIsNoHelloIsNotAnswered()
    {
        using var own = LanDeviceKey.Create();
        foreach (var sent in (byte[][])[[0, 0, 0, 3, 1, 2, 3], [0, 0, 1], [0, 0xFF, 0xFF, 0xFF, 1], []])
        {
            var (there, back) = (new Wire(), new Wire { Held = [] });
            there.Hand(sent);
            there.End();

            (await SealedConnection.AnswerAsync(there, back, own, Ct)).ShouldBeNull();
            back.Held.ShouldNotBeNull().ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task ItRunsOverPipesAsKestrelUsesThem()
    {
        var ends = await ConnectAsync();
        var writer = PipeWriter.Create(ends.Asker, new StreamPipeWriterOptions(leaveOpen: true));
        var reader = PipeReader.Create(ends.Answerer, new StreamPipeReaderOptions(leaveOpen: true, useZeroByteReads: true));

        // Kestrel wakes a waiting read this way, and reads on afterwards.
        var waiting = reader.ReadAsync(Ct).AsTask();
        reader.CancelPendingRead();
        (await waiting).IsCanceled.ShouldBeTrue();
        await writer.WriteAsync("after all"u8.ToArray(), Ct);

        var read = await reader.ReadAsync(Ct);
        Encoding.UTF8.GetString(read.Buffer).ShouldBe("after all");
    }
}
