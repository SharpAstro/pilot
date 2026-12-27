using System.Net.WebSockets;
using System.Text.Json;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Tests.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A peer that has not answered for longer than the bound is away (PIL1312): every call on it is skipped with no network attempt, it is said once,
/// and the probe's first answer makes it a peer again. The peers are fakes that count their calls, and the clock is the test's own; nothing waits.
/// The same fake peer carries a claim to the node that keeps the Opus count, so who a refused claim waits behind is held here too (PIL1190).
/// </summary>
public sealed class PeerPresenceTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset Noon = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    private static readonly TimeSpan Bound = TimeSpan.FromHours(1);

    private readonly TimerTime _clock = new(Noon);

    private readonly List<(string Kind, string Title)> _said = [];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "pp-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private sealed class FakePeer(string name) : IFleetPeer
    {
        public bool Down { get; set; } = true;

        public int Calls { get; private set; }

        public int Streams { get; private set; }

        public string Name => name;

        public string Endpoint => name.ToLowerInvariant() + ".local:47731";

        public bool HasGrant { get; set; } = true;

        public bool InFleet => HasGrant;

        /// <summary>What a failed node read says, as the transport phrases it.</summary>
        public string FailMessage { get; set; } = "Unable to connect to the remote server";

        /// <summary>It answers, and lets this machine in no more.</summary>
        public bool Refuses { get; set; }

        /// <summary>Its node read never answers: it ends only when its token is cancelled, as a host that is off and drops the connect.</summary>
        public bool Hangs { get; set; }

        private TaskCompletionSource? _called;

        /// <summary>Completes at the next node read.</summary>
        public Task NextCall()
        {
            _called = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _called.Task;
        }

        public Task<NodeInfo> NodeAsync(CancellationToken cancellationToken)
        {
            Calls++;
            _called?.TrySetResult();
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<NodeInfo>(cancellationToken);
            }
            if (Hangs)
            {
                return HangAsync(cancellationToken);
            }
            if (Down)
            {
                return Task.FromException<NodeInfo>(new WebSocketException(FailMessage));
            }
            return Task.FromResult(new NodeInfo
            {
                WireVersion = NodeWire.Version, Version = "0", MachineName = name, MachinePrefix = name, ProcessId = 1,
                StartedAt = Noon, DataFolder = "/data", SocketPath = "/sock", Stream = "s",
            });
        }

        private static async Task<NodeInfo> HangAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("an infinite wait ended without its token");
        }

        public Task<RepoInfo[]?> ReposAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        // Which node it is it says to anybody, so a refusal shows here first.
        public Task<FleetLoad> LoadAsync(CancellationToken cancellationToken) =>
            Refuses ? Task.FromException<FleetLoad>(new NotPairedException(NodeClient.RefusedHeldGrant(name))) : Task.FromResult(new FleetLoad(null, []));

        /// <summary>Answers a command as the node behind it would; unset, no command is sent to this peer in the test.</summary>
        public Func<CommandRequest, CommandResult>? Answers { get; set; }

        // The answer goes through the wire's JSON, as the LAN carries it.
        public Task<CommandResult> SendAsync(CommandRequest command, CancellationToken cancellationToken) => Answers is { } answers
            ? Task.FromResult(JsonSerializer.Deserialize(JsonSerializer.Serialize(answers(command), PilotJsonContext.Default.CommandResult), PilotJsonContext.Default.CommandResult).ShouldNotBeNull())
            : throw new NotSupportedException();

        public async IAsyncEnumerable<PullRequestsRow> PullRequestsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Streams++;
            await Task.CompletedTask;
            throw Refuses ? new NotPairedException(NodeClient.RefusedHeldGrant(name)) : new WebSocketException("Unable to connect to the remote server");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        /// <summary>What its repo GitHub read route answers (#1503); unset, none, as an older node's 404 reads.</summary>
        public RepoGitHubRead[]? Reads { get; set; }

        /// <summary>The repos each repo GitHub read asked for, in the order asked; the test is single threaded, so a plain list.</summary>
        public List<string[]> ReadsAsked { get; } = [];

        public Task<RepoGitHubRead[]?> RepoGitHubReadsAsync(IReadOnlyCollection<string> repos, CancellationToken cancellationToken)
        {
            ReadsAsked.Add([.. repos]);
            return Task.FromResult(Reads);
        }
    }

    private sealed class OneFleet(IFleetPeer peer) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [peer];
    }

    private (FakePeer Peer, PresenceFleet Fleet, PeerPresence Presence, FleetAdmission Admission) Setup()
    {
        var peer = new FakePeer("LE1");
        var presence = new PeerPresence(_clock, () => Bound, (kind, title, _) => _said.Add((kind, title)));
        var fleet = new PresenceFleet(new OneFleet(peer), presence);
        return (peer, fleet, presence, new FleetAdmission("AA1", _clock) { Fleet = fleet });
    }

    // A fleet whose grant file cannot be read, or that names a peer it has nowhere to look for.
    private sealed class NamedFleet(IReadOnlyCollection<string>? names) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => [];

        public IReadOnlyCollection<string>? Names() => names;
    }

    private sealed class ManyFleet(params IFleetPeer[] peers) : IFleet
    {
        public IReadOnlyList<IFleetPeer> Peers() => peers;
    }

    [Fact]
    public async Task NotCountedNames_are_those_of_the_peers_that_did_not_answer_whatever_their_failure_says()
    {
        // Peers and reads are zipped by index: LE1 answers, DE1 lets this machine in no more, PIL2 fails with a message that reads like a wait's own reason. VM1, which is in no fleet, is no part of it.
        var answers = new FakePeer("LE1") { Down = false };
        var outside = new FakePeer("VM1") { HasGrant = false };
        var refuses = new FakePeer("DE1") { Down = false, Refuses = true };
        var failing = new FakePeer("PIL2") { FailMessage = "refused; PIL1 busy" };
        var admission = new FleetAdmission("AA1", _clock) { Fleet = new ManyFleet(answers, outside, refuses, failing) };

        var view = await admission.RefreshAsync(Ct);

        view.NotCounted.Count.ShouldBe(2);
        view.NotCountedNames.ShouldBe(["DE1", "PIL2"]);
        outside.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_peer_under_the_bound_is_still_asked()
    {
        var (peer, _, _, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound - TimeSpan.FromMinutes(1));
        var view = await admission.RefreshAsync(Ct);

        peer.Calls.ShouldBe(2);
        view.NotCounted.Count.ShouldBe(1);
        view.Away.ShouldBeEmpty();
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_peer_failing_past_the_bound_is_skipped_listed_as_away_and_said_once()
    {
        var (peer, _, _, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        var view = await admission.RefreshAsync(Ct);
        await admission.RefreshAsync(Ct);
        await admission.RefreshAsync(Ct);

        peer.Calls.ShouldBe(1);
        view.NotCounted.ShouldBeEmpty();
        view.Away.ShouldHaveSingleItem().ShouldBe("LE1 away since 2026-11-24 12:00 UTC: skipped until it answers");
        view.Known.ShouldBe(1);
        FleetAdmission.Note(view).ShouldBeNull();
        _said.ShouldHaveSingleItem().ShouldBe(("peer-away", "LE1 away since 2026-11-24 12:00 UTC: skipped until it answers"));
    }

    [Fact]
    public async Task A_peer_that_lets_this_machine_in_no_more_has_answered_so_it_is_named_and_never_goes_away()
    {
        var (peer, fleet, presence, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound / 2);
        peer.Down = false;
        peer.Refuses = true;

        var view = await admission.RefreshAsync(Ct);

        view.NotCounted.ShouldHaveSingleItem().ShouldBe("LE1 no longer lets this machine in: pair the two again");
        presence.FailureOf("LE1").ShouldBeNull();
        // Its streams too, which a node opens for as long as it holds a grant.
        await Should.ThrowAsync<NotPairedException>(async () => await fleet.Peers()[0].PullRequestsAsync(Ct).GetAsyncEnumerator(Ct).MoveNextAsync());
        presence.FailureOf("LE1").ShouldBeNull();
        _clock.Advance(Bound * 2);
        (await admission.RefreshAsync(Ct)).Away.ShouldBeEmpty();
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_fleet_wide_setting_names_an_away_peer_as_unreachable()
    {
        var peer = new FakePeer("LE1");
        var presence = new PeerPresence(_clock, () => Bound, (kind, title, _) => _said.Add((kind, title)));
        var state = new NodeState(new InMemoryJournal(), TimeProvider.System);
        var models = new RoleModels(NodeSettings.With(new NodeSettings(), "opus-cap", ["5"]).Settings.ShouldNotBeNull());
        var gate = new AdmissionGate(state, () => models, "AA1", _clock);
        gate.Fleet.Fleet = new PresenceFleet(new OneFleet(peer), presence);
        await gate.Fleet.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        await gate.Fleet.RefreshAsync(Ct);

        var sent = gate.PushFleet("opus-cap", ["5"]);

        var one = sent.ShouldHaveSingleItem();
        one.Outcome.ShouldBe(AdmissionGate.FleetSendOutcome.Unreachable);
        one.Node.ShouldContain("LE1");
    }

    [Fact]
    public async Task No_pull_request_stream_is_opened_for_an_away_peer_and_no_failure_is_written()
    {
        var (peer, fleet, presence, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        presence.IsAway("LE1").ShouldBeTrue();

        var error = new StringWriter();
        using var cache = new PeerPullRequests(() => fleet, _clock, () => TimeSpan.FromMinutes(1), presence.IsAway) { Error = error, Rescan = TimeSpan.FromHours(1) };
        // Called here, not through StartAsync: .NET 10 runs ExecuteAsync on the pool, so a stop at once may come before the first rescan.
        cache.Follow(Ct);

        // Asked of Follow itself: the PresenceFleet refuses a stream on an away peer with no call on it, so the peer's count alone would not show one kept.
        cache.Follows("LE1").ShouldBeFalse();
        peer.Streams.ShouldBe(0);
        error.ToString().ShouldNotContain("stream failed");
    }

    [Fact]
    public async Task The_probes_first_answer_makes_the_peer_a_peer_again_and_it_is_said_once()
    {
        var (peer, fleet, presence, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        (await admission.RefreshAsync(Ct)).Away.Count.ShouldBe(1);
        var probe = new PeerProbe(fleet, _clock);

        // Still silent: tried once, still away, nothing said again.
        await probe.ProbeAsync(Ct);
        peer.Calls.ShouldBe(2);
        presence.IsAway("LE1").ShouldBeTrue();
        _said.Count.ShouldBe(1);

        peer.Down = false;
        await probe.ProbeAsync(Ct);
        presence.IsAway("LE1").ShouldBeFalse();

        var view = await admission.RefreshAsync(Ct);
        view.Peers.Select(p => p.Name).ShouldBe(["LE1"]);
        view.Away.ShouldBeEmpty();
        _said.Select(s => s.Kind).ShouldBe(["peer-away", "peer-back"]);
    }

    [Fact]
    public async Task A_late_answer_to_a_write_leaves_the_peer_not_failing_and_a_never_delivered_one_marks_it()
    {
        var (peer, fleet, presence, _) = Setup();
        peer.Down = false;
        peer.Answers = _ => throw new PeerAnswerLateException("LE1", TimeSpan.FromSeconds(30));
        var command = new CommandRequest { Verb = Verbs.CreateFlight, Target = "repo/x", Who = "tests" };

        await Should.ThrowAsync<PeerAnswerLateException>(() => fleet.Peers()[0].SendAsync(command, Ct));
        presence.FailureOf("LE1").ShouldBeNull();

        peer.Answers = _ => throw new PeerNeverDeliveredException("LE1", "connection refused");
        await Should.ThrowAsync<PeerNeverDeliveredException>(() => fleet.Peers()[0].SendAsync(command, Ct));
        presence.FailureOf("LE1").ShouldNotBeNull();
    }

    [Fact]
    public async Task A_call_on_an_away_peer_throws_an_IOException_at_once()
    {
        var (peer, fleet, presence, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        var thrown = await Should.ThrowAsync<PeerAwayException>(() => fleet.Peers()[0].NodeAsync(Ct));

        thrown.ShouldBeAssignableTo<IOException>();
        thrown.Message.ShouldBe("LE1 away since 2026-11-24 12:00 UTC: skipped until it answers");
        peer.Calls.ShouldBe(1);
        presence.AwaySince("LE1").ShouldBe(Noon);
        presence.Away().Select(a => a.Name).ShouldBe(["LE1"]);
    }

    // #1503: the node's real fleet is a PresenceFleet over the HeldTokenFleet, so RepoWatch asks its reader peer through this pass-through. Were it
    // dropped, the interface's default would answer none, every node would read every repo itself again, and the share tests (on a bare fleet) stay green.
    [Fact]
    public async Task A_repo_GitHub_read_passes_through_the_presence_fleet_unchanged_and_its_answer_stops_the_away_clock()
    {
        var (peer, fleet, presence, _) = Setup();
        var read = new RepoGitHubRead
        {
            Repo = "SharpAstro/alpha", Machine = "LE1", ReadAt = Noon - TimeSpan.FromMinutes(3), PrioritiesReadAt = Noon - TimeSpan.FromMinutes(4),
            Issues = [new RepoGitHubIssue { Number = 7, Title = "Open one", Milestone = "Next", Labels = ["bug"], Priority = IssuePriority.High }],
            Milestones = [new RepoGitHubMilestone { Number = 2, Title = "Next", OpenIssues = 1 }],
            Ideas = [new RepoGitHubIssue { Number = 9, Title = "An idea", Open = false, Milestone = "Ideas" }],
        };
        peer.Reads = [read];
        // Its node read failed once, so its away clock runs; the read's answer is an answer and stops it.
        await Should.ThrowAsync<WebSocketException>(() => fleet.Peers()[0].NodeAsync(Ct));

        var answer = await fleet.Peers()[0].RepoGitHubReadsAsync(["SharpAstro/alpha", "SharpAstro/beta"], Ct);

        answer.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBeSameAs(read);
        peer.ReadsAsked.ShouldHaveSingleItem().ShouldBe(["SharpAstro/alpha", "SharpAstro/beta"]);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        presence.IsAway("LE1").ShouldBeFalse();

        // A peer that can say nothing (an older node) answers none through it too, not an empty list.
        peer.Reads = null;
        (await fleet.Peers()[0].RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct)).ShouldBeNull();
        peer.ReadsAsked.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_repo_GitHub_read_of_an_away_peer_is_refused_at_once_and_never_reaches_it()
    {
        var (peer, fleet, _, admission) = Setup();
        peer.Reads = [new RepoGitHubRead { Repo = "SharpAstro/alpha", Machine = "LE1", ReadAt = Noon }];
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        var thrown = await Should.ThrowAsync<PeerAwayException>(() => fleet.Peers()[0].RepoGitHubReadsAsync(["SharpAstro/alpha"], Ct));

        thrown.ShouldBeAssignableTo<IOException>();
        thrown.Message.ShouldBe("LE1 away since 2026-11-24 12:00 UTC: skipped until it answers");
        peer.ReadsAsked.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_probe_asks_an_away_peer_once_each_Every_and_not_before()
    {
        var (peer, fleet, presence, admission) = Setup();
        await admission.RefreshAsync(Ct);
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        presence.IsAway("LE1").ShouldBeTrue();
        var probe = new PeerProbe(fleet, _clock);
        probe.Every.ShouldBe(TimeSpan.FromMinutes(10));

        await probe.StartAsync(Ct);
        try
        {
            foreach (var round in new[] { 1, 2, 3 })
            {
                await _clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
                var asked = peer.NextCall();
                _clock.Advance(probe.Every - TimeSpan.FromMilliseconds(1));
                peer.Calls.ShouldBe(round, $"not asked before round {round}'s {probe.Every} are over");
                _clock.Advance(TimeSpan.FromMilliseconds(1));
                await asked.WaitAsync(TimeSpan.FromSeconds(3), Ct);
                peer.Calls.ShouldBe(round + 1);
            }
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
        // Still silent each time: still away, and said only once.
        presence.IsAway("LE1").ShouldBeTrue();
        _said.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_call_its_caller_cancelled_starts_no_away_clock()
    {
        var (peer, fleet, presence, _) = Setup();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<TaskCanceledException>(() => fleet.Peers()[0].NodeAsync(cancelled.Token));
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        peer.Calls.ShouldBe(1);
        presence.IsAway("LE1").ShouldBeFalse();
        presence.Away().ShouldBeEmpty();
        _said.ShouldBeEmpty();

        // The same peer failing while its caller still waits does start it.
        await Should.ThrowAsync<WebSocketException>(() => fleet.Peers()[0].NodeAsync(Ct));
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        presence.IsAway("LE1").ShouldBeTrue();
    }

    [Fact]
    public async Task A_peer_that_hangs_past_the_admission_reads_budget_still_goes_away()
    {
        var (peer, _, presence, admission) = Setup();
        peer.Hangs = true;
        admission.Budget = TimeSpan.FromSeconds(5);

        // The budget runs on the injected clock: the read waits on the hanging peer until the test moves time past it, with no real wait.
        var read = admission.RefreshAsync(Ct);
        await _clock.WhenWaiting(1);
        _clock.Advance(admission.Budget);
        var view = await read;
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        view.NotCounted.ShouldHaveSingleItem().ShouldStartWith("LE1 (did not answer");
        presence.AwaySince("LE1").ShouldBe(Noon + admission.Budget);
    }

    [Fact]
    public void The_presence_lines_land_as_Handled_cards_on_the_node()
    {
        var state = new NodeState(new InMemoryJournal(), _clock);
        var presence = new PeerPresence(_clock, () => Bound, PeerAway.Cards(() => state));
        presence.Failed("LE1");
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        presence.IsAway("LE1").ShouldBeTrue();
        presence.Answered("LE1");

        var cards = state.Cards();
        cards.Select(c => (c.Kind, c.Bin, c.Subject, c.Title)).OrderBy(c => c.Kind, StringComparer.Ordinal).ShouldBe(
        [
            ("peer-away", CardBin.Handled, Verbs.NodeTarget, "LE1 away since 2026-11-24 12:00 UTC: skipped until it answers"),
            ("peer-back", CardBin.Handled, Verbs.NodeTarget, "LE1 answers again"),
        ]);
    }

    // #2211: the node restarts about hourly to update itself, so what it knows of a silent peer is kept in a file.

    private PeerPresenceFile KeptFile => new(PeerPresenceFile.FileIn(_folder));

    // One life of the node: a presence over the same file, and a fleet of the one peer.
    private (PresenceFleet Fleet, PeerPresence Presence) Life(FakePeer peer)
    {
        var presence = new PeerPresence(_clock, () => Bound, (kind, title, _) => _said.Add((kind, title)), null, KeptFile);
        return (new PresenceFleet(new OneFleet(peer), presence), presence);
    }

    private const string AwayLine = "LE1 away since 2026-11-24 12:00 UTC: skipped until it answers";

    // Fails at noon, and past the bound it is said.
    private async Task SayItIsAway(FakePeer peer)
    {
        var (fleet, presence) = Life(peer);
        await Should.ThrowAsync<WebSocketException>(() => fleet.Peers()[0].NodeAsync(Ct));
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        presence.IsAway("LE1").ShouldBeTrue();
        _said.ShouldHaveSingleItem().ShouldBe((PeerAway.Kind, AwayLine));
        _said.Clear();
    }

    [Fact]
    public async Task A_peer_said_to_be_away_is_still_away_after_a_restart_with_its_first_since_and_nothing_said_again()
    {
        var peer = new FakePeer("LE1");
        await SayItIsAway(peer);

        var (fleet, presence) = Life(peer);

        presence.AwaySince("LE1").ShouldBe(Noon);
        _said.ShouldBeEmpty();
        var thrown = await Should.ThrowAsync<PeerAwayException>(() => fleet.Peers()[0].NodeAsync(Ct));
        thrown.Message.ShouldBe(AwayLine);
        peer.Calls.ShouldBe(1);

        peer.Down = false;
        await fleet.PeersAsking()[0].NodeAsync(Ct);
        await fleet.Peers()[0].NodeAsync(Ct);
        _said.ShouldHaveSingleItem().ShouldBe((PeerAway.Returned, "LE1 answers again"));
    }

    [Fact]
    public async Task A_peer_that_began_failing_before_the_restart_is_asked_and_is_said_once_with_the_first_since()
    {
        var peer = new FakePeer("LE1");
        await Should.ThrowAsync<WebSocketException>(() => Life(peer).Fleet.Peers()[0].NodeAsync(Ct));
        _clock.Advance(TimeSpan.FromMinutes(40));

        var (fleet, presence) = Life(peer);
        _clock.Advance(Bound - TimeSpan.FromMinutes(30));
        await Should.ThrowAsync<WebSocketException>(() => fleet.Peers()[0].NodeAsync(Ct));

        peer.Calls.ShouldBe(2);
        presence.AwaySince("LE1").ShouldBe(Noon);
        presence.IsAway("LE1").ShouldBeTrue();
        _said.ShouldHaveSingleItem().ShouldBe((PeerAway.Kind, AwayLine));
    }

    [Fact]
    public async Task A_peer_that_answered_before_the_restart_is_not_kept()
    {
        var peer = new FakePeer("LE1");
        var (fleet, _) = Life(peer);
        await Should.ThrowAsync<WebSocketException>(() => fleet.Peers()[0].NodeAsync(Ct));
        KeptFile.Read().ShouldHaveSingleItem().Name.ShouldBe("LE1");
        peer.Down = false;
        await fleet.Peers()[0].NodeAsync(Ct);

        KeptFile.Read().ShouldBeEmpty();
        _clock.Advance(Bound * 2);
        Life(peer).Presence.FailureOf("LE1").ShouldBeNull();
    }

    [Fact]
    public async Task A_kept_failure_not_yet_said_makes_no_peer_away_before_it_fails_again()
    {
        var peer = new FakePeer("LE1");
        await Should.ThrowAsync<WebSocketException>(() => Life(peer).Fleet.Peers()[0].NodeAsync(Ct));
        _clock.Advance(Bound * 5);

        var (fleet, presence) = Life(peer);
        presence.IsAway("LE1").ShouldBeFalse();
        presence.Away().ShouldBeEmpty();
        _said.ShouldBeEmpty();

        await Should.ThrowAsync<WebSocketException>(() => fleet.Peers()[0].NodeAsync(Ct));
        presence.AwaySince("LE1").ShouldBe(Noon);
        _said.ShouldHaveSingleItem().ShouldBe((PeerAway.Kind, AwayLine));
    }

    [Fact]
    public void The_file_is_written_on_a_change_and_not_on_every_failure()
    {
        var presence = new PeerPresence(_clock, () => Bound, null, null, KeptFile);
        presence.Failed("LE1", "le1.local:47731", "timed out");
        _clock.Advance(TimeSpan.FromMinutes(10));
        presence.Failed("LE1", "le1.local:47731", "timed out");
        KeptFile.Read().ShouldHaveSingleItem().ShouldBe(new KeptPeer("LE1", Noon, Noon, "le1.local:47731", false));

        _clock.Advance(Bound);
        presence.IsAway("LE1").ShouldBeTrue();
        KeptFile.Read().ShouldHaveSingleItem().ShouldBe(new KeptPeer("LE1", Noon, Noon + TimeSpan.FromMinutes(10), "le1.local:47731", true));
    }

    [Fact]
    public async Task The_probe_asks_a_peer_kept_as_away_once_at_the_start_and_then_each_Every()
    {
        var peer = new FakePeer("LE1");
        await SayItIsAway(peer);
        var (fleet, presence) = Life(peer);
        var probe = new PeerProbe(fleet, _clock);
        var asked = peer.NextCall();

        await probe.StartAsync(Ct);
        try
        {
            await asked.WaitAsync(TimeSpan.FromSeconds(3), Ct);
            await _clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            peer.Calls.ShouldBe(2);

            var again = peer.NextCall();
            _clock.Advance(probe.Every - TimeSpan.FromMilliseconds(1));
            peer.Calls.ShouldBe(2);
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            await again.WaitAsync(TimeSpan.FromSeconds(3), Ct);
            peer.Calls.ShouldBe(3);
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
        presence.AwaySince("LE1").ShouldBe(Noon);
        _said.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_kept_name_that_is_no_peer_any_more_is_dropped_from_the_file_at_the_start()
    {
        KeptFile.Save([new KeptPeer("GONE1", Noon, Noon, null, true), new KeptPeer("LE1", Noon, Noon, null, false)]);
        var (fleet, presence) = Life(new FakePeer("LE1"));
        var probe = new PeerProbe(fleet, _clock);

        await probe.StartAsync(Ct);
        try
        {
            await _clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            KeptFile.Read().ShouldHaveSingleItem().Name.ShouldBe("LE1");
            presence.FailureOf("GONE1").ShouldBeNull();
            presence.FailureOf("LE1").ShouldNotBeNull();
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
    }

    [Fact]
    public void The_presence_fleet_names_the_peers_the_fleet_underneath_names()
    {
        var presence = new PeerPresence(_clock, () => Bound);

        new PresenceFleet(new NamedFleet(["SE7"]), presence).Names().ShouldNotBeNull().ShouldBe(["SE7"]);
        new PresenceFleet(new NamedFleet(null), presence).Names().ShouldBeNull();
    }

    [Fact]
    public async Task Names_that_cannot_be_read_at_the_start_forget_no_kept_peer()
    {
        KeptFile.Save([new KeptPeer("LE1", Noon, Noon, null, true)]);
        var presence = new PeerPresence(_clock, () => Bound, null, null, KeptFile);
        var probe = new PeerProbe(new PresenceFleet(new NamedFleet(null), presence), _clock);

        await probe.StartAsync(Ct);
        try
        {
            await _clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            KeptFile.Read().ShouldHaveSingleItem().Name.ShouldBe("LE1");
            presence.FailureOf("LE1").ShouldNotBeNull();
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
    }

    // PIL1190: who a refused claim waits behind rides from the keeper of the Opus count to the asking node, after a marker in the refusal's error.

    private static RoleModels OpusCap(int cap) => new(NodeSettings.With(new NodeSettings(), "opus-cap", [cap.ToString()]).Settings.ShouldNotBeNull());

    private const string Refused = "waiting for an Opus slot: 1 of 1 flying: TIA1 planner on SE1";

    // AA1 keeps the count with the cap at one, and SE1's planner of TIA1 holds the slot; its fake peer hands a command to AA1's gate and keeps each answer.
    private (FakePeer Keeper, List<CommandResult> Answered) KeeperWithItsSlotTaken()
    {
        var gate = new AdmissionGate(new NodeState(new InMemoryJournal(), _clock), () => OpusCap(1), "AA1", _clock);
        gate.Fleet.Claim("SE1", "planner:TIA1", "TIA1 planner", "opus", 1, []).ShouldBeOfType<AdmissionDecision.Admit>();
        var answered = new List<CommandResult>();
        var keeper = new FakePeer("AA1")
        {
            Down = false,
            Answers = command =>
            {
                var answer = gate.Handle(command);
                answered.Add(answer);
                return answer;
            },
        };
        return (keeper, answered);
    }

    [Fact]
    public async Task A_claim_the_keeper_refuses_carries_who_it_waits_behind_to_the_asking_node()
    {
        var (keeper, answered) = KeeperWithItsSlotTaken();
        var asking = new FleetAdmission("DE1", _clock) { Fleet = new OneFleet(keeper) };
        var owner = (await asking.RefreshAsync(Ct)).Peers.ShouldHaveSingleItem();
        asking.IsOwner(asking.Cached).ShouldBeFalse();

        var wait = asking.SendClaim(owner, "worker:PIL5", "PIL5 worker", "opus", AdmissionRole.Worker, "PIL5", force: false).ShouldNotBeNull();

        // The keeper's refusal is its why, then the marker and who: a real newline, not the two characters of an escape.
        answered.ShouldHaveSingleItem().Error.ShouldBe(Refused + "\nbehind: TIA1 on SE1");
        wait.Why.ShouldBe(Refused);
        wait.Behind.ShouldBe("TIA1 on SE1");
    }

    [Fact]
    public void A_start_the_keeper_refuses_waits_behind_the_flight_the_keeper_named()
    {
        var (keeper, _) = KeeperWithItsSlotTaken();
        var state = new NodeState(new InMemoryJournal(), _clock);
        var flight = new FlightRow
        {
            Code = "PIL5", Repo = "pilot", RepoPath = "/r", Issue = 5, Branch = "flight/pil5", Worktree = "/r/pil5", Base = "origin/main",
            State = FlightState.Flying, CreatedAt = Noon,
        };
        state.PutFlight(flight);
        var asking = new AdmissionGate(state, () => OpusCap(1), "DE1", _clock);
        asking.Fleet.Fleet = new OneFleet(keeper);

        var wait = asking.Ask(AdmissionRole.Worker, "opus", flight).ShouldBeOfType<AdmissionDecision.Wait>();

        wait.Why.ShouldBe(Refused);
        wait.Behind.ShouldBe("TIA1 on SE1");
    }

    [Fact]
    public async Task A_refusal_with_no_marker_from_an_older_keeper_is_a_wait_behind_nobody()
    {
        var keeper = new FakePeer("AA1")
        {
            Down = false,
            Answers = command => new CommandResult { Verb = command.Verb, Target = command.Target, Who = command.Who, Seq = 1, Ok = false, Error = Refused },
        };
        var asking = new FleetAdmission("DE1", _clock) { Fleet = new OneFleet(keeper) };
        var owner = (await asking.RefreshAsync(Ct)).Peers.ShouldHaveSingleItem();

        var wait = asking.SendClaim(owner, "worker:PIL5", "PIL5 worker", "opus", AdmissionRole.Worker, "PIL5", force: false).ShouldNotBeNull();

        wait.Why.ShouldBe(Refused);
        wait.Behind.ShouldBeNull();
    }
}

/// <summary>What <see cref="PeerPresence"/> keeps of a failing peer and writes to the log (#1890).</summary>
public sealed class PeerPresenceFailureTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromHours(1);

    private readonly TimerTime _clock = new(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    private readonly List<string> _log = [];

    private PeerPresence Presence() => new(_clock, () => Bound, null, _log.Add);

    [Fact]
    public void ItKeepsTheFirstFailureTheLastAskTheAddressAndTheLastError()
    {
        var presence = Presence();
        presence.Failed("LE1", "le1.local:47731", "timed out");
        _clock.Advance(TimeSpan.FromMinutes(5));
        presence.Failed("LE1", "le1.local:47731", "refused");

        var failure = presence.FailureOf("LE1").ShouldNotBeNull();
        failure.Since.ShouldBe(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        failure.LastAsked.ShouldBe(new DateTimeOffset(2026, 12, 19, 12, 5, 0, TimeSpan.Zero));
        failure.Endpoint.ShouldBe("le1.local:47731");
        failure.Error.ShouldBe("refused");
        presence.Answered("LE1");
        presence.FailureOf("LE1").ShouldBeNull();
    }

    [Fact]
    public void NothingIsLoggedBeforeThePeerIsAway()
    {
        var presence = Presence();
        presence.Failed("LE1", "le1.local:47731", "timed out");
        presence.Failed("LE1", "le1.local:47731", "refused");

        _log.ShouldBeEmpty();
    }

    [Fact]
    public void OneLineIsWrittenWhenThePeerGoesAwayNamingTheAddressAndTheError()
    {
        var presence = Presence();
        presence.Failed("LE1", "le1.local:47731", "timed out");
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));

        presence.IsAway("LE1").ShouldBeTrue();
        presence.IsAway("LE1").ShouldBeTrue();

        _log.ShouldBe(["LE1 (le1.local:47731) did not answer: timed out"]);
    }

    [Fact]
    public void ALaterFailureWithTheSameErrorWritesNothingAndAChangedErrorWritesOneLine()
    {
        var presence = Presence();
        presence.Failed("LE1", "le1.local:47731", "timed out");
        _clock.Advance(Bound + TimeSpan.FromMinutes(1));
        presence.IsAway("LE1").ShouldBeTrue();
        _log.Clear();

        presence.Failed("LE1", "le1.local:47731", "timed out");
        presence.Failed("LE1", "le1.local:47731", "timed out");
        _log.ShouldBeEmpty();

        presence.Failed("LE1", "le1.local:47731", "connection refused");
        presence.Failed("LE1", "le1.local:47731", "connection refused");
        _log.ShouldBe(["LE1 (le1.local:47731) did not answer: connection refused"]);
    }
}
