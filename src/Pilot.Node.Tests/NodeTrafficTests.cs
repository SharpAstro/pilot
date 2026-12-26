using System.Diagnostics;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Updates;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>The node counts its own network use: its HTTP exactly, its git and gh children as an estimate; an hourly line and a summary row say it.</summary>
public sealed class NodeTrafficTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Canned(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(answer(request));
    }

    [Fact]
    public async Task ACountingHandlerAddsAResponsesAndARequestsBytes()
    {
        var traffic = new NodeTraffic();
        var inner = new Canned(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(new string('x', 1000)) });
        using var invoker = new HttpMessageInvoker(new CountingHandler(traffic) { InnerHandler = inner });

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://example.org/feed/index.json") { Content = new StringContent(new string('y', 300)) };
        using var response = await invoker.SendAsync(request, Ct);
        (await response.Content.ReadAsStringAsync(Ct)).Length.ShouldBe(1000);

        traffic.HttpInSinceStart.ShouldBeInRange(1000, 1300);
        traffic.HttpOutSinceStart.ShouldBeInRange(300, 600);
    }

    [Fact]
    public async Task AResponseWithoutALengthIsCountedByWhatArrived()
    {
        var traffic = new NodeTraffic();
        var inner = new Canned(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(new byte[5000])) });
        using var invoker = new HttpMessageInvoker(new CountingHandler(traffic) { InnerHandler = inner });

        using var response = await invoker.SendAsync(new HttpRequestMessage(HttpMethod.Get, "https://example.org/x"), Ct);

        traffic.HttpInSinceStart.ShouldBeGreaterThanOrEqualTo(5000);
        traffic.HttpOutSinceStart.ShouldBeLessThan(300);
    }

    // Slow: counts the bytes of a real child process (the job object around a real git start), which no fake can stand in for.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task AGitRunAndAGhRunAddToTheCountByTheJobObjectOrAsUnknown()
    {
        // Its own counter, so the git runs of the other test classes (they share NodeTraffic.Shared) cannot move the figure.
        var traffic = new NodeTraffic();

        (await new GitCli(traffic).RunAsync(["--version"], Path.GetTempPath(), Ct)).Ok.ShouldBeTrue();
        traffic.GitRunsSinceStart.ShouldBe(1);
        traffic.GhRunsSinceStart.ShouldBe(0);
        traffic.ChildBytesSinceStart.ShouldBe(0, "a local git run is a run with no bytes");

        // gh's helper starts through the same method; git stands in for the binary, which may not be installed.
        var start = new ProcessStartInfo("git", ["--version"]) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        var (process, counted) = await traffic.StartAsync("gh", start, cancellationToken: Ct);
        using (process)
        using (counted)
        {
            await process.StandardOutput.ReadToEndAsync(Ct);
            await ExitWait.ForAsync(process, "git --version", Ct);
        }

        traffic.GhRunsSinceStart.ShouldBe(1);
        traffic.GitRunsSinceStart.ShouldBe(1);
        if (NodeTraffic.CanMeasureChildren)
        {
            traffic.ChildBytesSinceStart.ShouldBeGreaterThan(0);
        }
        else
        {
            traffic.ChildBytesSinceStart.ShouldBe(0);
        }
    }

    [Fact]
    public async Task AGhStartIsCountedByKindAndCallerInTheWindowOfTheNodesClock()
    {
        var clock = new Clock(new DateTimeOffset(2026, 11, 23, 10, 5, 0, TimeSpan.Zero));
        // The seam hands back this very process, so nothing is started; no bytes are measured, so no job object is made for it.
        var traffic = new NodeTraffic { Time = clock, Starter = _ => Process.GetCurrentProcess() };

        var (process, counted) = await traffic.StartAsync("gh", new ProcessStartInfo("gh", ["pr", "view", "5"]), canUseNetwork: false, Ct, caller: "PrChecks.LookAsync");
        process.Dispose();
        counted.Dispose();
        (await traffic.StartAsync("git", new ProcessStartInfo("git", ["status"]), canUseNetwork: false, Ct, caller: "Git")).Process.Dispose();
        var (unnamed, child) = await traffic.StartAsync("gh", new ProcessStartInfo("gh", ["api", "repos/o/r"]), canUseNetwork: false, Ct);
        unnamed.Dispose();
        child.Dispose();

        clock.Now = clock.Now.AddMinutes(10);
        var window = traffic.GhCalls.Last().ShouldNotBeNull();
        window.Start.ShouldBe(new DateTimeOffset(2026, 11, 23, 10, 0, 0, TimeSpan.Zero));
        window.Calls.ShouldBe(2, "only gh starts are gh calls");
        window.Kinds.Single(k => k.Kind == "pr view").Callers.ShouldBe([("PrChecks.LookAsync", 1L)]);
        window.Kinds.Single(k => k.Kind == "api rest").Callers.ShouldBe([("unknown", 1L)]);
    }

    [Theory]
    [InlineData("fetch --quiet origin", true)]
    [InlineData("-C some/dir push origin HEAD", true)]
    [InlineData("-c user.name=x pull --ff-only", true)]
    [InlineData("ls-remote origin", true)]
    [InlineData("lfs pull", true)]
    [InlineData("lfs pull --include=a.bin,b.bin", true)]
    [InlineData("lfs fetch", true)]
    [InlineData("lfs push origin main", true)]
    [InlineData("lfs checkout", false)]
    [InlineData("lfs ls-files", false)]
    [InlineData("lfs status", false)]
    [InlineData("lfs env", false)]
    [InlineData("lfs version", false)]
    [InlineData("-C some/dir lfs checkout", false)]
    [InlineData("remote update", true)]
    [InlineData("clone https://example.org/r.git", true)]
    [InlineData("status --porcelain", false)]
    [InlineData("log -n 3", false)]
    [InlineData("remote get-url origin", false)]
    [InlineData("--version", false)]
    public void OnlyAGitRunThatCanUseTheNetworkAddsBytes(string command, bool expected) =>
        GitCli.UsesNetwork(command.Split(' ')).ShouldBe(expected);

    // Slow: the update feed's real gh start, counted by the real job object; git stands in for the missing binary.
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ARunThroughTheUpdateFeedsGhIsCounted()
    {
        var traffic = new NodeTraffic();
        // git stands in for gh: "git api ..." fails, which the feed answers with nothing, and the run is counted all the same.
        var feed = new GhReleaseFeed("SharpAstro/pilot", NodeUpdater.Workflows, "git", traffic: traffic);

        (await feed.LatestAsync(Ct)).ShouldBeNull();

        traffic.GhRunsSinceStart.ShouldBe(1);
        traffic.GitRunsSinceStart.ShouldBe(0);
        if (NodeTraffic.CanMeasureChildren)
        {
            traffic.ChildBytesSinceStart.ShouldBeGreaterThan(0);
        }
    }

    [Fact]
    public void ANodeThatJustStartedHasNoLastHourRowUntilAHourItRanInHasEnded()
    {
        var clock = new Clock(new DateTimeOffset(2026, 10, 30, 10, 20, 0, TimeSpan.Zero));
        var traffic = new NodeTraffic { Time = clock };
        traffic.AddHttp(100, 10);

        traffic.LastHourRow().ShouldBeNull();
        clock.Now = new DateTimeOffset(2026, 10, 30, 10, 59, 0, TimeSpan.Zero);
        traffic.LastHourRow().ShouldBeNull();

        clock.Now = new DateTimeOffset(2026, 10, 30, 11, 0, 1, TimeSpan.Zero);
        var row = traffic.LastHourRow().ShouldNotBeNull();
        row.Hour.ShouldBe(new DateTimeOffset(2026, 10, 30, 10, 0, 0, TimeSpan.Zero));
        row.HttpIn.ShouldBe(100);
    }

    [Fact]
    public void TheHourlyRollWritesOneLineWithTheHoursInAndOut()
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var clock = new Clock(new DateTimeOffset(2026, 10, 30, 9, 20, 0, TimeSpan.Zero));
            var traffic = new NodeTraffic { Time = clock };
            var log = new RollingLog("node", folder: folder);
            traffic.AddHttp(received: 12_000, sent: 3_000);
            traffic.AddChild("git", NodeTraffic.CanMeasureChildren ? 7_000 : null);
            traffic.AddChild("gh", NodeTraffic.CanMeasureChildren ? 1_000 : null);

            clock.Now = new DateTimeOffset(2026, 10, 30, 10, 0, 5, TimeSpan.Zero);
            traffic.Roll(line => log.Write(line)).ShouldBeTrue();
            traffic.Roll(line => log.Write(line)).ShouldBeFalse("once per hour");

            var lines = File.ReadAllLines(Path.Combine(folder, "node.log"));
            lines.Length.ShouldBe(1);
            lines[0].ShouldContain("traffic 2026-10-30 09:00Z");
            lines[0].ShouldContain("http in 12000 bytes, out 3000 bytes");
            lines[0].ShouldContain("git runs 1, gh runs 1");
            lines[0].ShouldContain(NodeTraffic.CanMeasureChildren ? "8000 bytes (estimate, upper bound)" : "unknown");
            lines[0].ShouldEndWith("top callers: none");
        }
        finally
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
    }

    [Fact]
    public void TheHourlyLineEndsWithTheTopThreeCallersOfThatHourAndNoOther()
    {
        var clock = new Clock(new DateTimeOffset(2026, 10, 30, 9, 20, 0, TimeSpan.Zero));
        var boot = clock.Now.AddDays(-1);
        var table = new FakeProcessTable().Add(1, 0, "systemd", boot)
            .Add(20, 1, "bash", boot, "bash watch.sh")
            .Add(30, 1, "pwsh", boot, "pwsh -NoProfile")
            .Add(40, 1, "python", boot, "python poll.py")
            .Add(50, 1, "node", boot, "node ui.js");
        var traffic = new NodeTraffic { Time = clock, Callers = new CommandCallers(table, clock) };
        foreach (var (pid, calls) in new[] { (20, 9), (30, 7), (40, 5), (50, 3) })
        {
            for (var i = 0; i < calls; i++)
            {
                traffic.Callers.CountPeer(pid);
            }
        }
        // The next hour's requests are that hour's, however many.
        clock.Now = new DateTimeOffset(2026, 10, 30, 10, 0, 5, TimeSpan.Zero);
        for (var i = 0; i < 100; i++)
        {
            traffic.Callers.CountPeer(50);
        }

        var lines = new List<string>();
        traffic.Roll(lines.Add).ShouldBeTrue();

        var line = lines.ShouldHaveSingleItem();
        line.ShouldStartWith("traffic 2026-10-30 09:00Z");
        line.ShouldEndWith("; top callers: bash 20 (bash watch.sh) 9, pwsh 30 (pwsh -NoProfile) 7, python 40 (python poll.py) 5");
        line.ShouldNotContain("node 50");
    }

    [Fact]
    public void ALanClientAndAnUnresolvedPeerAreCallersOfTheHourToo()
    {
        var clock = new Clock(new DateTimeOffset(2026, 10, 30, 9, 20, 0, TimeSpan.Zero));
        var traffic = new NodeTraffic { Time = clock, Callers = new CommandCallers(new FakeProcessTable(), clock) };
        traffic.Callers.CountLan("laptop");
        traffic.Callers.CountLan("laptop");
        traffic.Callers.CountPeer(null);
        clock.Now = new DateTimeOffset(2026, 10, 30, 10, 0, 5, TimeSpan.Zero);

        var lines = new List<string>();
        traffic.Roll(lines.Add);

        lines.ShouldHaveSingleItem().ShouldEndWith("; top callers: laptop - (LAN grant) 2, unknown - (peer not resolved) 1");
    }

    [Fact]
    public async Task TheLastHoursFigureReachesTheNodesSummaryRow()
    {
        var clock = new Clock(new DateTimeOffset(2026, 10, 30, 9, 20, 0, TimeSpan.Zero));
        var traffic = new NodeTraffic { Time = clock };
        traffic.AddHttp(received: 4_000_000, sent: 1_000_000);
        traffic.AddChild("git", NodeTraffic.CanMeasureChildren ? 9_000_000 : null);
        clock.Now = new DateTimeOffset(2026, 10, 30, 10, 5, 0, TimeSpan.Zero);
        await using var node = await NodeHarness.StartAsync(Ct, traffic: traffic);

        var info = await node.Client.GetNodeAsync(Ct);

        info.Traffic.ShouldNotBeNull();
        info.Traffic.Hour.ShouldBe(new DateTimeOffset(2026, 10, 30, 9, 0, 0, TimeSpan.Zero));
        info.Traffic.HttpIn.ShouldBe(4_000_000);
        info.Traffic.HttpOut.ShouldBe(1_000_000);
        info.Traffic.GitRuns.ShouldBe(1);
        info.Traffic.ChildBytes.ShouldBe(NodeTraffic.CanMeasureChildren ? 9_000_000 : null);
    }
}
