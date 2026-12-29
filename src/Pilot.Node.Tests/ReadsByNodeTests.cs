using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Pilot.Commands;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Shouldly;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// With <c>--node</c> the reads of a paired machine answer for that node and say so (#2023). Two nodes in memory: SE1, this machine's, and DE1, paired with it, each seeded with its own data,
/// so an answer from the wrong one fails. The CLI runs in process against them.
/// </summary>
[Collection(ClientGrantsCollection.Name)]
public sealed class ReadsByNodeTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly DateTimeOffset T0 = new(2026, 12, 29, 9, 0, 0, TimeSpan.Zero);

    // Whether DE1 stands for a node from before the reads were opened: it answers HereOnly to them, as such a node does.
    private sealed class OlderReads : IStartupFilter
    {
        public bool On { get; set; }

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                var path = context.Request.Path.Value ?? "";
                var aJob = path.StartsWith(NodeWire.JobsRoute + "/", StringComparison.Ordinal) && !path.EndsWith("/log", StringComparison.Ordinal);
                if (On && HttpMethods.IsGet(context.Request.Method) && (aJob || path.StartsWith(NodeWire.SpendRoute, StringComparison.Ordinal) || path == NodeWire.DecisionsRoute || path.StartsWith(NodeWire.SettingsRoute, StringComparison.Ordinal)))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsJsonAsync(ResponseEnvelope<CommandResult>.Fail(NodeWire.HereOnly, 403), PilotJsonContext.Default.ResponseEnvelopeCommandResult, cancellationToken: context.RequestAborted);
                    return;
                }
                await rest(context);
            });
            next(app);
        };
    }

    private readonly OlderReads _older = new();
    private NodeHarness? _se1OrNull;
    private NodeHarness? _de1OrNull;
    private PairedTestMachine? _machine;
    private string? _grantsBefore;

    private NodeHarness Se1 => _se1OrNull ?? throw new InvalidOperationException("SE1 has not started");

    private NodeHarness De1 => _de1OrNull ?? throw new InvalidOperationException("DE1 has not started");

    public async ValueTask InitializeAsync()
    {
        _se1OrNull = await StartAsync("SE1", lanPort: null);
        var port = PairedTestMachine.FreePort();
        _de1OrNull = await StartAsync("DE1", port);
        _machine = new PairedTestMachine(Path.Combine(De1.Folder, "se1"));
        new HeldGrants(_machine.Held).SavePaired("DE1", $"127.0.0.1:{port}", await _machine.PairWithAsync(De1, "SE1"));
        _grantsBefore = Environment.GetEnvironmentVariable("PILOT_CLIENT_GRANTS");
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _machine.Held);
    }

    public async ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable("PILOT_CLIENT_GRANTS", _grantsBefore);
        if (_se1OrNull is { } se1)
        {
            await se1.DisposeAsync();
        }
        if (_de1OrNull is { } de1)
        {
            await de1.DisposeAsync();
        }
    }

    // The setup checks run programs on a real node: here each answers that it failed, and none is started.
    private Task<NodeHarness> StartAsync(string machine, int? lanPort)
    {
        var claude = Path.Combine(Path.GetTempPath(), "p2t", "rn-" + Guid.NewGuid().ToString("N")[..8]);
        var callers = new FakeProcessTable().Add(100, 101, "pilot.exe", T0, "pilot").Add(101, 9, "WindowsTerminal.exe", T0.AddMinutes(-1), "WindowsTerminal.exe");
        return NodeHarness.StartAsync(Ct, lanPort: lanPort, machine: machine, jobLauncher: new FakeJobLauncher(TimeProvider.System), services: services =>
        {
            // Who types here is a person at a terminal, whatever runs the tests.
            services.AddSingleton(new CallerChain(callers) { PeerOf = _ => 100, CanLook = true, Sessions = () => [] });
            services.AddSingleton(sp => new NodeSetup(sp.GetRequiredService<NodeOptions>(), "pilot-node", claude)
            {
                SettingsFile = Path.Combine(claude, "settings.json"),
                Run = (_, _, _) => (1, ""),
                ProgramExists = _ => false,
            });
            if (machine == "DE1")
            {
                services.AddSingleton<IStartupFilter>(_older);
            }
        });
    }

    private async Task<(int Exit, string Output, string Error)> OnAsync(string? node, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await PilotCommand.RunAsync(["--node-socket", Se1.SocketPath, .. node is null ? [] : new[] { "--node", node }, .. args], Se1.Folder, output, error, Ct, agent: false);
        return (exit, output.ToString().ReplaceLineEndings("\n"), error.ToString());
    }

    private async Task<string> FromDe1Async(params string[] args)
    {
        var (exit, output, error) = await OnAsync("DE1", args);
        exit.ShouldBe(0, output + error);
        return output;
    }

    private static void Spend(NodeHarness node, string flight, long output)
    {
        var at = DateTimeOffset.UtcNow;
        node.App.Services.GetRequiredService<SpendLedger>().Record("s-" + flight, "n", new SessionRoleInfo(SessionRole.Worker, flight, "leg", null), "worker", 0,
            [new SpendMessage(flight, new MessageUsage(0, 0, 0, output), at, "m", null)], at);
    }

    [Fact]
    public async Task SpendAndItsWasteAreTheNamedNodesOwn()
    {
        Spend(Se1, "SEF1", 7);
        Spend(De1, "DEF1", 9000);

        var spend = await FromDe1Async("spend");
        spend.ShouldContain("DEF1");
        spend.ShouldNotContain("SEF1");
        spend.ShouldContain("9,000 tokens");

        var ledger = De1.App.Services.GetRequiredService<SpendLedger>();
        var waste = ledger.Waste("today", DateTimeOffset.UtcNow, TimeZoneInfo.Local, De1.State.Usage()).ShouldNotBeNull();
        (await FromDe1Async("spend", "--waste")).ShouldContain($"of {waste.WindowWeighted.ToString("N0", CultureInfo.InvariantCulture)} weighted tokens");
    }

    [Fact]
    public async Task DecisionsAreTheNamedNodesOwn()
    {
        Se1.State.RecordDecision("flight/SEF1", "design", "which?", ["a", "b"], "a", "me", "person", "the reason of SE1");
        De1.State.RecordDecision("flight/DEF1", "design", "which?", ["a", "b"], "b", "me", "person", "the reason of DE1");

        var decisions = await FromDe1Async("decisions");

        decisions.ShouldContain("the reason of DE1");
        decisions.ShouldNotContain("the reason of SE1");
    }

    [Fact]
    public async Task SettingsAreTheNamedNodesOwnAndNoSecretIsInWhatItsRoutesSend()
    {
        const string token = "shortcut-secret-4471";
        const string secret = "bench-secret-9082";
        foreach (var (key, value) in new[] { (NodeSettings.ShortcutTokenKey, token), (NodeSettings.BenchSpSecretKey, secret), ("bench-region", "region-of-de1") })
        {
            var saved = await De1.Client.SendAsync(new CommandRequest { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [key, value], Who = "gui" }, Ct);
            saved.Success.ShouldBeTrue(saved.Error);
        }

        var shown = await FromDe1Async("settings", "--all");
        shown.ShouldContain("region-of-de1");
        shown.ShouldNotContain(token);
        shown.ShouldNotContain(secret);

        // The bytes as they are sent, not what a client reads of them.
        using var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (_, ct) =>
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(De1.SocketPath), ct);
                return new NetworkStream(socket, ownsSocket: true);
            },
        };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("http://node") };
        foreach (var route in new[] { NodeWire.SettingsRoute, NodeWire.SettingsChecksRoute })
        {
            using var answer = await http.GetAsync(route, Ct);
            answer.StatusCode.ShouldBe(HttpStatusCode.OK);
            var json = await answer.Content.ReadAsStringAsync(Ct);
            json.ShouldNotContain(token, customMessage: route);
            json.ShouldNotContain(secret, customMessage: route);
        }
    }

    private static JobRow Job(string id, string command, JobState state) => new()
    {
        Id = id, Command = command, Cwd = "/work", State = state, Timeout = TimeSpan.FromMinutes(10), StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
        EndedAt = state == JobState.Running ? null : DateTimeOffset.UtcNow.AddMinutes(-4), LogPath = "/work/log",
    };

    [Fact]
    public async Task AJobThatLeftTheLiveListIsTheNamedNodesAndItsCommandsNameThatNode()
    {
        Se1.State.PutJob(Job("j5", "the job of SE1", JobState.Succeeded));
        De1.State.PutJob(Job("j5", "the job of DE1", JobState.Succeeded) with { Artifacts = [new JobArtifact { Name = "out.txt", Bytes = 3 }] });
        De1.State.RemoveJobs(["j5"]).ShouldBe(1);
        De1.State.PutJob(Job("j6", "a kept job", JobState.Running) with { Kept = new KeptJob() });

        var ended = await FromDe1Async("job", "j5");
        ended.ShouldContain("the job of DE1");
        ended.ShouldNotContain("the job of SE1");
        ended.ShouldContain("`pilot job j5 log --node DE1`");
        ended.ShouldContain("pilot job j5 artifact out.txt --out <path> --node DE1");
        (await FromDe1Async("job", "j6")).ShouldContain("`pilot job j6 follow --node DE1`");

        // Without --node, the commands are this machine's, as before.
        var (_, here, _) = await OnAsync(null, "job", "j5");
        here.ShouldContain("`pilot job j5 log`");
        here.ShouldNotContain("--node");

        var (exit, none, _) = await OnAsync("DE1", "job", "j99");
        (exit, none.Trim()).ShouldBe((1, "refused: there is no job j99"));
    }

    [Theory]
    [InlineData("spend")]
    [InlineData("spend", "--waste")]
    [InlineData("decisions")]
    [InlineData("settings")]
    [InlineData("job", "j5")]
    public async Task ANodeTooOldToOpenAReadSaysSoAndHowToUpdateIt(params string[] command)
    {
        // This machine holds the same things, and must not answer with them.
        Se1.State.PutJob(Job("j5", "the job of SE1", JobState.Succeeded));
        Spend(Se1, "SEF1", 7);
        _older.On = true;

        var (exit, output, _) = await OnAsync("DE1", command);

        exit.ShouldBe(1);
        output.ShouldStartWith("refused: the node DE1 is older than this command (it runs pilot ");
        output.ShouldContain("update it with pilot update --node DE1");
        output.ShouldNotContain("SE1");
        output.ShouldNotContain("there is no job");
    }

    private static MachineRow Machine(int pid) => new()
    {
        SampledAt = DateTimeOffset.UtcNow, CpuPercent = 7, Cores = 8, MemoryUsed = 1L << 30, MemoryTotal = 16L << 30,
        Strays = [new MachineStray { Pid = pid, Name = "testhost.exe", CommandLine = "testhost.exe", StartedAt = DateTimeOffset.UnixEpoch, AgeSeconds = 3600, Owner = "job j1", Reason = "over its time", KillCommand = $"Stop-Process -Id {pid} -Force", NodeLaunched = true }],
    };

    private static void Strays(NodeHarness node, int pid)
    {
        node.State.PutMachine(Machine(pid));
        node.State.PutStrays(Machine(pid).Strays);
    }

    [Fact]
    public async Task StraysNameTheNodeAndTheCommandTheyGiveReachesIt()
    {
        Strays(Se1, 111);
        Strays(De1, 501);

        var plain = await FromDe1Async("strays", "--output-format", "plain");
        plain.ShouldContain("1 stray on DE1:");
        plain.ShouldContain("end it: pilot strays end 501 --node DE1, or by hand on DE1: Stop-Process -Id 501 -Force");
        plain.ShouldNotContain("111");

        var markdown = await FromDe1Async("strays", "--output-format", "markdown");
        markdown.ShouldContain("# pilot strays on DE1");
        markdown.ShouldContain("`pilot strays end 501 --node DE1`, or by hand on DE1 `Stop-Process -Id 501 -Force`");

        (await FromDe1Async("status", "--output-format", "plain")).ShouldContain("strays  1 on DE1 (pilot strays --node DE1 has the kill commands)");
        (await FromDe1Async("status", "--output-format", "markdown")).ShouldContain("**strays** 1 on DE1: ");

        // This machine's text stays as it was.
        var (_, here, _) = await OnAsync(null, "strays", "--output-format", "plain");
        here.ShouldContain("1 stray on this machine:");
        here.ShouldContain("end it: pilot strays end 111, or by hand: Stop-Process -Id 111 -Force");

        // The command as printed, typed on this machine.
        var printed = plain.Split('\n').Single(l => l.Contains("end it: ", StringComparison.Ordinal)).Split("end it: pilot ")[1].Split(',')[0];
        await OnAsync(null, printed.Split(' '));

        De1.Sent.All.ShouldContain(c => c.Verb == Verbs.EndStray && c.Target.StartsWith("process:501@", StringComparison.Ordinal));
        Se1.Sent.All.ShouldNotContain(c => c.Verb == Verbs.EndStray);
    }

    [Fact]
    public async Task GrantsAndTheSwitchesStayThatMachinesOwnAndSayWhereToDoIt()
    {
        var (exit, listed, _) = await OnAsync("DE1", "grants");
        (exit, listed.Trim()).ShouldBe((1, "refused: what DE1 has granted is listed on DE1 alone: run pilot grants in a terminal there"));

        foreach (var (command, verb) in new[]
        {
            (new[] { "grants", "revoke", "g1" }, Verbs.RevokeGrant),
            (["settings", "set", "max-jobs", "2"], Verbs.Set),
            (["settings", "setup", "firewall"], Verbs.Setup),
        })
        {
            var (refused, output, error) = await OnAsync("DE1", command);
            refused.ShouldNotBe(0, output);
            (output + error).ShouldContain(Standing.OnlyAt("DE1", verb));
        }

        // Maintenance is the one setting another machine may change.
        await FromDe1Async("settings", "set", "maintenance", "on");
        De1.App.Services.GetRequiredService<RoleModels>().Maintenance.ShouldBeTrue();
        Se1.App.Services.GetRequiredService<RoleModels>().Maintenance.ShouldBeFalse();
    }
}
