using System.Net.WebSockets;
using Microsoft.Extensions.Hosting;
using Pilot.Contracts;
using Pilot.Node.Remote;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests.Remote;

/// <summary>How a node waits at the relay: only while its person allows it, again after each end, and not faster than the relay can bear.</summary>
public sealed class RelayLineTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task StateAsync(RemoteWorld world, string state) =>
        RemoteWorld.UntilAsync(() => world.Get<RelayLine>().Status.State == state, () => $"not {state}, but {world.Get<RelayLine>().Status}");

    [Fact]
    public async Task AWaitThatDiedWithItsNetworkIsAnEndAndNoFailure()
    {
        // As the keep-alive ends a receive that the other end answers no more.
        using var dead = new DeadSocket();

        (await RelayLine.IsJoinedAsync(dead, Ct)).ShouldBeFalse();
    }

    private sealed class DeadSocket : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Aborted;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) => throw new TaskCanceledException();
        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) => throw new TaskCanceledException();
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    [Fact]
    public async Task ItWaitsOnlyWhileThePersonAllowsIt()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        world.Get<RelayLine>().LookAgain();
        await Task.Delay(300, Ct);
        world.Relay.Shown.ShouldBeEmpty();

        (await world.Get<RemoteAccess>().SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 2, () => $"{world.Relay.Has} wait");
        await StateAsync(world, RemoteStates.Ready);
        world.Relay.Shown.ShouldAllBe(login => login.StartsWith("Bearer ", StringComparison.Ordinal));

        (await world.Get<RemoteAccess>().SwitchAsync(on: false, by: null, Ct)).ShouldBeNull();
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 0, () => $"{world.Relay.Has} still wait");
        var asked = world.Relay.Shown.Count;
        world.Get<RelayLine>().LookAgain();
        await Task.Delay(300, Ct);
        world.Relay.Shown.Count.ShouldBe(asked);
    }

    [Theory]
    [InlineData(401, "The relay does not take this computer's login: sign in with GitHub again")]
    [InlineData(403, "The relay refused this computer")]
    public async Task RefusedItSaysSoAndDoesNotAskOnAndOn(int status, string why)
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        world.Relay.Refuses = status;
        (await world.Get<RemoteAccess>().SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();

        await StateAsync(world, RemoteStates.Refused);
        world.Get<RelayLine>().Status.Line.ShouldStartWith(why);
        // The first pause after a mere failure would be over by now.
        await Task.Delay(2500, Ct);
        world.Relay.Shown.Count.ShouldBe(2);

        // Something was done about it: it asks at once.
        world.Relay.Refuses = null;
        world.Get<RelayLine>().LookAgain();
        await StateAsync(world, RemoteStates.Ready);
    }

    [Fact]
    public async Task TooBusyItIsAskedAgainBeforeLong()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        world.Relay.Refuses = 503;
        (await world.Get<RemoteAccess>().SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();
        await StateAsync(world, RemoteStates.NoNetwork);
        world.Get<RelayLine>().Status.Line.ShouldStartWith("The relay is busy, next try in ");

        world.Relay.Refuses = null;

        await StateAsync(world, RemoteStates.Ready);
    }

    [Fact]
    public async Task TakenOffItsListItSaysSo()
    {
        await using var world = await RemoteWorld.StartAsync();
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 2, () => $"{world.Relay.Has} wait");
        world.Relay.Refuses = 403;

        await world.Relay.EndWaitingAsync(4003);

        await StateAsync(world, RemoteStates.Refused);
        world.Get<RelayLine>().Status.Line.ShouldStartWith("The relay refused this computer");
    }

    [Fact]
    public async Task ItsLoginOverItWaitsAgainAtOnce()
    {
        var time = new RemoteTime(DateTimeOffset.UtcNow);
        await using var world = await RemoteWorld.StartAsync(time: time);
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 2, () => $"{world.Relay.Has} wait");
        time.Pass(TimeSpan.FromHours(1));

        await world.Relay.EndWaitingAsync(4001);

        await RemoteWorld.UntilAsync(() => world.Relay is { Has: 2, Shown.Count: 4 }, () => $"{world.Relay.Has} wait, {world.Relay.Shown.Count} came");
        world.Get<RelayLine>().Status.State.ShouldBe(RemoteStates.Ready);
    }

    [Fact]
    public async Task ARelayThatEndsEachConnectionAtOnceIsNotAskedAsFast()
    {
        await using var world = await RemoteWorld.StartAsync(on: false);
        world.Relay.EndsAtOnce = true;
        (await world.Get<RemoteAccess>().SwitchAsync(on: true, by: null, Ct)).ShouldBeNull();

        await Task.Delay(2500, Ct);

        // Two that wait, each at once and after about a second.
        world.Relay.Shown.Count.ShouldBeInRange(2, 6);
        world.Get<RelayLine>().Status.ShouldSatisfyAllConditions(s => s.State.ShouldBe(RemoteStates.NoNetwork), s => s.Line.ShouldStartWith("The relay ended the connection, next try in "));
    }

    [Fact]
    public async Task AKeyThatCannotBeReadIsSaidAndStopsNoNode()
    {
        await using var world = await RemoteWorld.StartAsync(keyIsGone: true);

        await StateAsync(world, RemoteStates.Refused);

        var line = world.Get<RelayLine>();
        line.Status.Line.ShouldStartWith("This machine's key is not in ");
        // The line says what to do. To ask the relay for access again would not help.
        line.Fix.ShouldBeNull();
        world.Relay.Shown.ShouldBeEmpty();
        world.Get<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested.ShouldBeFalse();
        (await world.PageAsync()).State.ShouldBe(RemoteStates.Refused);
    }

    [Fact]
    public async Task AnErrorThatNobodyThoughtOfEndsOneTryAndNotTheNode()
    {
        await using var world = await RemoteWorld.StartAsync();
        await RemoteWorld.UntilAsync(() => world.Relay.Has == 2, () => $"{world.Relay.Has} wait");
        world.Secrets.Breaks = new InvalidOperationException("the store is\nupside down");

        await world.Relay.EndWaitingAsync(4001);

        await RemoteWorld.UntilAsync(() => world.Get<RelayLine>().Status is { State: RemoteStates.NoNetwork, Line: var line } && line.StartsWith("It failed: the store is upside down, next try in ", StringComparison.Ordinal),
            () => $"it says {world.Get<RelayLine>().Status}");
        world.Get<IHostApplicationLifetime>().ApplicationStopping.IsCancellationRequested.ShouldBeFalse();

        world.Secrets.Breaks = null;
        await StateAsync(world, RemoteStates.Ready);
    }

    [Fact]
    public async Task WithoutALoginItDoesNotEvenTry()
    {
        await using var world = await RemoteWorld.StartAsync(signedIn: false);

        await StateAsync(world, RemoteStates.Refused);

        world.Relay.Shown.ShouldBeEmpty();
    }
}
