using System.Net;
using System.Net.Sockets;
using LAN.Lib;
using Pilot.Commands;
using Pilot.Contracts;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// How a connection finds a paired machine (<see cref="PairedSearch"/>), with nothing but sockets of this machine's loopback at the addresses: one that holds the machine's key, or one that does not.
/// <see cref="WhereaboutsTests"/> has it with whole nodes.
/// </summary>
public sealed class PairedSearchTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    private readonly LanDeviceKey _own = LanDeviceKey.Create();
    private readonly LanDeviceKey _se1 = LanDeviceKey.Create();
    private readonly LanDeviceKey _another = LanDeviceKey.Create();
    private readonly List<Somebody> _all = [];

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        foreach (var somebody in _all)
        {
            await somebody.DisposeAsync();
        }
        _own.Dispose();
        _se1.Dispose();
        _another.Dispose();
    }

    /// <summary>What is at an address: it proves <paramref name="key"/> to who asks for that one, and hangs up on anybody who asks for another.</summary>
    private sealed class Somebody : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _running;
        private int _taken;
        private int _ended;

        public Somebody(LanDeviceKey key)
        {
            _listener.Start();
            At = _listener.LocalEndpoint.ToString() ?? "";
            _running = Task.Run(async () =>
            {
                var talks = new List<Task>();
                try
                {
                    while (true)
                    {
                        var from = await _listener.AcceptTcpClientAsync(_stop.Token);
                        Interlocked.Increment(ref _taken);
                        talks.Add(TalkAsync(from, key));
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or SocketException)
                {
                    await Task.WhenAll(talks);
                }
            });
        }

        private async Task TalkAsync(TcpClient from, LanDeviceKey key)
        {
            using var client = from;
            try
            {
                if (await SealedConnection.AnswerAsync(client.GetStream(), client.GetStream(), key, _stop.Token) is { } sealedOne)
                {
                    await using var connection = sealedOne;
                    // Until the other end closes it.
                    while (await connection.ReadAsync(new byte[1], _stop.Token) > 0)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
            }
            Interlocked.Increment(ref _ended);
        }

        public string At { get; }

        /// <summary>How many connections it was asked for, and how many of them are over.</summary>
        public (int Taken, int Ended) Connections => (Volatile.Read(ref _taken), Volatile.Read(ref _ended));

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            await _running;
            _stop.Dispose();
        }
    }

    // Another machine than SE1, where no key is given.
    private Somebody Start(LanDeviceKey? key = null)
    {
        _all.Add(new Somebody(key ?? _another));
        return _all[^1];
    }

    private static string Nobody() => $"127.0.0.1:{TestPorts.Free()}";

    private sealed class Places(string[] recorded, Func<string[]> announced) : IPairedPlaces
    {
        public Places(string[] recorded, params string[] announced)
            : this(recorded, () => announced)
        {
        }

        public IReadOnlyList<string> Recorded() => recorded;

        public IReadOnlyList<string> Earlier() => WasAt;

        public string[] WasAt { get; init; } = [];

        public Task<IReadOnlyList<string>> AnnouncedAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>(announced());

        public void Proved(string address)
        {
        }

        public IRemoteWay? Remotely { get; init; }

        public bool WasRemote { get; set; }
    }

    /// <summary>A way to the machine when it is not on this network, which takes as long as the test says and comes to what it says.</summary>
    private sealed class FakeWay(Func<Task<Stream?>> comesTo) : IRemoteWay
    {
        public int Asked { get; private set; }

        public Task<bool> IsSetUpAsync(CancellationToken cancellationToken) => Task.FromResult(true);

        public async Task<Stream?> OpenAsync(LanPeerKey peer, string name, CancellationToken cancellationToken)
        {
            Asked++;
            return await comesTo();
        }
    }

    // A connection that says whether it was closed.
    private sealed class Remote : MemoryStream
    {
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Dispose(bool disposing)
        {
            Closed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    private Task<(Stream Connection, string? Address)> ReachAsync(Places places, TimeSpan? nearFirst = null) => PairedSearch.ReachAsync(places, _own, _se1.Public, "SE1", Ct, nearFirst);

    private Task<(SealedStream Connection, string Address)> FindAsync(IPairedPlaces places, TimeSpan? headStart = null) => PairedSearch.FindAsync(places, _own, _se1.Public, "SE1", Ct, headStart);

    [Fact]
    public async Task OneThatIsOnThisNetworkIsNotAskedForRemotely()
    {
        var way = new FakeWay(() => throw new InvalidOperationException("the relay was asked"));
        var places = new Places([Start(_se1).At]) { Remotely = way, WasRemote = true };

        var (connection, address) = await ReachAsync(places, Long);

        await connection.DisposeAsync();
        address.ShouldBe(places.Recorded()[0]);
        (way.Asked, places.WasRemote).ShouldBe((0, false));
    }

    [Fact]
    public async Task OneThatIsNotOnThisNetworkIsReachedRemotelyAtOnce()
    {
        await using var remote = new Remote();
        var places = new Places([]) { Remotely = new FakeWay(() => Task.FromResult<Stream?>(remote)) };

        // Nothing of the start that this network has is waited for once nobody answers on it.
        var (connection, address) = await ReachAsync(places, Long);

        (connection, address, places.WasRemote).ShouldBe((remote, null, true));
    }

    [Fact]
    public async Task OneThatHasNotAnsweredYetIsReachedRemotelyAndTheOtherConnectionIsClosed()
    {
        // It takes the connection, and answers nothing.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        await using var remote = new Remote();
        var places = new Places([silent.LocalEndpoint.ToString() ?? ""]) { Remotely = new FakeWay(() => Task.FromResult<Stream?>(remote)) };
        (await ReachAsync(places, TimeSpan.FromMilliseconds(20))).ShouldBe((remote, null));

        // This network's comes first, and the remote one a moment after it.
        var (later, late) = (new TaskCompletionSource<Stream?>(), new Remote());
        var (connection, address) = await ReachAsync(new Places([Start(_se1).At]) { Remotely = new FakeWay(() => later.Task) }, TimeSpan.Zero);
        await connection.DisposeAsync();
        address.ShouldNotBeNull();
        later.SetResult(late);
        await late.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task WhatIsSaidWhenItIsNowhereIsWhyItIsNotReachedRemotelyEither()
    {
        static FakeWay No(string why) => new(() => Task.FromException<Stream?>(new RemoteWayException(why)));

        var nowhere = await Should.ThrowAsync<RemoteWayException>(ReachAsync(new Places([]) { Remotely = No("No network") }));
        nowhere.Message.ShouldBe("SE1 is not on this network, and cannot be reached remotely: No network");

        // Another machine at its address is what has to be known first.
        await Should.ThrowAsync<SealedRefusedException>(ReachAsync(new Places([Start().At]) { Remotely = No("No network") }));

        // Without a way nothing is said of one.
        var without = await Should.ThrowAsync<IOException>(ReachAsync(new Places([]) { Remotely = new FakeWay(() => Task.FromResult<Stream?>(null)) }));
        without.ShouldNotBeOfType<RemoteWayException>();
    }

    [Fact]
    public async Task OneThatIsWhereItWasIsNotLookedForElsewhere()
    {
        var there = Start(_se1);

        var (connection, address) = await FindAsync(new Places([there.At], () => throw new InvalidOperationException("the network was asked where it is")), Long);

        await using var _ = connection;
        (address, connection.Peer).ShouldBe((there.At, _se1.Public));
    }

    [Fact]
    public async Task WhatIsAnnouncedIsTriedBesideAnAddressOnRecordThatHasNotAnsweredYet()
    {
        // It takes the connection, as its listener is up, and nothing reads what is said to it.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var there = Start(_se1);

        var (connection, address) = await FindAsync(new Places([silent.LocalEndpoint.ToString() ?? ""], Nobody(), Start().At, there.At), TimeSpan.FromMilliseconds(50));

        await using var _ = connection;
        address.ShouldBe(there.At);
    }

    /// <summary>An address that was announced is on record once the key was proved there, and whoever announced it may pass nothing on any more. Where the machine was before is tried at the same time.</summary>
    [Fact]
    public async Task WhereItWasBeforeIsTriedBesideWhatIsOnRecordAndWhatComesOfThatIsNotTold()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var there = Start(_se1);
        var nobody = Nobody();

        var (connection, address) = await FindAsync(new Places([silent.LocalEndpoint.ToString() ?? ""], () => throw new InvalidOperationException("the network was asked where it is")) { WasAt = [there.At] }, Long);

        await using (connection)
        {
            address.ShouldBe(there.At);
        }
        // Another machine may have that address since, and says nothing of this one by that.
        var ex = await Should.ThrowAsync<Exception>(FindAsync(new Places([nobody]) { WasAt = ["", Start().At] }));
        SealedRefusedException.In(ex).ShouldBeNull();
        ex.Message.ShouldNotContain("did not prove");
    }

    [Fact]
    public async Task OneConnectionIsKeptWhenItProvesItsKeyAtTwoAddressesAndTheOtherIsClosed()
    {
        Somebody[] both = [Start(_se1), Start(_se1)];

        var (connection, address) = await FindAsync(new Places([.. both.Select(b => b.At)]), Long);

        await using (connection)
        {
            var other = both.Single(b => b.At != address);
            for (var i = 0; i < 1000 && other.Connections.Taken != other.Connections.Ended; i++)
            {
                await Task.Delay(10, Ct);
            }
            other.Connections.Taken.ShouldBe(other.Connections.Ended);
            both.Single(b => b.At == address).Connections.ShouldBe((1, 0));
        }
    }

    [Fact]
    public async Task OneConnectionTriesSoManyAddressesAndNoMoreAndThoseOnRecordAreAmongThem()
    {
        var recorded = Start();
        var announced = Enumerable.Range(0, 3 * PairedSearch.MostTried).Select(_ => Start()).ToArray();

        // Each is told once, however often and in whatever case it is listed.
        var earlier = Start();
        await Should.ThrowAsync<SealedRefusedException>(FindAsync(new Places([recorded.At, recorded.At], [.. announced.Select(a => a.At), recorded.At, earlier.At, .. announced.Select(a => a.At)]) { WasAt = [earlier.At, recorded.At] }));

        recorded.Connections.Taken.ShouldBe(1);
        earlier.Connections.Taken.ShouldBe(1);
        announced.Sum(a => a.Connections.Taken).ShouldBe(PairedSearch.MostTried - 2);
        announced.ShouldAllBe(a => a.Connections.Taken <= 1);
    }

    [Fact]
    public void EachThatIsAnnouncedHasItsTurnWhateverTheOthersCallThemselves()
    {
        string[] all = [.. Enumerable.Range(1, 200).Select(i => $"10.0.0.{i}:47731")];

        PairedSearch.Some(all, 200).ShouldBe(all, ignoreOrder: true);
        // Of 200 each has one chance in 40 at a time: that one is never drawn in 4000 times happens once in 10^43.
        var drawn = new HashSet<string>();
        for (var i = 0; i < 4000; i++)
        {
            var some = PairedSearch.Some(all, 5);
            some.Distinct().Count().ShouldBe(5);
            drawn.UnionWith(some);
        }
        drawn.Count.ShouldBe(200);
    }

    [Fact]
    public async Task WhatIsSaidWhenItIsNotFoundIsWhatCameOfItsOwnAddresses()
    {
        var (nobody, other, third) = (Nobody(), Start(), Start());
        // All asked at once: Windows takes two seconds to say that nobody is there.
        Task Find(string[] recorded, params string[] announced) => FindAsync(new Places(recorded, announced));
        var (taken, off, alsoOff, offAndOther) = (Find([nobody, other.At]), Find([nobody]), Find([nobody], Nobody()), Find([nobody], other.At));
        var takenAndOther = Find([other.At], third.At);
        var (unknown, unknownAndOff, unknownAndOther) = (Find([]), Find([], Nobody()), Find([], other.At));

        // Another machine has its address, or it was set up anew: the two are paired again there.
        var there = await Should.ThrowAsync<SealedRefusedException>(taken);
        there.Message.ShouldStartWith("SE1 did not prove the key it was paired with");
        there.At.ShouldBe(other.At);
        // Or where it is announced, which is said as well, whoever announces it.
        var both = await Should.ThrowAsync<SealedRefusedException>(takenAndOther);
        both.Message.ShouldStartWith(there.Message.TrimEnd('.'));
        both.Message.ShouldEndWith($". Nor did what is announced as SE1 at {third.At}: when that is SE1 now, set up anew, it is the one to pair with");
        both.At.ShouldBe(other.At);
        (there.NamesAnother, both.NamesAnother).ShouldBe((false, true));
        // Nobody there: it is off, and whoever is announced as it changes nothing about that.
        await Should.ThrowAsync<SocketException>(off);
        await Should.ThrowAsync<SocketException>(alsoOff);
        var beside = await Should.ThrowAsync<IOException>(offAndOther);
        beside.ShouldNotBeOfType<SealedRefusedException>();
        beside.InnerException.ShouldBeOfType<SocketException>();
        beside.Message.ShouldEndWith($", and what is announced as SE1 at {other.At} did not prove the key it was paired with. If SE1 was set up anew, pair the two again: pilot connect {other.At}");
        // Nowhere on record.
        (await Should.ThrowAsync<IOException>(unknown)).Message.ShouldBe("no address of SE1 is known here, and nothing announces it on the network");
        (await Should.ThrowAsync<IOException>(unknownAndOff)).Message.ShouldBe("no address of SE1 is known here, and nobody answered where SE1 is announced");
        (await Should.ThrowAsync<IOException>(unknownAndOther)).ShouldNotBeOfType<SealedRefusedException>();
    }

    [Theory]
    [InlineData("10.0.0.5:47731", true)]
    [InlineData("laptop.local:1", true)]
    [InlineData("my_laptop-7:65535", true)]
    [InlineData("[fe80::1%4]:47731", true)]
    [InlineData("10.0.0.5:0", false)]
    [InlineData("10.0.0.5:65536", false)]
    [InlineData("10.0.0.5:99999", false)]
    [InlineData("10.0.0.5:99999999999999999999", false)]
    [InlineData("10.0.0.5:-1", false)]
    [InlineData("10.0.0.5:+1", false)]
    [InlineData("10.0.0.5:1\0", false)]
    [InlineData("10.0.0.5:", false)]
    [InlineData("10.0.0.5", false)]
    [InlineData(":47731", false)]
    [InlineData("a b:1", false)]
    [InlineData("a/b:1", false)]
    [InlineData("SE1@10.0.0.5:1", false)]
    [InlineData("http://10.0.0.5:1", false)]
    [InlineData("10.0.0.5\u200e:1", false)]
    [InlineData("\u001b[8m:1", false)]
    [InlineData("[laptop]:1", false)]
    [InlineData("fe80::1:47731", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public async Task AnAddressIsAHostAndAPortAndWhatIsNoneIsNowhereToConnectTo(string? text, bool isAddress)
    {
        NodeClient.IsAddress(text).ShouldBe(isAddress);
        if (text is null)
        {
            return;
        }
        NodeClient.IsEndpoint(text, out var endpoint).ShouldBe(isAddress || text.StartsWith("SE1@", StringComparison.Ordinal));
        new HeldGrant("SE1", text, "t").Address.ShouldBe(isAddress ? text : "");
        (new HeldGrant("SE1", "", "t") with { Address = text }).Address.ShouldBe(isAddress ? text : "");
        if (!isAddress)
        {
            // Whoever has it all the same gets a node that is not reached, and nothing that throws before it is asked.
            using var plain = NodeClient.Remote(text);
            (await Should.ThrowAsync<HttpRequestException>(plain.GetNodeAsync(Ct))).Message.ShouldContain("is no address: that is a host and a port from 1 to 65535");
        }
    }

    [Fact]
    public async Task AnAddressWithAPortThatIsNoneIsRefusedInWordsAndNotListenedFor()
    {
        var (node, here, why) = await NodeTargets.ResolveAsync("10.0.0.5:99999", Ct, discover: (_, _, _) => throw new InvalidOperationException("the network was listened to"));

        (node, here).ShouldBe((null, false));
        why.ShouldBe("10.0.0.5:99999 is no node's address: that is its host and a port from 1 to 65535, as in 192.168.1.20:47731");
    }
}
