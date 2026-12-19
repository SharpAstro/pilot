using Pilot.Node.Flights;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// After the machine wakes or its network returns, the probe asks an away peer at once, then again after the settle steps while it stays away,
/// then back to Every (#1890 item 2). Fake peers count their calls, the signal is a fake and the clock the test's own: nothing waits.
/// </summary>
public sealed class PeerProbeWakeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Ms = TimeSpan.FromMilliseconds(1);

    private sealed class FakeWake(int burstOnSubscribe = 0) : IWakeSignal
    {
        private Action? _onWake;

        public bool Subscribed => _onWake is not null;

        public IDisposable Subscribe(Action onWake)
        {
            _onWake = onWake;
            for (var i = 0; i < burstOnSubscribe; i++)
            {
                onWake();
            }
            return new Unsubscribe(this);
        }

        public void Signal() => _onWake?.Invoke();

        private sealed class Unsubscribe(FakeWake owner) : IDisposable
        {
            public void Dispose() => owner._onWake = null;
        }
    }

    private static (AskedPeer Peer, AwayRig Rig, PeerProbe Probe) Rig(IWakeSignal wake)
    {
        var peer = new AskedPeer(new StubPeer("LE1")) { Mood = PeerMood.Silent };
        var rig = new AwayRig(peer);
        return (peer, rig, new PeerProbe(rig.Fleet, rig.Clock, wake));
    }

    [Fact]
    public async Task A_signal_probes_at_once_with_no_clock_advance_and_an_answer_makes_the_peer_a_peer_again()
    {
        var wake = new FakeWake();
        var (peer, rig, probe) = Rig(wake);
        await probe.StartAsync(Ct);
        try
        {
            await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            var before = peer.NodeCalls;
            peer.Mood = PeerMood.Answers;

            wake.Signal();
            await peer.CallsReached(before + 1).WaitAsync(TimeSpan.FromSeconds(3), Ct);

            await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            rig.Presence.IsAway("LE1").ShouldBeFalse();
            // Nobody is away now, so no settle step follows: the next wait is Every.
            var calls = peer.NodeCalls;
            rig.Clock.Advance(probe.Settle[0] + probe.Settle[1]);
            peer.NodeCalls.ShouldBe(calls);
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task A_peer_that_stays_away_is_asked_again_at_each_settle_step_and_no_more_then_every_Every()
    {
        var wake = new FakeWake();
        var (peer, rig, probe) = Rig(wake);
        await probe.StartAsync(Ct);
        try
        {
            await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            var start = peer.NodeCalls;

            wake.Signal();
            await peer.CallsReached(start + 1).WaitAsync(TimeSpan.FromSeconds(3), Ct);

            foreach (var (step, round) in probe.Settle.Select((s, i) => (s, i + 2)))
            {
                await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
                rig.Clock.Advance(step - Ms);
                peer.NodeCalls.ShouldBe(start + round - 1, $"not before settle step {round - 1} is over");
                rig.Clock.Advance(Ms);
                await peer.CallsReached(start + round).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            }

            // The settle steps are used up: back to Every, with no further quick retry.
            await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            var calls = peer.NodeCalls;
            calls.ShouldBe(start + 1 + probe.Settle.Count);
            rig.Clock.Advance(probe.Every - Ms);
            peer.NodeCalls.ShouldBe(calls);
            rig.Clock.Advance(Ms);
            await peer.CallsReached(calls + 1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task A_burst_of_signals_gives_one_probe()
    {
        var (peer, rig, probe) = Rig(new FakeWake(burstOnSubscribe: 5));
        var before = peer.NodeCalls;
        await probe.StartAsync(Ct);
        try
        {
            await peer.CallsReached(before + 1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
            peer.NodeCalls.ShouldBe(before + 1);
        }
        finally
        {
            await probe.StopAsync(Ct);
        }
    }

    [Fact]
    public async Task With_no_signal_nothing_is_probed_before_Every_and_stopping_unsubscribes()
    {
        var wake = new FakeWake();
        var (peer, rig, probe) = Rig(wake);
        await probe.StartAsync(Ct);
        // StartAsync returns before ExecuteAsync runs on the pool: the loop is at its first wait only once it has subscribed.
        await rig.Clock.WhenWaiting(1).WaitAsync(TimeSpan.FromSeconds(3), Ct);
        wake.Subscribed.ShouldBeTrue();
        var before = peer.NodeCalls;

        rig.Clock.Advance(probe.Every - Ms);
        peer.NodeCalls.ShouldBe(before);

        await probe.StopAsync(Ct);
        wake.Subscribed.ShouldBeFalse();
    }

    [Fact]
    public async Task A_failed_probe_keeps_the_error_and_the_time_and_logs_only_a_changed_error()
    {
        var (peer, rig, probe) = Rig(new FakeWake());
        peer.Error = "Connection refused";
        await probe.ProbeAsync(Ct);
        var logged = rig.Logged.Count;
        logged.ShouldBe(1);
        var first = rig.Presence.FailureOf("LE1").ShouldNotBeNull();
        first.Error.ShouldBe("Connection refused");

        rig.Clock.Advance(TimeSpan.FromMinutes(10));
        await probe.ProbeAsync(Ct);
        rig.Logged.Count.ShouldBe(logged, "the same error again adds no line");
        var second = rig.Presence.FailureOf("LE1").ShouldNotBeNull();
        second.LastAsked.ShouldBeGreaterThan(first.LastAsked);

        peer.Error = "No route to host";
        await probe.ProbeAsync(Ct);
        rig.Logged.Count.ShouldBe(logged + 1, "another error adds exactly one line");
        rig.Logged[^1].ShouldContain("No route to host");
    }
}
