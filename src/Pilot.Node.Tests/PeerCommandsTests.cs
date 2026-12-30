using System.Net;
using System.Net.Sockets;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>A write to a peer (pilot #2067): its id is scoped to the peer, a late answer is asked again once by it, a refusal is the answer, and a connection never made is said so.</summary>
public sealed class PeerCommandsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static CommandRequest Create(string? id = null) => new() { Verb = Verbs.CreateFlight, Target = "repo/x", Who = "tests", RequestId = id };

    private sealed class Peer(string name, Func<int, CommandRequest, CommandResult> behave) : IFleetPeer
    {
        public List<CommandRequest> Sent { get; } = [];

        public string Name => name;

        public string Endpoint => "x:1";

        public bool HasGrant => true;

        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken)
        {
            Sent.Add(command);
            return Task.FromResult(behave(Sent.Count, command));
        }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<PullRequestsRow> PullRequestsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public IAsyncEnumerable<PeerJobRows> JobsAsync(PeerStreamPoint? after, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<string[]> JobLastLinesAsync(string remoteId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<JobRow?> FindJobAsync(string remoteId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> repos, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CommandResult> CancelJobAsync(string remoteId, string who, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static CommandResult Made(CommandRequest c) => new() { Verb = c.Verb, Target = c.Target, Who = c.Who, Ok = true, Made = "PIL1", Seq = 1 };

    [Fact]
    public async Task TheIdIsMintedWhenNoneIsGivenAndScopedToThePeer()
    {
        var peer = new Peer("DE1", (_, c) => Made(c));
        await PeerCommands.SendAsync(peer, Create(), Ct);
        await PeerCommands.SendAsync(peer, Create("abc"), Ct);

        var minted = peer.Sent[0].RequestId.ShouldNotBeNull();
        minted.ShouldEndWith("@DE1");
        minted.Length.ShouldBe(32 + 4);
        peer.Sent[1].RequestId.ShouldBe("abc@DE1");
    }

    [Fact]
    public async Task ALateFirstSendIsRepeatedExactlyOnceWithTheSameId()
    {
        var peer = new Peer("DE1", (n, c) => n == 1 ? throw new PeerAnswerLateException("DE1", TimeSpan.FromSeconds(30)) : Made(c));

        var outcome = await PeerCommands.SendAsync(peer, Create("r"), Ct);

        outcome.ShouldBeOfType<PeerOutcome.Answered>().Result.Made.ShouldBe("PIL1");
        peer.Sent.Select(s => s.RequestId).ShouldBe(["r@DE1", "r@DE1"]);
    }

    [Fact]
    public async Task ADroppedConnectionIsRepeatedAndSilenceOnBothIsSilent()
    {
        var peer = new Peer("DE1", (_, _) => throw new IOException("reset"));

        var outcome = await PeerCommands.SendAsync(peer, Create("r"), Ct);

        // Two dropped connections end at once, so nothing was waited on and no figure is given (never "within 0 s").
        var sentence = outcome.ShouldBeOfType<PeerOutcome.Silent>().Sentence;
        sentence.ShouldBe("DE1 took create-flight and has not answered: it may have done it; pilot status --node DE1 shows whether it did");
        sentence.ShouldNotContain("0 s");
        peer.Sent.Count.ShouldBe(2);
    }

    [Fact]
    public async Task ARefusalIsTheAnswerAndIsNotRepeated()
    {
        var peer = new Peer("DE1", (_, c) => new CommandResult { Verb = c.Verb, Target = c.Target, Who = c.Who, Ok = false, Error = "no", Seq = 1 });
        var noEnvelope = new Peer("DE2", (_, _) => throw new PeerRefusedException("DE2 refused create-flight: bad"));

        (await PeerCommands.SendAsync(peer, Create(), Ct)).ShouldBeOfType<PeerOutcome.Answered>().Result.Error.ShouldBe("no");
        (await PeerCommands.SendAsync(noEnvelope, Create(), Ct)).ShouldBeOfType<PeerOutcome.Answered>().Result.Error.ShouldBe("DE2 refused create-flight: bad");
        peer.Sent.ShouldHaveSingleItem();
        noEnvelope.Sent.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task ANeverDeliveredFailureIsNotConnectedAndIsNotRepeated()
    {
        var peer = new Peer("DE1", (_, _) => throw new PeerNeverDeliveredException("DE1", "connection refused"));

        (await PeerCommands.SendAsync(peer, Create(), Ct)).ShouldBeOfType<PeerOutcome.NotConnected>().Why.ShouldContain("connection refused");
        peer.Sent.ShouldHaveSingleItem();
    }

    [Fact]
    public void TheNeverDeliveredTestReadsConstructedExceptions()
    {
        PeerCommands.IsNeverDelivered(new HttpRequestException(HttpRequestError.ConnectionError, "x")).ShouldBeTrue();
        PeerCommands.IsNeverDelivered(new HttpRequestException(HttpRequestError.NameResolutionError, "x")).ShouldBeTrue();
        PeerCommands.IsNeverDelivered(new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused))).ShouldBeTrue();
        PeerCommands.IsNeverDelivered(new SocketException((int)SocketError.HostUnreachable)).ShouldBeTrue();
        PeerCommands.IsNeverDelivered(new PeerAwayException("DE1", DateTimeOffset.UnixEpoch)).ShouldBeTrue();
        PeerCommands.IsNeverDelivered(new OperationCanceledException("x", new TimeoutException())).ShouldBeTrue();

        PeerCommands.IsNeverDelivered(new TimeoutException("x")).ShouldBeFalse();
        PeerCommands.IsNeverDelivered(new PeerAnswerLateException("DE1", TimeSpan.FromSeconds(30))).ShouldBeFalse();
        PeerCommands.IsNeverDelivered(new IOException("reset", new SocketException((int)SocketError.ConnectionReset))).ShouldBeFalse();
        PeerCommands.IsNeverDelivered(new HttpRequestException("x", new SocketException((int)SocketError.ConnectionReset))).ShouldBeFalse();
        PeerCommands.IsNeverDelivered(new OperationCanceledException("caller")).ShouldBeFalse();
    }
}
