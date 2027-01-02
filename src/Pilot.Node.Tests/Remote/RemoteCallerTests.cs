using LAN.Lib;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>
/// A computer that is not on the network of another one reaches it through the relay (#774): a window of it asks its own node, which connects to the relay and to the other (<see cref="RemoteCaller"/>), and from
/// then on talks to that one as on the same network, within what is open remotely.
/// </summary>
public sealed class RemoteCallerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // A card at home, each about something else, as one about the same would be the same card. And the command that reads it.
    private static CommandRequest Read(RemoteWorld world, string title) =>
        new() { Verb = Verbs.CardShow, Target = Verbs.CardTarget(world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", $"flight/TIA{title.Length}", title).Id), Who = "gui" };

    [Fact]
    public async Task AWindowReachesAComputerThatIsNotOnItsNetwork()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var window = away.Window();

        (await window.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("DU1");
        window.IsThroughRelay.ShouldBeTrue();
        world.Audit.ShouldContain("LE1: Connected (allowed)");

        // The live view, and more than one command: each needs a ticket of its own.
        await using var live = await window.OpenEventsAsync(null, null, Ct, scope: SnapshotScopes.InPlay, client: ClientKinds.Gui);
        (await live.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>().Stream.ShouldBe(world.Node.State.Stream);
        foreach (var title in new[] { "Which name for the release?", "And which date?" })
        {
            (await window.SendAsync(Read(world, title), Ct)).Response.ShouldNotBeNull().Card.ShouldNotBeNull().Title.ShouldBe(title);
            world.Audit.ShouldContain($"LE1: Read a card: {title} (allowed)");
        }
        world.Audit.ShouldNotContain(line => line.Contains("refused", StringComparison.Ordinal));
        // Nobody on the way reads any of it.
        world.Relay.Passed.ShouldNotContain("release");
    }

    [Fact]
    public async Task TheLiveViewIsPackedOnTheWay()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        for (var i = 0; i < 100; i++)
        {
            world.Node.State.RaiseCard(CardBin.ForYou, "a-kind", $"flight/TIA{i}", $"Which name for release {i}?", detail: string.Join(' ', Enumerable.Repeat("The name is on the website too.", 20)));
        }

        await using var live = await away.Window().OpenEventsAsync(null, null, Ct, scope: SnapshotScopes.InPlay, client: ClientKinds.Gui);
        (await live.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>().Cards.Length.ShouldBe(100);

        // 60 KB of details alone.
        world.Relay.Passed.Length.ShouldBeLessThan(30_000);
    }

    [Fact]
    public async Task OnlyProgramsOfThisComputerMayHaveItConnect()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        // A computer that is paired with the one at home and on its network, and would have that one connect to somebody.
        using var paired = new PairedTestMachine();
        await paired.PairWithAsync(world.Node, "SE1");
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new System.Net.Sockets.TcpClient();
                await socket.ConnectAsync(System.Net.IPAddress.Loopback, world.Node.Options.LanPort, cancellationToken);
                return await SealedConnection.AskAsync(socket.GetStream(), await paired.Keys.ReadOrMakeAsync(cancellationToken), away.Home, "DU1", cancellationToken);
            },
        };
        using var http = new HttpClient(handler);

        using var node = await http.GetAsync($"http://du1{NodeWire.NodeRoute}", Ct);
        using var ask = new HttpRequestMessage(HttpMethod.Get, $"http://du1{NodeWire.RemoteToRequest(away.Home, "DU1")}");
        ask.Headers.Connection.Add("Upgrade");
        ask.Headers.Upgrade.Add(new System.Net.Http.Headers.ProductHeaderValue(NodeWire.RemoteToProtocol));
        using var answer = await http.SendAsync(ask, Ct);

        ((int)node.StatusCode, (int)answer.StatusCode).ShouldBe((200, 403));
        (await answer.Content.ReadAsStringAsync(Ct)).ShouldContain(NodeWire.HereOnly);
        world.Relay.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnTheSameNetworkItGoesThereDirectlyAndTheRelayIsNotAsked()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        var window = away.Window(away.AtHome);

        (await window.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("DU1");
        window.IsThroughRelay.ShouldBeFalse();
        // All of it is there to read, as on any network that both are on.
        (await window.GetSettingsAsync(Ct)).Success.ShouldBeTrue();
        world.Relay.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhatIsNotPossibleRemotelyIsNotAskedFor()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var window = away.Window();
        await window.GetNodeAsync(Ct);
        var lines = world.Audit.Length;

        var settings = await window.GetSettingsAsync(Ct);
        // Not 403: a window takes that for a pairing that was taken back.
        (settings.Success, settings.StatusCode).ShouldBe((false, 400));
        settings.Error.ShouldBe("DU1 is connected remotely, and this works only on the same network");
        var change = await window.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = ["autopilot", "off"], Who = "gui" }, Ct);
        (change.Success, change.StatusCode, change.Error).ShouldBe((false, 400, settings.Error));
        var agents = await window.SendAsync(Read(world, "Something else") with { Agent = true }, Ct);
        agents.Error.ShouldBe("DU1 is connected remotely, and then only a person may command it");

        world.Audit.Length.ShouldBe(lines);
    }

    [Fact]
    public async Task ATranscriptIsAskedForOnceAndSaysWhy()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var window = away.Window();
        await window.GetNodeAsync(Ct);

        var closed = await Should.ThrowAsync<ClosedRemotelyException>(() => window.ReadTranscriptAsync("aaaa1111", -1, Ct));

        closed.Message.ShouldBe("DU1 is connected remotely, and this works only on the same network");
    }

    [Fact]
    public async Task ThisComputerSaysWhetherItCanConnectRemotely()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        await using var away = await AwayComputer.StartAsync(world);
        await using var not = await AwayComputer.StartAsync(world, name: "SE1", isSetUp: false);

        (await new OwnNodeWay(away.Node.SocketPath).IsSetUpAsync(Ct)).ShouldBeTrue();
        (await new OwnNodeWay(not.Node.SocketPath).IsSetUpAsync(Ct)).ShouldBeFalse();
        // No node runs there.
        (await new OwnNodeWay(Path.Combine(away.Node.Folder, "none.sock")).IsSetUpAsync(Ct)).ShouldBeFalse();
        world.Relay.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task ACommandWhoseTicketAnotherProgramHasOvertakenIsDoneOnce()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var (window, another) = (away.Window(), away.Window());
        await window.GetNodeAsync(Ct);
        await another.SendAsync(Read(world, "For the command line"), Ct);

        (await window.SendAsync(Read(world, "For the window"), Ct)).Success.ShouldBeTrue();

        world.Audit.Where(line => line.Contains("For the window", StringComparison.Ordinal)).ShouldBe([$"LE1: Read a card: For the window (refused, {RemoteTickets.TooLate})", "LE1: Read a card: For the window (allowed)"]);
    }

    [Fact]
    public async Task AComputerThatIsNotSetUpForItSaysWhatItAlwaysSaid()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world, isSetUp: false);
        var window = away.Window();

        var failed = await Should.ThrowAsync<HttpRequestException>(() => window.GetNodeAsync(Ct));
        RemoteWayException.In(failed).ShouldBeNull();
        world.Relay.Asked.ShouldBeEmpty();
    }

    [Fact]
    public async Task WhyItIsNotReachedIsSaid()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        async Task<string?> WhyAsync()
        {
            // As after a while: a failure is the answer until then.
            away.Wake.Change();
            return RemoteWayException.In(await Should.ThrowAsync<HttpRequestException>(() => away.Window().GetNodeAsync(Ct)))?.Message;
        }
        const string Not = "DU1 is not on this network, and cannot be reached remotely: ";

        await world.AtNodeAsync(Verbs.Setup, RemoteKeys.Block, "LE1");
        (await WhyAsync()).ShouldBe(Not + "LE1 is switched off for remote connections on DU1");

        world.Relay.RefusesDevices = 403;
        (await WhyAsync()).ShouldBe(Not + RelayDoor.RefusedHere);
        world.Relay.RefusesDevices = 401;
        (await WhyAsync()).ShouldBe(Not + RelayDoor.NoLogin);
        world.Relay.RefusesDevices = null;

        await world.AtNodeAsync(Verbs.Set, RemoteKeys.Setting, "off");
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 0, () => "it still waits at the relay");
        (await WhyAsync()).ShouldBe(Not + "DU1 is off, or does not allow remote connections");
    }

    [Fact]
    public async Task AFailureIsTheAnswerForAWhile()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(on: false);
        await using var away = await AwayComputer.StartAsync(world, time: time);

        for (var i = 0; i < 5; i++)
        {
            await using var none = await away.Caller.OpenAsync(away.Home, "DU1", Ct);
            none.Connection.ShouldBeNull();
        }
        world.Relay.Asked.Count.ShouldBe(1);

        // Each time it takes twice as long until the relay is asked again.
        foreach (var (passes, asked) in new[] { (3, 2), (3, 2), (3, 3), (11, 3), (1, 4) })
        {
            time.Pass(TimeSpan.FromSeconds(passes));
            await using var none = await away.Caller.OpenAsync(away.Home, "DU1", Ct);
            world.Relay.Asked.Count.ShouldBe(asked, $"after {passes} s more");
        }

        // On another network it may be quite different.
        away.Wake.Change();
        await using var last = await away.Caller.OpenAsync(away.Home, "DU1", Ct);
        world.Relay.Asked.Count.ShouldBe(5);
    }

    [Fact]
    public async Task WhenTheNetworkChangesWhatIsOpenEndsAndAWindowLooksAnew()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var window = away.Window();
        await using var live = await window.OpenEventsAsync(null, null, Ct, scope: SnapshotScopes.InPlay, client: ClientKinds.Gui);
        (await live.ReadAsync(Ct)).ShouldBeOfType<SnapshotEvent>();

        away.Wake.Change();

        // What the live view ends with is for whoever reads it to say; that it does is what has the window connect again.
        await RemoteWorld.UntilAsync(() => world.Audit.Any(line => line.Contains("Disconnected", StringComparison.Ordinal)), () => string.Join('\n', world.Audit));
        await world.WaitsAsync();
        (await window.GetNodeAsync(Ct)).MachinePrefix.ShouldBe("DU1");
    }

    [Fact]
    public async Task AtHomeAgainWhatWorksOnlyThereWorksAtOnce()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        const string OnlyNear = "DU1 is connected remotely, and this works only on the same network";
        static CommandRequest Maintenance() => new() { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, "on"], Who = "gui" };
        // A window has one connection for its buttons and another for the live view, so neither hears from the other that it is at home again.
        var (buttons, pages) = (away.Window(), away.Window());
        foreach (var window in new[] { buttons, pages })
        {
            await window.GetNodeAsync(Ct);
            window.IsThroughRelay.ShouldBeTrue();
        }
        (await buttons.SendAsync(Maintenance(), Ct)).ShouldSatisfyAllConditions(a => a.Error.ShouldBe(OnlyNear), a => a.StatusCode.ShouldBe(400));
        (await pages.GetSettingsAsync(Ct)).ShouldSatisfyAllConditions(a => a.Error.ShouldBe(OnlyNear), a => a.StatusCode.ShouldBe(400));

        away.ComesHome();

        (await buttons.SendAsync(Maintenance(), Ct)).ShouldSatisfyAllConditions(a => a.Success.ShouldBeTrue(a.Error), a => a.Response.ShouldNotBeNull().Ok.ShouldBeTrue());
        (await pages.GetSettingsAsync(Ct)).Response.ShouldNotBeNull();
        (buttons.IsThroughRelay, pages.IsThroughRelay).ShouldBe((false, false));
    }

    [Fact]
    public async Task AtHomeAgainItIsFoundThoughItHasAnotherAddressNow()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var (network, heard) = ("the office", Array.Empty<LanPeer>());
        var window = away.Window(hears: async cancellationToken =>
        {
            // It announces itself once a second.
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            return heard;
        }, network: () => network);
        await window.GetNodeAsync(Ct);
        window.IsThroughRelay.ShouldBeTrue();

        (network, heard) = ("at home", [away.HomeAnnounced]);
        away.Wake.Change();
        await world.WaitsAsync();

        await window.GetNodeAsync(Ct);
        (window.IsThroughRelay, window.SocketPath).ShouldBe((false, away.AtHome));
    }

    [Fact]
    public async Task WhatNobodyCanBeAskedForSaysWhyAndNotThatItIsConnected()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        var window = away.Window();
        await window.GetNodeAsync(Ct);

        await world.AtNodeAsync(Verbs.Set, RemoteKeys.Setting, "off");
        away.Wake.Change();
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 0, () => "it still waits at the relay");

        var failed = await Should.ThrowAsync<HttpRequestException>(() => window.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, "on"], Who = "gui" }, Ct));
        RemoteWayException.In(failed).ShouldNotBeNull().Message.ShouldBe("DU1 is not on this network, and cannot be reached remotely: DU1 is off, or does not allow remote connections");
    }

    [Fact]
    public async Task AFailureOnTheNetworkBeforeIsNoAnswerOnTheNext()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(on: false);
        await using var away = await AwayComputer.StartAsync(world, time: time);
        // It changes in the middle of a try, as when the laptop wakes.
        world.Relay.Asking = away.Wake.Change;
        await using (var none = await away.Caller.OpenAsync(away.Home, "DU1", Ct))
        {
            none.Why.ShouldNotBeNull();
        }
        world.Relay.Asking = null;

        await using var next = await away.Caller.OpenAsync(away.Home, "DU1", Ct);

        world.Relay.Asked.Count.ShouldBe(2);
    }

    [Fact]
    public async Task AConnectionThatTheNetworkChangedUnderAsItBeganIsOver()
    {
        await using var world = await RemoteWorld.StartAsync();
        await using var away = await AwayComputer.StartAsync(world);
        await world.WaitsAsync();
        world.Relay.Asking = away.Wake.Change;
        await using var call = await away.Caller.OpenAsync(away.Home, "DU1", Ct);
        call.Connection.ShouldNotBeNull();

        // Nobody says anything on it, and it ends all the same.
        await using var program = new System.IO.Pipelines.Pipe().Reader.AsStream();
        await away.Caller.PassOnAsync(call, program, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task TheListsOfBothEndsAreTheSame()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        var open = ((IEndpointRouteBuilder)world.Node.App).DataSources.SelectMany(source => source.Endpoints).OfType<RouteEndpoint>()
            .Select(route => (Route: route.RoutePattern.RawText ?? "", What: RemoteGate.WhatOf(route))).Where(route => route.What is not null).ToArray();

        open.Where(route => route.What != RemoteGate.Commands).Select(route => route.Route).ShouldBe(RemoteOpen.Routes, ignoreOrder: true);
        open.Where(route => route.What == RemoteGate.Commands).Select(route => route.Route).ShouldBe([NodeWire.CommandsRoute]);
        RemoteRules.Approvable.ShouldBeSubsetOf(RemoteOpen.Commands);
    }

    // The command line reads this before it reads the rest, to ask the node that was named for a remote connection.
    [Theory]
    [InlineData("nodes", null)]
    [InlineData("--node-socket a.sock nodes", "a.sock")]
    [InlineData("nodes --node-socket=b.sock", "b.sock")]
    [InlineData("run -- tool --node-socket c.sock", null)]
    [InlineData("nodes --node-socket", null)]
    public void TheNodeSocketThatIsNamedIsTheOneAsked(string line, string? socket) => NodeTargets.NamedSocket(line.Split(' ')).ShouldBe(socket);

    [Theory]
    [InlineData("GET", "/api/v1/node", true)]
    [InlineData("GET", "/api/v1/jobs/j12/log", true)]
    [InlineData("GET", "/api/v1/jobs/j12", true)]
    [InlineData("POST", "/api/v1/commands", true)]
    [InlineData("POST", "/api/v1/node", false)]
    [InlineData("GET", "/api/v1/commands", false)]
    [InlineData("GET", "/api/v1/jobs/", false)]
    [InlineData("GET", "/api/v1/jobs/j12/artifacts/a.png", false)]
    [InlineData("GET", "/api/v1/sessions/s1/transcript", false)]
    [InlineData("GET", "/api/v1/settings", false)]
    public void ADeviceKnowsWhatItMayAskFor(string method, string path, bool open) => RemoteOpen.Takes(new HttpMethod(method), path).ShouldBe(open);
}
