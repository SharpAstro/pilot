using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pilot.Contracts;
using Pilot.Node.Sessions;
using Pilot.Node.Tests.Sessions;
using Xunit;

namespace Pilot.Node.Tests;

/// <summary>
/// A real node on a socket and data folder of its own, over the real socket: what the stream and lock tests share.
/// Adapted from tianwen's functional <c>NodeHarness</c>.
/// </summary>
internal sealed class NodeHarness : IAsyncDisposable
{
    private readonly NodeLock _held;

    private NodeHarness(WebApplication app, NodeLock held, string folder, NodeOptions options, FakeClaudeAgents agents, FakeSessionDelivery delivery)
    {
        Agents = agents;
        Delivery = delivery;
        App = app;
        _held = held;
        Folder = folder;
        Options = options;
        Client = new NodeClient(options.SocketPath);
    }

    public WebApplication App { get; }

    /// <summary>The timing of the node's stop: a part over its threshold is written to the test's output (or its writer).</summary>
    internal NodeStopReport StopReport { get; private init; } = new();

    /// <summary>The commands the node was sent over its socket, as they arrived (verb, target, args, why), in order: what a CLI test compares.</summary>
    public SentCommands Sent { get; private init; } = new();

    /// <summary>The temp folder holding the socket and the data folder, deleted on dispose.</summary>
    public string Folder { get; }

    /// <summary>What a harness node's run record says it was started by, so a test can tell it from a real start.</summary>
    public const string RunFactsStartedHow = "NodeHarness (a test node)";

    public NodeOptions Options { get; }

    public string SocketPath => Options.SocketPath;

    public NodeClient Client { get; }

    public NodeState State => App.Services.GetRequiredService<NodeState>();

    /// <summary>The <c>claude agents</c> listing the node's session tracker reads: empty until a test sets it.</summary>
    public FakeClaudeAgents Agents { get; }

    /// <summary>The <c>claude</c> calls behind <c>say</c>: recorded, never run.</summary>
    public FakeSessionDelivery Delivery { get; }

    /// <summary>Leg workers: recorded, never started.</summary>
    public FakeWorkers Workers { get; private init; } = new();

    /// <summary>Leg checks: what they say is the test's.</summary>
    public FakeChecks Checks { get; private init; } = new();

    /// <summary>The script review (#224): passes every script by default and starts no claude; a test of the review gives it a decision.</summary>
    internal FakeScriptReviewer Reviewer { get; private init; } = new();

    /// <summary>The summary's model call: what it answers is the test's; never run.</summary>
    public FakeSummaryModel Summary { get; private init; } = new();

    /// <summary>GitHub: what it says is the test's.</summary>
    public FakeGitHub GitHub { get; private init; } = new();

    /// <summary>The budget reader of every test node: GitHub's word is never had, and no gh starts.</summary>
    internal static readonly Pilot.Node.Flights.GhBudgetReader NoBudgetRead = new(_ => Task.FromResult(false));

    /// <summary>The clock the PR loop's wait between looks runs on; the loop keeps the live 30 s interval on it, so a look comes only when a test advances it (or asks, PrChecks.LookAsync).</summary>
    public TimerTime PrPacing { get; private init; } = new(DateTimeOffset.UtcNow);

    /// <summary>The idea milestone proposal: what it answers is the test's; Claude is never run.</summary>
    public FakeIdeaMilestoner Milestoner { get; private init; } = new();

    /// <summary>The issue break-up: what it proposes is the test's; Claude is never run.</summary>
    public FakeIssueSplitter Splitter { get; private init; } = new();

    private static readonly NodeHeapRow FixedHeap = new() { At = DateTimeOffset.UnixEpoch, HeapBytes = 40L << 20, CommittedBytes = 60L << 20, WorkingSetBytes = 90L << 20 };

    /// <summary>nuget.org: what it lists is the test's.</summary>
    public FakeNuGetFeed NuGet { get; private init; } = new();

    /// <param name="retainedDeltas">How many deltas the node holds for a resuming client.</param>
    /// <param name="holdFirstListing">Keeps the session tracker's first poll waiting until the test releases it.</param>
    /// <param name="lanPort">Listens on the LAN too, on this port, announcing nothing, and on loopback only (no firewall prompt): a client on loopback stands in for one on another machine.</param>
    /// <param name="lanAnnounce">Asks for LAN discovery too; with the loopback-only bind of <paramref name="lanPort"/> the node must still register none (a test of that).</param>
    /// <param name="localOnly">Starts the node local-only, as <c>--local-only</c> does, whatever <paramref name="lanPort"/> asks for.</param>
    /// <param name="folder">A folder to start on (a disposed node's, to start its successor on the same socket path and data); default a new temp one.</param>
    /// <param name="machine">The node's machine prefix (two harness nodes of one fleet need two); default the one this machine has.</param>
    /// <param name="watchtower">Keeps a watchtower, started through the fake workers; off by default, as it would count among them.</param>
    /// <param name="journal">The node's store in place of its files in the data folder: one the test can make fail.</param>
    /// <param name="git">The git the node runs in place of git itself: the in-memory model for a test that is about what the node decides (#952).</param>
    /// <param name="jobLauncher">What starts the node's jobs in place of real shells: an in-memory <c>FakeJobLauncher</c> (#933).</param>
    /// <param name="time">The node's clock in place of <c>TimeProvider.System</c>: a test pinning an instant so no minute or midnight edge splits its windows (#2003).</param>
    /// <param name="onTheNetwork">Has the node of <paramref name="lanPort"/> pair as one on the network does, which may be both ways, and be in a fleet; it still listens on loopback only.</param>
    /// <param name="services">Registrations made after every other, so they win: a test's own restarter or updater.</param>
    /// <param name="sessionPorts">The loopback ports it serves its MCP server and the hooks on, as a node does that sessions talk to; none by default.</param>
    /// <param name="shared">As on a computer where others have an account: it then serves neither of <paramref name="sessionPorts"/>.</param>
    public static async Task<NodeHarness> StartAsync(CancellationToken cancellationToken, int retainedDeltas = NodeState.DefaultRetainedDeltas, bool holdFirstListing = false, bool watchtower = false, int? lanPort = null, bool localOnly = false, string? folder = null, NodeTraffic? traffic = null, string? machine = null, INodeJournal? journal = null, Pilot.Node.Flights.IJobLauncher? jobLauncher = null, Pilot.Node.Flights.IGit? git = null, Pilot.Node.Flights.JobPriority? jobPriority = null, int? olderWire = null, IReadOnlyList<string>? repoRoots = null, NodeSettings? saved = null, JobLimit? maxJobs = null, ITunnelLauncher? tunnelLauncher = null, TunnelProbe? tunnelProbe = null, bool lanAnnounce = false, TimeProvider? time = null, bool onTheNetwork = false, Action<IServiceCollection>? services = null, (int Mcp, int Hooks) sessionPorts = default, bool shared = false)
    {
        // Short: a socket path must fit in 107 bytes, and the temp folder on Windows is already long.
        // An existing folder is a restart: the node starts on the data an earlier one left (see StopKeepingFolderAsync).
        // In a folder of its own under the temp folder, never in it: a flight whose RepoPath is this folder makes its parent a
        // repo root (RepoCatalog), and the node's repo watch then ran git in every clone the other tests had in the temp folder,
        // outlasting the node's stop (MergeFixtureCardTests, 30 s on windows, #559).
        folder ??= Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        TestEnvironment.OwnFolder(folder);
        // The test starting the node, whose every request the node serves on Kestrel's threads, which carry no test: see OwnerFilter.
        var owner = TestEnvironment.CurrentTest();
        var options = new NodeOptions(Path.Combine(folder, NodeSocket.DefaultFileName), Path.Combine(folder, "data"), retainedDeltas, MachinePrefix: machine, Watchtower: watchtower,
            Lan: lanPort is not null, LanPort: lanPort ?? NodeWire.DefaultLanPort, LanAnnounce: lanAnnounce, LocalOnly: localOnly, LanLoopbackOnly: lanPort is not null, MachineSampling: false, JobPriority: jobPriority ?? Pilot.Node.Flights.JobPriority.BelowNormal,
            RepoRootsGiven: repoRoots, Saved: saved, MaxJobs: maxJobs, McpPort: sessionPorts.Mcp, HooksPort: sessionPorts.Hooks, Shared: shared);
        if (!NodeSocket.TryValidate(options.SocketPath, out var tooLong))
        {
            throw new InvalidOperationException(tooLong);
        }
        if (!NodeLock.TryAcquire(options.SocketPath, out var held, out var refusal))
        {
            throw new InvalidOperationException($"The test node could not take the lock on {options.SocketPath}", refusal);
        }

        var agents = holdFirstListing ? new FakeClaudeAgents().HoldFirstListing() : new FakeClaudeAgents();
        var delivery = new FakeSessionDelivery(agents);
        var workers = new FakeWorkers();
        var checks = new FakeChecks();
        var reviewer = new FakeScriptReviewer();
        var github = new FakeGitHub();
        var nuget = new FakeNuGetFeed();
        var summary = new FakeSummaryModel();
        var milestoner = new FakeIdeaMilestoner();
        var splitter = new FakeIssueSplitter();
        var phase = Stopwatch.StartNew();
        var stopReport = new NodeStopReport();
        var sent = new SentCommands();
        try
        {
            var app = NodeApp.Build(options, held, builder =>
            {
                builder.Services.AddSingleton<IStartupFilter>(new SentFilter(sent));
                if (olderWire is { } wire)
                {
                    builder.Services.AddSingleton<IStartupFilter>(new OlderWireFilter(wire));
                }
                // The node's file logger stays: logs/node.log in the temp data folder.

                builder.Logging.SetMinimumLevel(LogLevel.Warning);
                // A stop that hangs takes the host's 30 s default and fails the test that disposed the node, whichever it was
                // (LanTests on ubuntu and MergeFixtureCardTests on windows, #559's runs, both exactly 30 s). Both causes are fixed
                // (the watchtower's wait for a first poll a quick stop had skipped; the repo watch's git in the temp folder's
                // clones), and the cap stays: StopNodeAsync names what was still running, so a new hang shows as a warning.
                builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = StopCap);
                // Each hosted service's stop is timed, so a slow stop names what held it (pilot #1794, item 3).
                stopReport.LanPort = lanPort;
                stopReport.Wrap(builder.Services);
                // A test node never runs the claude CLI or reads this machine's sessions: it tracks what the test gives it.
                builder.Services.AddSingleton<IClaudeAgents>(agents);
                builder.Services.AddSingleton<ISessionDelivery>(delivery);
                // Nor starts a worker, runs a check or calls GitHub: git, on a repo of the test's own, is real.
                builder.Services.AddSingleton<Pilot.Node.Flights.IWorkerLauncher>(workers);
                builder.Services.AddSingleton<Pilot.Node.Flights.ICheckRunner>(checks);
                // Nor starts claude to review a script: every script passes unless the test decides (#224, process-start guard #933).
                builder.Services.AddSingleton<Pilot.Node.Flights.IScriptReviewer>(reviewer);
                builder.Services.AddSingleton<Pilot.Node.Flights.IGitHub>(github);
                // Nor reads GitHub's budget with gh at a quarter-hour edge: a test across one started gh outside Category=Slow (pilot #1575's merge group).
                builder.Services.AddSingleton(NoBudgetRead);
                builder.Services.AddSingleton<Pilot.Node.Flights.INuGetFeed>(nuget);
                builder.Services.AddSingleton<Pilot.Node.Flights.ISummaryModel>(summary);
                // Nor writes a flight's doing line with Haiku: a test node answers it from a fake, so no node in memory runs claude (pilot #1854).
                builder.Services.AddSingleton<Pilot.Node.Flights.IDoingModel>(new FakeDoingModel());
                // A fixed heap reading, so two reads of GET /node of one idle node are equal (the live one moves between calls).
                builder.Services.AddSingleton<Func<NodeHeapRow>>(() => FixedHeap);
                // The run record begins with facts the test gives, never the test host's job: a test host in a kill-on-close job (a node check job)
                // raised the node-in-job card in every harness node once #1830 made the job read work (pilot #1840).
                builder.Services.AddSingleton<Func<string, NodeRunFacts>>(version => new NodeRunFacts(Environment.ProcessId, DateTimeOffset.UtcNow, version, "the test host", RunFactsStartedHow, null));
                if (traffic is not null)
                {
                    builder.Services.AddSingleton(traffic);
                }
                if (journal is not null)
                {
                    builder.Services.AddSingleton(journal);
                }
                if (git is not null)
                {
                    builder.Services.AddSingleton(git);
                }
                if (jobLauncher is not null)
                {
                    builder.Services.AddSingleton(jobLauncher);
                }
                // Registered last (this callback runs after NodeApp.Services), so it wins over TimeProvider.System.
                if (time is not null)
                {
                    builder.Services.AddSingleton(time);
                }
                if (onTheNetwork)
                {
                    builder.Services.AddSingleton(services => new NodeLan(services.GetRequiredService<NodeState>(), options with { LanLoopbackOnly = false },
                        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<NodeLan>>(), services.GetRequiredService<IWorkOfMachines>()));
                }
                // Nor starts ssh: a test node keeps SSH tunnels only when its test gives a launcher (and a probe, else it asks through the forward).
                if (tunnelLauncher is not null)
                {
                    builder.Services.AddSingleton(tunnelLauncher);
                    if (tunnelProbe is not null)
                    {
                        builder.Services.AddSingleton(tunnelProbe);
                    }
                }
                else
                {
                    builder.Services.AddSingleton(new NoSshTunnels());
                }
                if (owner is not null)
                {
                    builder.Services.AddSingleton<IStartupFilter>(new OwnerFilter(owner));
                }
                // Nor shows a desktop toast or writes the pilot: scheme to HKCU: the toaster runs on a recording runner (#1356).
                builder.Services.AddSingleton<Pilot.Node.Toasts.IToastRunner>(new RecordingToastRunner());
                builder.Services.AddSingleton<Pilot.Node.Toasts.ISchemeRegistry>(new MemorySchemeRegistry());
                builder.Services.AddSingleton<Pilot.Node.Toasts.IToastIdentity>(new RecordingToastIdentity());
                builder.Services.AddSingleton<Pilot.Node.Flights.IIdeaMilestoner>(milestoner);
                builder.Services.AddSingleton<Pilot.Node.Flights.IIssueSplitter>(splitter);
                builder.Services.AddSingleton(new SessionTrackerOptions(
                    new ClaudeProfile(Path.Combine(folder, "claude")),
                    TimeSpan.FromMilliseconds(100),
                    TimeSpan.FromMilliseconds(100),
                    SessionTrackerOptions.DefaultEndedRetention));
                services?.Invoke(builder.Services);
            });
            // The PR loop looks once at start and then on a clock only a test moves: its 30 s look on a slow runner
            // landed a merged flight before the leg a test put after start reached it (pilot #427).
            var prChecks = app.Services.GetRequiredService<Pilot.Node.Flights.PrChecks>();
            var prPacing = new TimerTime(DateTimeOffset.UtcNow);
            prChecks.Pacing = prPacing;
            // The flight sweep likewise: after its sweep at start it waits on a clock no test moves, so a test over a minute long (a
            // loaded machine) does not meet a second sweep that takes a step the test is about to take (MergedUnderLegTests, PIL743).
            app.Services.GetRequiredService<Pilot.Node.Flights.FlightAdvance>().Pacing = new TimerTime(DateTimeOffset.UtcNow);
            Took("build", phase);
            await app.StartAsync(cancellationToken);
            Took("host start", phase);
            // The PR loop's first look happens at start; a test's state is put only after it, so it never lands a half-made flight.
            await app.Services.GetRequiredService<Pilot.Node.Flights.PrChecks>().FirstLook.WaitAsync(cancellationToken);
            Took("PR loop's first look", phase);
            // So is the flight sweep's: it tells the keeper of the Opus count what this node runs, and would free a slot a test had just taken.
            await app.Services.GetRequiredService<Pilot.Node.Flights.FlightAdvance>().FirstSweep.WaitAsync(cancellationToken);
            Took("flight sweep's first sweep", phase);
            // So is the repo watch's first pass: it runs on a pool thread and reads every repo the flights' folders lead to, so one after a
            // test's PutFlight ran worktree list, status and more in the test's own repo while it recorded git runs (#1950).
            await app.Services.GetRequiredService<Pilot.Node.Flights.RepoWatch>().FirstPass.WaitAsync(cancellationToken);
            Took("repo watch's first pass", phase);
            return new NodeHarness(app, held, folder, options, agents, delivery) { Workers = workers, Checks = checks, Reviewer = reviewer, GitHub = github, NuGet = nuget, Summary = summary, Milestoner = milestoner, Splitter = splitter, PrPacing = prPacing, Sent = sent, StopReport = stopReport };
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    /// <summary>Stops the node and leaves its folder, so <c>StartAsync(folder: Folder)</c> starts the next node on the same data; the last one's dispose deletes it.</summary>
    public async Task StopKeepingFolderAsync()
    {
        Client.Dispose();
        await StopNodeAsync();
        await DisposeAppAsync();
        _held.Dispose();
    }

    /// <summary>
    /// Names the test that started the node as the test of every process its requests start (#952's guard): Kestrel runs a request on
    /// a thread that carries no test, so a git a Slow test's node ran for it was a start outside any test, and one an unmarked test's
    /// node ran was not counted against that test. First in the pipeline, so every route's work carries it.
    /// </summary>
    private sealed class OwnerFilter(TestEnvironment.Owner owner) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                // Set in this async lambda, so it flows into the rest of the request and goes when the request does.
                TestEnvironment.CarryOwner(owner);
                await rest(context);
            });
            next(app);
        };
    }

    /// <summary>The commands a node took, read from the body of each POST to the commands route before the node ran it.</summary>
    public sealed class SentCommands
    {
        private readonly List<CommandRequest> _all = [];

        public IReadOnlyList<CommandRequest> All
        {
            get
            {
                lock (_all)
                {
                    return [.. _all];
                }
            }
        }

        internal void Add(CommandRequest command)
        {
            lock (_all)
            {
                _all.Add(command);
            }
        }
    }

    /// <summary>
    /// Makes the node stand for one of an older wire (<c>olderWire</c>): GET /node says that wire, and below 35 the event stream's scope is not
    /// read, so every client gets the whole snapshot, as a node before PIL1723 sent it. The node's code is untouched; only what it is asked and says.
    /// </summary>
    private sealed class OlderWireFilter(int wire) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                if (context.Request.Path == NodeWire.EventsRoute && wire < 35)
                {
                    var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(context.Request.QueryString.Value);
                    query.Remove("scope");
                    context.Request.QueryString = QueryString.Create(query);
                }
                if (context.Request.Method == "GET" && context.Request.Path == NodeWire.NodeRoute)
                {
                    var body = context.Response.Body;
                    using var held = new MemoryStream();
                    context.Response.Body = held;
                    try
                    {
                        await rest(context);
                    }
                    finally
                    {
                        context.Response.Body = body;
                    }
                    var said = System.Text.RegularExpressions.Regex.Replace(System.Text.Encoding.UTF8.GetString(held.ToArray()), "\"wireVersion\"\\s*:\\s*\\d+",
                        $"\"wireVersion\":{wire}", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                    var bytes = System.Text.Encoding.UTF8.GetBytes(said);
                    context.Response.ContentLength = bytes.Length;
                    await body.WriteAsync(bytes, context.RequestAborted);
                    return;
                }
                await rest(context);
            });
            next(app);
        };
    }

    private sealed class SentFilter(SentCommands sent) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, rest) =>
            {
                if (context.Request.Method == "POST" && context.Request.Path == NodeWire.CommandsRoute)
                {
                    context.Request.EnableBuffering();
                    try
                    {
                        if (await System.Text.Json.JsonSerializer.DeserializeAsync(context.Request.Body, PilotJsonContext.Default.CommandRequest, context.RequestAborted) is { } command)
                        {
                            sent.Add(command);
                        }
                    }
                    catch (System.Text.Json.JsonException)
                    {
                    }
                    context.Request.Body.Position = 0;
                }
                await rest(context);
            });
            next(app);
        };
    }

    /// <summary>A phase of the test node's start or stop that took this long or more is written to the test's output.</summary>
    internal static readonly TimeSpan SlowPhase = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Writes <paramref name="what"/> to the test's output when its phase took <see cref="SlowPhase"/> or more, and restarts the
    /// watch for the next phase. A failed test's report carries its output, so a test over its time limit says where the node spent
    /// it: two node tests took 60.8 s each on windows with nothing to say whether the node's start, its stop or the test held them
    /// (pilot #737's CI run 42060034151). The host's own warning (StopNodeAsync) does not reach the console log.
    /// </summary>
    private static void Took(string what, Stopwatch phase)
    {
        if (phase.Elapsed >= SlowPhase)
        {
            try
            {
                TestContext.Current.TestOutputHelper?.WriteLine($"test node: {what} took {phase.Elapsed.TotalSeconds:0.0} s");
            }
            catch (InvalidOperationException)
            {
                // No test is running to take it (a fixture's own teardown).
            }
        }
        phase.Restart();
    }

    private async Task DisposeAppAsync()
    {
        var phase = Stopwatch.StartNew();
        await App.DisposeAsync();
        Took("host dispose", phase);
    }

    /// <summary>How long the test node's stop may take before its hosted services are told to give up.</summary>
    internal static readonly TimeSpan StopCap = TimeSpan.FromSeconds(3);

    /// <summary>Completes when the planners a create started off its reply have finished starting (a create plans its flight, PIL565).</summary>
    public Task PlannedAsync() => App.Services.GetRequiredService<Pilot.Node.Flights.FlightCommander>().WhenAdvancedAsync();

    private async Task StopNodeAsync()
    {
        // A planner still starting holds its plane's files; let it finish before the node and the test's folders go.
        var phase = Stopwatch.StartNew();
        await PlannedAsync();
        Took("planners still starting", phase);
        var took = Stopwatch.StartNew();
        // Read before the stop: a connection a test left open is what Kestrel waits on, and the stop closes it.
        var connections = NodeStopReport.ConnectionsTo(StopReport.LanPort);
        StopReport.StopBegins();
        await App.StopAsync();
        StopReport.StopEnds(connections);
        Took("host stop", phase);
        if (took.Elapsed >= StopCap)
        {
            var running = NodeStopReport.Unwrapped(App.Services.GetServices<IHostedService>()).OfType<BackgroundService>()
                .Where(s => s.ExecuteTask is { IsCompleted: false }).Select(s => s.GetType().Name).ToList();
            TestContext.Current.AddWarning($"The test node's stop took {took.Elapsed.TotalSeconds:0.0} s, its {StopCap.TotalSeconds:0} s cap; " +
                (running.Count > 0 ? $"still running: {string.Join(", ", running)}" : "no background service was still running (a request or a hosted service's own StopAsync held it)"));
        }
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await StopNodeAsync();
        await DisposeAppAsync();
        _held.Dispose();
        try
        {
            TestDirs.DeleteTree(Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A socket file still closing or held by a scanner; the temp folder is the OS's to clear.
        }
        // Lets go of the model, and fails the test when the node asked it something it cannot answer.
        Repos?.Dispose();
    }

    /// <summary>The repos a node started with <see cref="StartOnModelAsync"/> runs git on: the in-memory model under <see cref="Folder"/>, or real git on a PILOT_TEST_REAL_GIT=1 run; null for any other node.</summary>
    public SeededRepos? Repos { get; private set; }

    /// <summary>
    /// A node whose git is the in-memory model (#952), for a test of what the node decides about repos it has on disk: the model owns the node's
    /// folder, so a repo a test makes under it (<see cref="Repos"/>) is the node's repo, and both are answered by the model. The node's dispose lets go of it.
    /// </summary>
    public static async Task<NodeHarness> StartOnModelAsync(CancellationToken cancellationToken, bool watchtower = false, string? machine = null, bool foldersRepoRoot = false)
    {
        var folder = Path.Combine(Path.GetTempPath(), "p2t", Guid.NewGuid().ToString("N")[..8]);
        var repos = new SeededRepos(folder);
        try
        {
            // foldersRepoRoot: the node's own folder is a repo root, so the repos a test seeds under it are the ones the node lists (a repo by name, PIL1862).
            var node = await StartAsync(cancellationToken, folder: folder, git: repos.Git, watchtower: watchtower, machine: machine, repoRoots: foldersRepoRoot ? [folder] : null);
            node.Repos = repos;
            return node;
        }
        catch
        {
            repos.Dispose();
            throw;
        }
    }
}
