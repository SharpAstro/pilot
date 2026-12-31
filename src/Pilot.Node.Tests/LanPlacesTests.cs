using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Pilot.Contracts;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// The places that connections have on the LAN port until their other end was let in: whoever opens many uses up its own, and a machine that proves its key gets in all the same. The addresses are made
/// up, the connections are in memory and the clock is the test's, so there is no load here, only its order.
/// </summary>
public sealed class LanPlacesTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PairedTestMachine _node = new();
    private readonly PairedTestMachine _laptop = new();
    private readonly TimerTime _time = new(new DateTimeOffset(2026, 12, 26, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        _node.Dispose();
        _laptop.Dispose();
    }

    // As long as the server waits for the headers of a request.
    private static readonly TimeSpan Silent = TimeSpan.FromSeconds(30);

    private static IPAddress Address(int last) => new([10, 0, 0, (byte)last]);

    /// <summary>A place whose connection only says whether it was closed.</summary>
    private sealed class Taken
    {
        public Taken(LanPlaces all, IPAddress from) => Place = all.Take(from, _ => Closed = true);

        public LanPlaces.Place Place { get; }

        public bool Closed { get; private set; }
    }

    [Fact]
    public void WhenAllAreTakenTheAddressWithTheMostGivesUpItsOldest()
    {
        var all = new LanPlaces(places: 4);
        var (first, second, third) = (new Taken(all, Address(1)), new Taken(all, Address(1)), new Taken(all, Address(1)));
        var laptop = new Taken(all, Address(2));

        // The same machine, whether it comes as an IPv4 address or as that one in IPv6's form.
        var fourth = new Taken(all, Address(1).MapToIPv6());
        (first.Closed, second.Closed, laptop.Closed, fourth.Closed).ShouldBe((true, false, false, false));

        // Another machine finds a place as well, and it is the many that make room for it.
        var desktop = new Taken(all, Address(3));
        (second.Closed, third.Closed, laptop.Closed, desktop.Closed).ShouldBe((true, false, false, false));
        all.Taken.ShouldBe(4);

        // One that ends by itself makes room without anybody having to go.
        laptop.Place.Dispose();
        _ = new Taken(all, Address(4));
        (third.Closed, fourth.Closed, desktop.Closed).ShouldBe((false, false, false));
    }

    [Fact]
    public void AnIPv6NetworkCountsAsOneAddress()
    {
        var all = new LanPlaces(places: 3);
        var (first, second) = (new Taken(all, IPAddress.Parse("fd00:1:2:3::1")), new Taken(all, IPAddress.Parse("fd00:1:2:3:9::2")));
        var (laptop, elsewhere) = (new Taken(all, Address(2)), new Taken(all, IPAddress.Parse("fd00:1:2:4::1")));

        (first.Closed, second.Closed, laptop.Closed, elsewhere.Closed).ShouldBe((true, false, false, false));
    }

    [Fact]
    public void InAnIPv6NetworkTheAddressWithTheMostGivesUpItsOldest()
    {
        var all = new LanPlaces(places: 4);
        // Machines at home are all in one network, and the laptop is the first of them to come.
        var (laptop, desktop) = (new Taken(all, IPAddress.Parse("fd00:1:2:3::10")), IPAddress.Parse("fd00:1:2:3::66"));
        var (first, second, third) = (new Taken(all, desktop), new Taken(all, desktop), new Taken(all, desktop));

        var (fourth, fifth) = (new Taken(all, desktop), new Taken(all, desktop));

        (laptop.Closed, first.Closed, second.Closed, third.Closed, fourth.Closed, fifth.Closed).ShouldBe((false, true, true, false, false, false));
    }

    public enum Others
    {
        FewerAddressesThanPlaces,
        OneAddressInItsNetwork,
        AnotherOneEachTimeInAnotherNetwork,
    }

    [Theory]
    [InlineData("10.0.0.2", Others.FewerAddressesThanPlaces)]
    [InlineData("fd00:1:2:3::10", Others.FewerAddressesThanPlaces)]
    [InlineData("fd00:1:2:3::10", Others.OneAddressInItsNetwork)]
    [InlineData("fd00:1:2:3::10", Others.AnotherOneEachTimeInAnotherNetwork)]
    [InlineData("10.0.0.2", Others.AnotherOneEachTimeInAnotherNetwork)]
    public void AMachineStaysForAsLongAsItTakesWhileOthersOpenOneAfterTheOther(string its, Others others)
    {
        var all = new LanPlaces(places: 16);
        var order = new Random(16);
        var many = new List<Taken>();
        void OpenAnother() => many.Add(new Taken(all, others switch
        {
            Others.FewerAddressesThanPlaces => Address(100 + order.Next(15)),
            Others.OneAddressInItsNetwork => IPAddress.Parse("fd00:1:2:3::66"),
            _ => IPAddress.Parse($"fd00:1:2:4::{many.Count + 1:x}"),
        }));
        for (var i = 0; i < 100; i++)
        {
            OpenAnother();
        }

        var laptop = new Taken(all, IPAddress.Parse(its));
        for (var i = 0; i < 10_000; i++)
        {
            OpenAnother();
            laptop.Closed.ShouldBeFalse($"after {i} more");
        }

        all.Taken.ShouldBe(16);
        many.Count(m => !m.Closed).ShouldBe(15);
    }

    [Fact]
    public void OneThatIsLetInTakesNoPlaceAndTakesOneAgainWhenItIsLetInNoMore()
    {
        var all = new LanPlaces(places: 2);
        var laptop = new Taken(all, Address(2));

        laptop.Place.LetIn(true);
        for (var i = 0; i < 10; i++)
        {
            _ = new Taken(all, Address(2));
        }
        (laptop.Closed, all.Taken).ShouldBe((false, 2));

        // Every request says it again, and the last word counts.
        laptop.Place.LetIn(true);
        laptop.Place.LetIn(false);
        laptop.Place.LetIn(false);
        (laptop.Closed, all.Taken).ShouldBe((false, 2));
        _ = (new Taken(all, Address(2)), new Taken(all, Address(2)));
        laptop.Closed.ShouldBeTrue();
        // What is closed comes back by nothing that is still said over it.
        laptop.Place.LetIn(false);
        laptop.Place.Dispose();
        all.Taken.ShouldBe(2);
    }

    [Fact]
    public async Task ARequestSaysWhetherItsConnectionTakesAPlace()
    {
        var all = new LanPlaces();
        using var lan = new NodeLan(new NodeState(new InMemoryJournal(), _time), new NodeOptions("/s", _node.Folder, Lan: true), _time);
        var key = (await _laptop.Keys.ReadOrMakeAsync(Ct)).Public;
        var http = new DefaultHttpContext();
        http.Features.Set(new SealedPeer(key));
        http.Features.Set(new Taken(all, Address(2)).Place);

        // It proved a key, which anybody can have.
        (await lan.VerifyAsync(http)).ShouldBeNull();
        all.Taken.ShouldBe(1);

        await lan.LetInBothWaysAsync(new Pilot.Commands.HeldGrants(Path.Combine(_node.Folder, "client-grants.json")), "LE2", "10.0.0.2:47731", PairedNode.Held(key, _time.GetUtcNow()), host: null, key, Ct);
        (await lan.VerifyAsync(http)).ShouldNotBeNull().Label.ShouldBe("LE2");
        all.Taken.ShouldBe(0);

        (await lan.RevokeAsync((await lan.GrantsAsync(Ct)).ShouldHaveSingleItem().Id, session: null, Ct)).Error.ShouldBeNull();
        (await lan.VerifyAsync(http)).ShouldBeNull();
        all.Taken.ShouldBe(1);
    }

    private sealed record Pipes(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    /// <summary>A connection to the LAN port that never leaves memory, and what the machine at its other end reads and writes.</summary>
    private sealed class Connection
    {
        private readonly DefaultConnectionContext _context;

        /// <param name="then">What the node does with it once it has started.</param>
        /// <param name="way">How what the machine writes gets to the node.</param>
        public Connection(SealedLan lan, IPAddress from, ConnectionDelegate? then = null, PipeOptions? way = null)
        {
            var (there, back) = (new Pipe(way ?? PipeOptions.Default), new Pipe());
            Machine = new Both(back.Reader.AsStream(), there.Writer.AsStream());
            _context = new DefaultConnectionContext(Guid.NewGuid().ToString("N"), new Pipes(there.Reader, back.Writer), new Pipes(back.Reader, there.Writer)) { RemoteEndPoint = new IPEndPoint(from, 50_000) };
            Served = ServeAsync(lan, then ?? (static c => Task.Delay(Timeout.Infinite, c.ConnectionClosed)), back.Writer);
        }

        /// <summary>The other end.</summary>
        public Stream Machine { get; }

        /// <summary>Ends when the node is done with the connection, which it then closes.</summary>
        public Task Served { get; }

        private async Task ServeAsync(SealedLan lan, ConnectionDelegate then, PipeWriter back)
        {
            try
            {
                await lan.RunAsync(_context, then, Silent);
            }
            catch (OperationCanceledException)
            {
                // It was closed while it was served.
            }
            await back.CompleteAsync();
        }

        /// <summary>Two pipes as the one stream a socket is.</summary>
        private sealed class Both(Stream from, Stream to) : Stream
        {
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => from.ReadAsync(buffer, cancellationToken);
            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await to.WriteAsync(buffer, cancellationToken);
                await to.FlushAsync(cancellationToken);
            }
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
    }

    private SealedLan Lan(LanPlaces all) => new(new NodeOptions("/s", _node.Folder, Lan: true), all, _time, NullLogger<SealedLan>.Instance);

    private static async Task ShouldBeOverAsync(Connection connection, LanPlaces all)
    {
        await connection.Served.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        (await connection.Machine.ReadAsync(new byte[1], Ct)).ShouldBe(0);
        all.Taken.ShouldBe(0);
    }

    [Fact]
    public async Task AConnectionThatSaysNothingEndsAfterHalfAMinute()
    {
        var all = new LanPlaces();
        var connection = new Connection(Lan(all), Address(1));

        _time.Advance(Silent - TimeSpan.FromSeconds(1));
        (connection.Served.IsCompleted, all.Taken).ShouldBe((false, 1));
        _time.Advance(TimeSpan.FromSeconds(1));

        await ShouldBeOverAsync(connection, all);
    }

    [Fact]
    public async Task AnEncryptedConnectionHasTenSecondsToStart()
    {
        await _node.Keys.ReadOrMakeAsync(Ct);
        var all = new LanPlaces();
        // What is written has been read when the write is over, so the clock goes on only then.
        var connection = new Connection(Lan(all), Address(1), way: new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        _time.Advance(TimeSpan.FromSeconds(5));

        // The first bytes of a hello, whose rest does not come: ten seconds from here.
        await connection.Machine.WriteAsync(new byte[] { SealedConnection.FirstByte, 0, 1 }, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(20), Ct);
        _time.Advance(SealedConnection.StartLimit - TimeSpan.FromSeconds(1));
        (connection.Served.IsCompleted, all.Taken).ShouldBe((false, 1));
        _time.Advance(TimeSpan.FromSeconds(1));

        await ShouldBeOverAsync(connection, all);
    }

    [Theory]
    [InlineData("10.0.0.2", "10.0.0.101", "10.0.0.102", "10.0.0.103", "10.0.0.104", "10.0.0.105")]
    [InlineData("fd00:1:2:3::10", "fd00:1:2:3::66")]
    public async Task APairedMachineGetsInWhileOthersOpenOneConnectionAfterTheOtherAndFinishNone(string its, params string[] theirs)
    {
        var (node, laptop) = (await _node.Keys.ReadOrMakeAsync(Ct), await _laptop.Keys.ReadOrMakeAsync(Ct));
        var lan = Lan(new LanPlaces(places: 8));
        // Some say nothing, some the first bytes of a hello, and some start a request that does not end.
        byte[][] says = [[], [SealedConnection.FirstByte, 0, 1], [(byte)'P']];
        var others = new List<Connection>();
        async Task OpenAnotherAsync()
        {
            others.Add(new Connection(lan, IPAddress.Parse(theirs[others.Count % theirs.Length])));
            await others[^1].Machine.WriteAsync(says[others.Count % says.Length], Ct);
        }
        for (var i = 0; i < 50; i++)
        {
            await OpenAnotherAsync();
        }

        var peer = new TaskCompletionSource<LanPeerKey?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new Connection(lan, IPAddress.Parse(its), served =>
        {
            peer.TrySetResult(served.Features.Get<SealedPeer>()?.Key);
            return Task.Delay(Timeout.Infinite, served.ConnectionClosed);
        });
        // It is slow: many more come before its hello does.
        for (var i = 0; i < 50; i++)
        {
            await OpenAnotherAsync();
        }
        await using var stream = await SealedConnection.AskAsync(connection.Machine, laptop, node.Public, "SE1", Ct).WaitAsync(TimeSpan.FromSeconds(20), Ct);

        (await peer.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct)).ShouldBe(laptop.Public);
        connection.Served.IsCompleted.ShouldBeFalse();
        // The others have the seven places beside its own, and the clock has not moved.
        while (others.Where(o => !o.Served.IsCompleted).ToList() is { Count: > 7 } open)
        {
            await Task.WhenAny(open.Select(o => o.Served)).WaitAsync(TimeSpan.FromSeconds(20), Ct);
        }
        others.Count(o => !o.Served.IsCompleted).ShouldBe(7);
        _time.Advance(SealedConnection.StartLimit);
    }

    [Fact]
    public async Task ANodeClosesThoseThatWaitBeyondItsPlacesAndGoesOnServingAMachineItLetIn()
    {
        var all = new LanPlaces(places: 4);
        await using var node = await NodeHarness.StartAsync(Ct, lanPort: PairedTestMachine.FreePort(), machine: "SE1", services: services => services.AddSingleton(all));
        using var paired = NodeClient.Remote($"127.0.0.1:{node.Options.LanPort}", await _laptop.PairWithAsync(node, "LE2"), "SE1", _laptop.Keys);
        await using var events = await paired.OpenEventsAsync(null, null, Ct);
        (await events.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();
        node.App.Services.GetRequiredService<IOptions<SocketTransportOptions>>().Value.MaxReadBufferSize.ShouldBe(LanPlaces.ReadAhead);

        // They all come from the address that the paired machine comes from.
        var (silent, ends) = (new List<TcpClient>(), new List<Task>());
        try
        {
            for (var i = 0; i < 10; i++)
            {
                silent.Add(new TcpClient());
                await silent[^1].ConnectAsync(IPAddress.Loopback, node.Options.LanPort, Ct);
                ends.Add(EndsAsync(silent[^1]));
            }
            // Six of the ten give up their places. Which ones goes by when the node came to each, and it comes to several at once.
            for (var gone = 0; gone < 6; gone++)
            {
                var ended = await Task.WhenAny(ends).WaitAsync(TimeSpan.FromSeconds(20), Ct);
                ends.Remove(ended);
                await ended;
            }

            (await paired.SendAsync(new CommandRequest { Verb = Verbs.Note, Target = Verbs.NodeTarget, Args = ["still here"], Who = "tests" }, Ct)).Success.ShouldBeTrue();
            while (await events.ReadAsync(Ct) is { } told && told is not NoteAddedEvent)
            {
            }
            all.Taken.ShouldBeLessThanOrEqualTo(4);
            OpenRoutesTests.LogOf(node).ShouldContain("lan: closed a connection from 127.0.0.1, ");
        }
        finally
        {
            silent.ForEach(s => s.Dispose());
            await Task.WhenAll(ends);
        }
    }

    private static async Task EndsAsync(TcpClient connection)
    {
        try
        {
            (await connection.GetStream().ReadAsync(new byte[1], Ct)).ShouldBe(0);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // A reset ends it as well, and so does the test.
        }
    }
}
