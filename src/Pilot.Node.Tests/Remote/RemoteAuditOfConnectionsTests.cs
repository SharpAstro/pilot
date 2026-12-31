using System.Net.WebSockets;
using System.Text.RegularExpressions;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>The audit log leaves nothing out: every try to connect has a line and every connection its end, however either came to it, and so has everything that changes who may connect.</summary>
public sealed partial class RemoteAuditOfConnectionsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex(@"(\d+) more tr(?:y was|ies were) only counted")]
    private static partial Regex OnlyCounted { get; }

    // The time passes where a test says so, and nowhere else: how long a connection lasted is in its line.
    private static RemoteTime Still() => new(DateTimeOffset.UtcNow);

    /// <summary>Has <paramref name="device"/> connect, and leaves that as a pilot leaves it that crashed then, or whose computer went off.</summary>
    private static async Task LeaveOpenAsync(RemoteWorld world, RemoteTestDevice device)
    {
        var devices = world.Get<RemoteDevices>();
        (await device.RefusedAsync()).ShouldBeNull();
        // The last thing that is kept of a connection, after its line in the log.
        await RemoteWorld.UntilAsync(() => devices.Of(device.Key).Ended is not null, () => "the connection has not ended");
        devices.Change(device.Key, kept => kept with { Ended = null });
    }

    [Theory]
    [InlineData(false, nameof(IOException), "the connection broke off")]
    [InlineData(false, nameof(WebSocketException), "the connection broke off")]
    [InlineData(true, nameof(WebSocketException), "the connection broke off")]
    [InlineData(true, nameof(InvalidOperationException), "an error here ended it")]
    public async Task ATryThatBreaksOffHasItsLine(bool isKnown, string error, string what)
    {
        await using var world = await RemoteWorld.StartAsync();
        var laptop = await world.PairAsync("LE1");
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        if (isKnown)
        {
            await laptop.ProveAsync(device);
        }

        device.Break(error switch { nameof(IOException) => new IOException("gone"), nameof(WebSocketException) => new WebSocketException("gone"), _ => new InvalidOperationException("a mistake") });

        // A mistake of pilot's own is the node's log to say, with where it was made.
        await (error == nameof(InvalidOperationException) ? Should.ThrowAsync<InvalidOperationException>(serving) : serving);
        world.Audit[^1].ShouldBe(isKnown ? $"LE1: Tried to connect (failed, {what} before it was let in)" : $"-: Tried to connect (failed, {what} before it said who it is)");
        world.Audit.Count(l => l.Contains("Tried to connect", StringComparison.Ordinal)).ShouldBe(1);
    }

    [Theory]
    [InlineData(true, "it took too long and was cut off")]
    [InlineData(false, "pilot stopped")]
    public async Task WhoeverSaysNothingHasALineOnceThatIsOver(bool waits, string what)
    {
        await using var world = await RemoteWorld.StartAsync();
        var access = world.Get<RemoteAccess>();
        access.StartLimit = waits ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromHours(1);
        using var stops = new CancellationTokenSource();
        var serving = access.ServeAsync(RemoteWay.Make().Node, stops.Token);
        if (!waits)
        {
            await stops.CancelAsync();
        }

        await serving;

        world.Audit[^1].ShouldBe($"-: Tried to connect (failed, {what} before it said who it is)");
    }

    [Fact]
    public async Task ADeviceThatIsGoneAsItIsLetInHasTheEndOfItsConnectionToo()
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        var connection = await laptop.ProveAsync(device);
        node.WriteFails = new IOException("gone");

        await Should.ThrowAsync<IOException>(laptop.GreetAsync(connection));
        await serving;

        world.Audit[^2..].ShouldBe(["LE1: Connected (allowed)", "LE1: Disconnected (allowed, after 0 s, 0 requests; the connection broke off before it was let in)"]);
        (await world.PageAsync()).Devices.ShouldHaveSingleItem().ConnectedSince.ShouldBeNull();
    }

    [Fact]
    public async Task ADeviceThatIsGoneBeforeItHearsThatItIsRefusedHasThatOneLine()
    {
        await using var world = await RemoteWorld.StartAsync();
        var stranger = await world.StrangerAsync();
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        var connection = await stranger.ProveAsync(device);
        node.WriteFails = new IOException("gone");

        await Should.ThrowAsync<IOException>(stranger.GreetAsync(connection));
        await serving;

        world.Audit.Where(l => l.Contains("Tried to connect", StringComparison.Ordinal)).ShouldBe(["?: Tried to connect (refused, it is not paired with DU1: pair the two in person first)"]);
    }

    [Theory]
    [InlineData(false, "the connection broke off")]
    [InlineData(true, "what arrived was not what the device had sent, so it was cut off")]
    public async Task TheEndSaysWhatBrokeIt(bool isAltered, string why)
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        var (device, node) = RemoteWay.Make();
        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        var (connection, answer) = await laptop.GreetAsync(await laptop.ProveAsync(device));
        using var client = new RemoteTestClient(connection, answer);
        (await client.SeeAsync(NodeWire.NodeRoute)).Status.ShouldBe(200);

        if (isAltered)
        {
            // Somebody on the way adds a message of their own: a length, and as many bytes that no key has sealed.
            await device.WriteAsync((byte[])[0, 0, 0, 40, .. new byte[40]], Ct);
        }
        else
        {
            device.Break(new WebSocketException("gone"));
        }
        await serving;

        world.Audit[^1].ShouldBe($"LE1: Disconnected (allowed, after 0 s, 1 request; {why})");
    }

    [Fact]
    public async Task ADeviceThatGoesWhilePilotTellsItSomethingHasOnlyLeft()
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        using (var client = await laptop.ConnectAsync())
        {
            using var view = await client.WatchAsync();
            await RemoteTestClient.NextAsync(view);
        }
        await RemoteWorld.UntilAsync(() =>
        {
            world.Node.State.RaiseCard(CardBin.Handled, "told", Verbs.NodeTarget, "Something happened");
            return world.Audit[^1].StartsWith("LE1: Disconnected", StringComparison.Ordinal);
        }, () => string.Join('\n', world.Audit));

        world.Audit[^1].ShouldBe("LE1: Disconnected (allowed, after 0 s, 1 request)");
    }

    [Fact]
    public async Task ADeviceOfWhichNothingCanBeKeptIsCutOffAndItsEndSaysWhy()
    {
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var laptop = await world.PairAsync("LE1");
        // Where the list of devices is written first.
        Directory.CreateDirectory(Path.Combine(world.Node.Options.DataFolder, "remote-devices.json.tmp"));
        var (device, node) = RemoteWay.Make();

        var serving = world.Get<RemoteAccess>().ServeAsync(node, Ct);
        (await laptop.GreetAsync(await laptop.ProveAsync(device))).Answer.Refused.ShouldBeNull();
        await serving;

        world.Audit[^1].ShouldStartWith("LE1: Disconnected (allowed, after 0 s, 0 requests; ");
        world.Audit[^1].ShouldContain("remote-devices.json could not be written");
    }

    [Fact]
    public async Task WhatWasOpenWhenPilotEndedWithoutAWordHasItsEndAtTheNextStart()
    {
        await using var world = await RemoteWorld.StartAsync();
        var laptop = await world.PairAsync("LE1");
        await LeaveOpenAsync(world, laptop);
        var last = world.Get<RemoteAudit>().Read(most: 1).Entries[0].At;

        await world.Get<RemoteAccess>().SayStartedAsync(Ct);

        const string Started = "-: pilot started, with remote connections on (changed, LE1 may connect)";
        world.Audit[^2..].ShouldBe(["LE1: Disconnected (allowed, pilot ended before it did, and could not write when)", Started]);
        // It was there until then at least, and the page has no better time either.
        world.Get<RemoteDevices>().Of(laptop.Key).Ended.ShouldBe(last);
        await world.Get<RemoteAccess>().SayStartedAsync(Ct);
        world.Audit[^2..].ShouldBe([Started, Started]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TriesThatAreOnlyCountedAreToldOfWithoutAnotherOne(bool asTimePasses)
    {
        // The time stands still, so no more lines are let in than those at once.
        await using var world = await RemoteWorld.StartAsync(time: Still());
        var access = world.Get<RemoteAccess>();
        access.CountedLimit = asTimePasses ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromHours(1);
        const int Lines = 30;

        for (var i = 0; i < Lines + 5; i++)
        {
            var (device, node) = RemoteWay.Make();
            device.Dispose();
            await access.ServeAsync(node, Ct);
        }
        int Counted() => world.Audit.Sum(l => OnlyCounted.Match(l) is { Success: true } count ? int.Parse(count.Groups[1].Value) : 0);
        if (!asTimePasses)
        {
            Counted().ShouldBe(0);
            await world.Node.App.StopAsync(Ct);
        }

        await RemoteWorld.UntilAsync(() => Counted() == 5, () => string.Join('\n', world.Audit[Lines..]));
        world.Audit.Count(l => l.Contains("did not say who it is", StringComparison.Ordinal)).ShouldBe(Lines);
    }

    [Fact]
    public async Task WhatHappensWhileTheLogCannotBeWrittenIsToldOnceItCan()
    {
        var time = Still();
        await using var world = await RemoteWorld.StartAsync(time: time);
        await LeaveOpenAsync(world, await world.PairAsync("LE1"));
        var access = world.Get<RemoteAccess>();
        // The next month's file cannot be made, and what is there can be read.
        time.Pass(TimeSpan.FromDays(31));
        var inTheWay = Directory.CreateDirectory(Path.Combine(world.Get<RemoteAudit>().Folder, $"remote-{time.GetUtcNow():yyyy-MM}.jsonl"));
        var lines = world.Audit.Length;

        await access.SayStartedAsync(Ct);
        await NobodyAsync();
        await NobodyAsync();
        world.Audit.Length.ShouldBe(lines);
        inTheWay.Delete();
        await NobodyAsync();
        await access.SayStartedAsync(Ct);

        world.Audit[lines..].ShouldBe(
        [
            "-: Tried to connect (refused, it asked for another computer, or did not say who it is; 2 more tries were only counted since the line before)",
            "LE1: Disconnected (allowed, pilot ended before it did, and could not write when)",
            "-: pilot started, with remote connections on (changed, LE1 may connect)",
        ]);

        async Task NobodyAsync()
        {
            var (device, node) = RemoteWay.Make();
            device.Dispose();
            await access.ServeAsync(node, Ct);
        }
    }

    [Fact]
    public async Task WhoMayConnectIsInTheLogAtEveryPoint()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        var phone = await world.PairAsync("PX9");
        await world.PairAsync("LE1");
        (await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Block, "PX9")).Error.ShouldBeNull();
        var access = world.Get<RemoteAccess>();
        // While they are off nobody may, whoever is paired.
        world.Audit.ShouldBe(["-: PX9 switched off (changed)"]);

        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        await world.PairAsync("SE1");
        await world.UnpairAsync("PX9");
        await world.PairAsync("PX9", phone);
        await world.UnpairAsync("LE1");
        (await access.SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
        await world.UnpairAsync("SE1");
        access.AskInClaude(on: true, by: null).ShouldBeNull();
        (await access.SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        // A start that comes to its line only now has nothing to add: they were off as pilot started.
        await access.SayStartedAsync(Ct);

        world.Audit[1..].ShouldBe(
        [
            "-: Remote connections switched on (changed, LE1 may connect)",
            "-: SE1 paired, so it may connect (changed)",
            "-: PX9 unpaired (changed)",
            "-: PX9 paired; it stays switched off (changed)",
            "-: LE1 unpaired (changed)",
            "-: Remote connections switched off (changed)",
            "-: Approval in the Claude app switched on (changed)",
            "-: Remote connections switched on (changed, no device may connect yet; approval in the Claude app is on)",
        ]);
        world.Get<RemoteAudit>().Read(search: "SE1 paired").Entries.ShouldHaveSingleItem().ShouldSatisfyAllConditions(e => e.By.ShouldBeNull(), e => e.Key.ShouldNotBeNull());
    }
}
