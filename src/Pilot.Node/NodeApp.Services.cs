using System.Globalization;
using LAN.Lib;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Remote;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node;

public static partial class NodeApp
{
    /// <summary>The node log, and what writes to it: no console provider, stderr goes to the same file.</summary>
    private static LogWriter AddLogging(WebApplicationBuilder builder, NodeOptions options)
    {
        // The host's own start and stop lines stay; a line per request does not, as every client polls and streams.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // The node writes to logs/node.log and nowhere else (pilot #416): no console provider, and what was written to stderr
        // goes to the same file through LogWriter. Stderr is left for a catastrophic error the log cannot take.
        builder.Logging.ClearProviders();
        var log = NodeLog(options);
        var logWriter = new LogWriter(log);
        builder.Logging.AddProvider(new FileLoggerProvider(log));
        NodeTraffic.Shared.Log = logWriter;
        builder.Services.AddSingleton(log);
        builder.Services.AddSingleton(logWriter);
        // First, so its start line leads and its stop line (hosts stop in reverse) closes the log of this run.
        builder.Services.AddHostedService(services => new NodeLifecycleLog(options, log, services));
        AddRebootPrep(builder, options);
        return logWriter;
    }

    /// <summary>The options, the clock, the node's traffic count and the JSON the host speaks.</summary>
    private static void AddCore(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.ConfigureHttpJsonOptions(json => json.SerializerOptions.TypeInfoResolverChain.Insert(0, PilotJsonContext.Default));
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(NodeTraffic.Shared);
        // Who made each request, per clock hour (#870): kept by the node's traffic count, whose hourly line names the top callers,
        // and counted by one middleware ahead of every route (UseCommandCallers).
        builder.Services.AddSingleton(services => services.GetRequiredService<NodeTraffic>().Callers);
        // What GET /node reads the heap with: the live figures, unless a test host registers a fixed reading after this (a live
        // working set moves between any two calls, so two `pilot status` outputs of one node would never be equal).
        builder.Services.AddSingleton<Func<NodeHeapRow>>(_ => () => NodeHeap.Read());
        // What a start that did not come through NodeProgram begins the run record with: the real process's facts, unless a test host registers its own after this (pilot #1840).
        builder.Services.AddSingleton<Func<string, NodeRunFacts>>(_ => NodeEnds.Facts);
        builder.Services.AddHostedService(services => new GhCallLog(services.GetRequiredService<NodeTraffic>().GhCalls, line => services.GetRequiredService<RollingLog>().Write(line), services.GetRequiredService<TimeProvider>(),
            services.GetService<GhBudgetReader>()?.Read ?? GhCli.ReadBudgetAsync, NodeTraffic.Shared.GhBudget));
        builder.Services.AddHostedService(services => new TrafficLog(services.GetRequiredService<NodeTraffic>(), services.GetRequiredService<RollingLog>(), services.GetRequiredService<TimeProvider>()));
    }

    /// <summary>The store (the journal, the node's state) and what shows it: the page views and the event hub.</summary>
    private static void AddState(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        // The store: the node's events as files in its data folder, read back on the next start (FileJournal).
        builder.Services.AddSingleton<INodeJournal>(_ => new FileJournal(Path.Combine(options.DataFolder, "store")));
        // The state is built on the store here, and a store that cannot be read is set aside and started again from a backup (StoreRecovery).
        // A store from a newer node still throws StoreTooNewException from here, which NodeProgram turns into its refusal.
        builder.Services.AddSingleton(services =>
        {
            var time = services.GetRequiredService<TimeProvider>();
            return StoreRecovery.Open(
                services.GetRequiredService<INodeJournal>(),
                journal =>
                {
                    var state = new NodeState(journal, time, options.RetainedDeltas, NodeTraffic.Shared.GhBudget)
                    {
                        Error = logWriter,
                        StageLog = line => logWriter.WriteLine(line),
                        Designs = () => services.GetRequiredService<Pilot.Node.Designs.DesignStore>().List(),
                        TokensByFlight = () => services.GetRequiredService<SpendLedger>().TokensByFlight(),
                        Archive = new FlightArchive(options.DataFolder, logWriter),
                        JobRecords = new JobRecords(options.DataFolder) { Error = logWriter },
                        PrReviewRecords = new PrReviewRecords(options.DataFolder) { Error = logWriter },
                    };
                    state.KeepReadingsIn(new FiveHourReadingsFile(FiveHourReadingsFile.FileIn(options.DataFolder)) { Error = logWriter }); // the 5-hour readings survive a restart (#1459)
                    // A card about to ring goes to the brain first (PIL855); resolved at the first ring, as the brain needs the watchtower, which needs this state.
                    state.RingJudge = new RingJudge(state, () => services.GetRequiredService<IBrain>()) { Log = line => logWriter.WriteLine(line) };
                    return state;
                },
                time);
        });
        // The line in node.log and node-start.log and the card, when the start was from a backup: said when the host starts, with every service
        // there to resolve (the card goes to the brain before it rings, which needs the watchtower, which needs the state built just above).
        builder.Services.AddHostedService(services => new StoreRecoveryReport(services.GetRequiredService<StoreRecovery>(), logWriter,
            line => NodeProgram.AppendStartLog(options, $"pilot-node {FileJournal.RunningVersion} {line}")));
        builder.Services.AddSingleton(services =>
        {
            var state = services.GetRequiredService<StoreRecovery>().State;
            // What a choice that starts a paid session costs (#955): read from the spend ledger, off the state's lock, at start and then on each usage read and spend update.
            state.Costs = new ChoiceCosts(services.GetRequiredService<SpendLedger>(), services.GetRequiredService<RoleModels>(), services.GetRequiredService<TimeProvider>());
            state.RefreshChoiceCosts();
            return state;
        });
        builder.Services.AddSingleton<PageViews>();
        builder.Services.AddSingleton<EventHub>();
        // The desktop toasts of Ring cards (#1356) and the pilot: scheme their click opens: Windows only.
        Pilot.Node.Toasts.ToastServices.AddToasts(builder.Services);
    }

    /// <summary>What the node knows of Claude Code: its agents, the hooks and the transcripts.</summary>
    private static void AddSessionBooks(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton<IClaudeAgents, ClaudeCliAgents>();
        builder.Services.AddSingleton(SessionTrackerOptions.FromEnvironment() with { HiddenFolders = [.. Pilot.Node.Sessions.NodeFolders.Hidden(options.DataFolder)] });
        builder.Services.AddSingleton(_ => new ReportBook(ReportBook.FileIn(options.DataFolder)));
        builder.Services.AddSingleton(services => new HookBook { Reports = services.GetRequiredService<ReportBook>() });
        builder.Services.AddSingleton(services => new TranscriptBook(services.GetRequiredService<SessionTrackerOptions>().Profile));
        builder.Services.AddSingleton(services => new ClaudeJobState(Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "jobs")));
    }

    /// <summary>The hooks port when the node bound it (<see cref="HookHttp.Serving"/>, set before any designer starts), else 0: a designer's guard must not post to a port another program holds.</summary>
    internal static int HooksBoundPort(bool serving, NodeOptions options) =>
        options.HooksPort > 0 && serving ? options.HooksPort : 0;

    /// <summary>
    /// The designer's <c>--settings</c> argument: with the hooks port bound, the path of an owner-only file holding the HTTP entry and
    /// the node's one token (<see cref="HookHttp.Token"/>), so the token is never on a command line; else the inline command entry.
    /// </summary>
    internal static string DesignerGuardSettings(HookHttp hooks, NodeOptions options)
    {
        var port = HooksBoundPort(hooks.Serving, options);
        return HookCommands.DesignerSettingsArgument(options.DataFolder, Environment.ProcessPath ?? "pilot-node", options.SocketPath, port, port > 0 ? hooks.Token : null);
    }

    /// <summary>Git, the planes (worktrees) and what removes them, the stop gate and the attachments.</summary>
    private static void AddPlanes(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        builder.Services.AddSingleton<IGit, GitCli>();
        builder.Services.AddSingleton(services => new FlightArchiver(services.GetRequiredService<NodeState>(), services.GetRequiredService<RemovalQueue>()));
        // The designs (PIL1096): the node is the one writer of <data>/designs/.
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignStore(options.DataFolder, services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.Designers(services.GetRequiredService<NodeState>(), services.GetRequiredService<Pilot.Node.Designs.DesignStore>(),
            services.GetRequiredService<IWorkerLauncher>(), services.GetRequiredService<StartGate>(), services.GetRequiredService<RoleModels>(), options.Machine, services.GetRequiredService<TimeProvider>())
        {
            Run = Briefs.Run(Briefs.PilotCli(), null),
            Keep = () => TimeSpan.FromMinutes(services.GetRequiredService<RoleModels>().DesignerKeep),
            GuardSettings = DesignerGuardSettings(services.GetRequiredService<HookHttp>(), options),
            Say = (command, ct) => services.GetRequiredService<SessionMessenger>().SayAsync(command, ct),
            Locks = services.GetRequiredService<Pilot.Node.Designs.DesignLock>(),
        });
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignLock(services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<TimeProvider>(), options.Machine,
            peer => services.GetRequiredService<FleetCopy>().Silence(peer)) { Error = logWriter, Typed = (id, part, cell, text) => services.GetRequiredService<Pilot.Node.Designs.Designers>().Queue(id, part, cell, text) });
        builder.Services.AddHostedService(services => new Pilot.Node.Designs.DesignerSweep(services.GetRequiredService<Pilot.Node.Designs.Designers>()));
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignerGuard(services.GetRequiredService<NodeState>(), services.GetRequiredService<Pilot.Node.Designs.DesignStore>()));
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignChat(services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<TranscriptBook>(), () => services.GetRequiredService<NodeState>().Sessions()));
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignBuilds(services.GetRequiredService<NodeState>(), services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<Planes>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<FlightCommander>(), services.GetRequiredService<IdeaCommander>(), services.GetRequiredService<TimeProvider>()) { Error = logWriter, Mint = services.GetRequiredService<Pilot.Node.Designs.DesignSync>() });
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignRecord(services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<NodeState>(), services.GetRequiredService<IGitHub>()) { Error = logWriter, Git = services.GetRequiredService<IGit>() });
        // One record of repos with issues disabled (#1763), for every reader of a repo's issues: the design mirror, the follow-up sweep (and the repo watch).
        builder.Services.AddSingleton(services => new IssuesOff(services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignSync(services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<TimeProvider>(), options.Machine) { IssuesOff = services.GetRequiredService<IssuesOff>(), Error = logWriter, Lock = services.GetRequiredService<Pilot.Node.Designs.DesignLock>(), Record = services.GetRequiredService<Pilot.Node.Designs.DesignRecord>(), PrefixOf = repo => { var flights = services.GetRequiredService<NodeState>(); return FlightCodes.PrefixFor(repo, flights.Flights(), flights.ArchivedFlightRows()); }, Mirrored = () => services.GetRequiredService<NodeState>().RefreshIdeaDesigns(), OpenIssues = services.GetRequiredService<RepoWatch>().OpenIssuesOf, WatchRead = () => services.GetRequiredService<RepoWatch>().ReadEveryRepo });
        builder.Services.AddHostedService(services => new Pilot.Node.Designs.DesignSyncSweep(services.GetRequiredService<Pilot.Node.Designs.DesignSync>()));
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignCommands(services.GetRequiredService<NodeState>(), services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<Pilot.Node.Designs.Designers>(), services.GetRequiredService<Pilot.Node.Designs.DesignChat>(), services.GetRequiredService<Pilot.Node.Designs.DesignSync>(), services.GetRequiredService<Pilot.Node.Designs.DesignLock>()));
        builder.Services.AddSingleton(services => new RemovalQueue(RemovalQueue.FileIn(options.DataFolder), services.GetRequiredService<TimeProvider>()) { Error = logWriter });
        // First: tried once at the start, before any service touches the paths it holds.
        builder.Services.AddHostedService(services => new RemovalQueueStart(services.GetRequiredService<RemovalQueue>(), services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>()));
        // The idle-time maintenance sweep (PIL1102): its steps are registered as IMaintenanceStep by the legs that add them.
        builder.Services.AddSingleton(services => new IdleMaintenance(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>(), services.GetServices<IMaintenanceStep>())
        {
            IdleFor = () => services.GetRequiredService<RoleModels>().MaintenanceIdle,
            Every = () => services.GetRequiredService<RoleModels>().MaintenanceEvery,
            EverySet = () => services.GetRequiredService<RoleModels>().MaintenanceEverySet,
            DrivePath = () => services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.GitHub is not null).Select(r => r.Path).FirstOrDefault(),
        });
        builder.Services.AddSingleton<IMaintenanceStep>(services => new PackageCachePrune(services.GetRequiredService<NodeState>(),
            () => [.. services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.GitHub is not null).Select(r => r.Path)], services.GetRequiredService<TimeProvider>())
        {
            AgeDays = () => services.GetRequiredService<RoleModels>().PackageAgeDays,
            Priority = services.GetRequiredService<NodeOptions>().JobPriority,
            PinSource = PackageCachePrune.PinsFromGit(MaintenanceProcess.At(services.GetRequiredService<NodeOptions>().JobPriority)),
        });
        builder.Services.AddSingleton<IMaintenanceStep>(services => new MaintenanceGit(MaintenanceGit.Kind.Git, services.GetRequiredService<NodeState>(),
            () => [.. services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.GitHub is not null).Select(r => r.Path)])
        {
            Priority = services.GetRequiredService<NodeOptions>().JobPriority,
            PruneDays = () => services.GetRequiredService<RoleModels>().GitPruneDays,
            PruneHours = () => services.GetRequiredService<RoleModels>().MaintenancePruneHours,
            Time = services.GetRequiredService<TimeProvider>(),
        });
        builder.Services.AddSingleton<IMaintenanceStep>(services => new MaintenanceGit(MaintenanceGit.Kind.Lfs, services.GetRequiredService<NodeState>(),
            () => [.. services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.GitHub is not null).Select(r => r.Path)])
        {
            Priority = services.GetRequiredService<NodeOptions>().JobPriority,
        });
        builder.Services.AddSingleton<IMaintenanceStep>(services => new MaintenanceJobs(services.GetRequiredService<NodeState>(),
            Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "projects"), services.GetRequiredService<TimeProvider>())
        {
            ScratchDays = () => services.GetRequiredService<RoleModels>().ScratchDays,
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<IdleMaintenance>());
        builder.Services.AddHostedService(services => new DiskSweep(
            Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "jobs"), Path.GetTempPath(),
            services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
        {
            ScratchDays = () => services.GetRequiredService<RoleModels>().ScratchDays,
            JobLogsFolder = Path.Combine(options.DataFolder, "jobs"),
            McpSessionsFolder = Path.Combine(options.DataFolder, SessionMcpConfig.SessionsFolder), PruneMcpStreams = names => services.GetRequiredService<McpHttp>().PruneStreams(names),
            LastMaintenance = () => services.GetRequiredService<IdleMaintenance>().Last,
            DiskAlertGb = () => services.GetRequiredService<RoleModels>().DiskAlertGb,
            Planes = services.GetRequiredService<Planes>(),
            GitHub = services.GetService<IGitHub>(),
            Queue = services.GetRequiredService<RemovalQueue>(),
            Repos = () => [.. services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.GitHub is not null).Select(r => r.Path)],
            Ledger = services.GetRequiredService<SessionLedger>(),
            Profile = services.GetRequiredService<SessionTrackerOptions>().Profile,
        });
        // The Claude Code jobs pilot started and has as ended or replaced are stopped and removed once the tracker has listed, then hourly (#891).
        builder.Services.AddSingleton<IClaudeJobs>(services => new ClaudeCliJobs(Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "jobs")));
        // The same removal, at once, when the node ends a session it started (a worker's stop, a session end).
        builder.Services.AddSingleton(services => new ClaudeJobRemoval(services.GetRequiredService<IClaudeJobs>(), logWriter));
        builder.Services.AddHostedService(services => new ClaudeJobSweep(
            services.GetRequiredService<NodeState>(), services.GetRequiredService<SessionLedger>(), services.GetRequiredService<IClaudeJobs>(),
            services.GetRequiredService<IClaudeAgents>(), options.Machine, services.GetRequiredService<TimeProvider>())
        {
            Ready = () => services.GetRequiredService<SessionTracker>().FirstPoll,
            CurrentWatchtower = () => services.GetRequiredService<Watchtower>().Current(),
            Error = logWriter,
        });
        builder.Services.AddSingleton(services => new Planes(services.GetRequiredService<IGit>(), services.GetRequiredService<RemovalQueue>()) { Error = logWriter });
        builder.Services.AddSingleton(services => new BackgroundTaskBook(services.GetRequiredService<SessionTrackerOptions>().Profile, services.GetRequiredService<TimeProvider>()));
        AddStopGate(builder);
        builder.Services.AddSingleton<PermissionGate>();
        builder.Services.AddSingleton(new Attachments(options.DataFolder));
    }

    /// <summary>What a flight connected to a releasing flight waits for: nuget.org, the releases and the watches on them.</summary>
    private static void AddPackages(WebApplicationBuilder builder, LogWriter logWriter)
    {
        // nuget.org's public flat container: what a flight connected to a releasing flight waits for.
        builder.Services.AddSingleton<INuGetFeed>(_ => new NuGetOrgFeed(new HttpClient(new CountingHandler(NodeTraffic.Shared) { InnerHandler = new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate } }) { Timeout = TimeSpan.FromSeconds(30) }));
        builder.Services.AddSingleton<PackageReleases>();
        builder.Services.AddSingleton(services =>
        {
            var watch = ActivatorUtilities.CreateInstance<PackageWatch>(services);
            watch.Error = logWriter;
            return watch;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<PackageWatch>());
        // A flight connected to a flight another node flies is held until that node says it landed.
        builder.Services.AddHostedService(services =>
        {
            var commander = services.GetRequiredService<FlightCommander>();
            commander.Error = logWriter;
            return new PeerConnectionWatch(commander, services.GetRequiredService<TimeProvider>()) { Error = logWriter };
        });
    }

    /// <summary>The flight commander, with what it reaches: the trackers, the fleet, the ledger.</summary>
    private static void AddFlights(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton(services =>
        {
            var flights = WithWakes(ActivatorUtilities.CreateInstance<FlightCommander>(services), services);
            flights.Models = services.GetRequiredService<RoleModels>();
            flights.Machine = options.Machine;
            flights.RebootFolder = RebootPrep.FolderIn(options.DataFolder);
            flights.Attachments = services.GetRequiredService<Attachments>();
            flights.Withdrawn = (repo, code, issue) => services.GetRequiredService<FailureLedger>().End(repo, code, issue, services.GetRequiredService<TimeProvider>().GetUtcNow());
            flights.CutOffNotes = new CreateNotes(CreateNotes.FileIn(options.DataFolder)) { Error = services.GetRequiredService<LogWriter>() };
            flights.Repos = services.GetRequiredService<RepoCatalog>();
            flights.DesignRecord = services.GetRequiredService<Pilot.Node.Designs.DesignRecord>();
            flights.Ledger = services.GetRequiredService<SessionLedger>();
            // A landing tells each live session of the flight to finish and report, then cancels the jobs of the flight and its sessions.
            flights.Say = async (id, text, ct) => (await services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = [text], Who = LegWatch.Who }, ct)).Ok;
            flights.CancelJobs = (flight, owners, who) => services.GetRequiredService<JobRunner>().CancelFor(flight, owners, who);
            flights.EndStrays = flight => services.GetService<StraySweep>()?.EndOfLanded(flight) ?? [];
            flights.CancelHeldJobs = (flight, who) => services.GetRequiredService<JobRunner>().CancelRunningFor(flight, who);
            flights.PumpJobs = () => services.GetRequiredService<JobRunner>().Pump();
            var models = services.GetRequiredService<RoleModels>();
            var trackers = new List<ITracker> { new ShortcutTracker(new HttpClient(new CountingHandler(NodeTraffic.Shared) { InnerHandler = new HttpClientHandler() }) { Timeout = TimeSpan.FromSeconds(30) }, () => ShortcutTracker.TokenFrom(models.ShortcutToken)) };
            if (services.GetService<IGitHub>() is { } gitHub)
            {
                trackers.Add(new GitHubTracker(gitHub));
            }
            flights.Trackers = new Trackers(trackers);
            // The nodes this user's own grants reach (pilot connect), each kept in the presence ledger so one that stays silent is skipped (PIL1312).
            flights.Fleet = services.GetRequiredService<PresenceFleet>();
            flights.OverSshAlone = options.LanLoopbackOnly;
            // The last copy of each peer's flights and legs, so a flight of a node that went down can still be read (#894).
            flights.Copy = services.GetRequiredService<FleetCopy>();
            return flights;
        });
        // What a create cut off by a restart left is cleared at the start, off the start's way (#2126).
        builder.Services.AddHostedService(services =>
        {
            var commander = services.GetRequiredService<FlightCommander>();
            commander.Error = services.GetRequiredService<LogWriter>();
            return new CutOffCreateStart(commander, services.GetRequiredService<IHostApplicationLifetime>());
        });
        builder.Services.AddSingleton(services => new PeerPresence(services.GetRequiredService<TimeProvider>(),
            () => TimeSpan.FromHours(services.GetRequiredService<RoleModels>().Stale.UnreachableHours),
            PeerAway.Cards(services.GetRequiredService<NodeState>), line => services.GetRequiredService<RollingLog>().Write(line),
            new PeerPresenceFile(PeerPresenceFile.FileIn(options.DataFolder)) { Error = services.GetRequiredService<LogWriter>() }));
        builder.Services.AddSingleton(services => new PresenceFleet(new HeldTokenFleet(HeldGrantFile.In(options.DataFolder),
                // What is announced now, when this node runs LAN discovery: one that has moved is looked for there.
                services.GetService<LAN.Lib.LanDiscovery>() is { } lan ? () => lan.PeersOf(NodeWire.LanService) : null,
                ssh: SshNodeFile.In(options.DataFolder), ofFleet: key => services.GetRequiredService<NodeLan>().IsOfFleet(key)),
            services.GetRequiredService<PeerPresence>()));
        // The SSH forwards to the nodes of ssh-nodes.json (PIL672): none in a local-only node, and a test node only when its test gives a launcher.
        if (!options.LocalOnly)
        {
            var held = new HeldGrantFile(HeldGrantFile.In(options.DataFolder));
            builder.Services.AddSingleton(services => new SshTunnels(SshNodeFile.In(options.DataFolder),
                services.GetService<ITunnelLauncher>() ?? new SshLauncher(), services.GetService<TunnelProbe>() ?? ((node, cancellationToken) => SshTunnels.AskNodeAsync(node, held, cancellationToken)),
                services.GetRequiredService<TimeProvider>(), Path.Combine(options.DataFolder, "ssh-tunnels.pids.json"), services.GetService<IWakeSignal>() ?? new NetworkWake(),
                line => services.GetRequiredService<RollingLog>().Write(line))
            {
                Changed = () => services.GetService<NodeRowPublisher>()?.Tick(),
                // A test node registers NoSshTunnels unless its test gives a launcher: it never starts ssh.
                Enabled = services.GetService<NoSshTunnels>() is null,
            });
            builder.Services.AddHostedService(services => services.GetRequiredService<SshTunnels>());
        }
        builder.Services.AddHostedService(services => new PeerProbe(services.GetRequiredService<PresenceFleet>(), services.GetRequiredService<TimeProvider>(), new NetworkWake(), line => services.GetRequiredService<RollingLog>().Write(line)));
        builder.Services.AddSingleton(services => new FleetCopy(FleetCopy.FileIn(options.DataFolder), services.GetRequiredService<TimeProvider>()) { Error = services.GetRequiredService<LogWriter>() });
        builder.Services.AddHostedService(services => new FleetCopyWatch(services.GetRequiredService<FlightCommander>(), services.GetRequiredService<TimeProvider>()) { Error = services.GetRequiredService<LogWriter>() });
    }

    /// <summary>Starting workers: the trust, the ledgers, the launcher, GitHub, the models and the start gate.</summary>
    private static void AddWorkers(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        builder.Services.AddSingleton(services => new ClaudeTrust(ClaudeAccount.FileFor(services.GetRequiredService<SessionTrackerOptions>().Profile.Root)));
        builder.Services.AddSingleton(_ => new StartOptionsBook(StartOptionsBook.FileIn(options.DataFolder)) { Error = logWriter });
        builder.Services.AddSingleton(services => new SessionLedger(SessionLedger.FileIn(options.DataFolder), services.GetRequiredService<TimeProvider>())
        {
            Error = logWriter,
            Account = () => services.GetRequiredService<NodeState>().Usage()?.Account?.Email,
        });
        builder.Services.AddSingleton(sp => new SpendLedger(SpendLedger.FileIn(options.DataFolder), sp.GetRequiredService<TimeProvider>()) { Error = logWriter });
        builder.Services.AddSingleton(services => new ClaudeWorkerLauncher(services.GetRequiredService<ClaudeTrust>(), services.GetRequiredService<StartOptionsBook>(),
            services.GetRequiredService<SessionLedger>(), options, services.GetRequiredService<SendTimings>(), ClaudeWorkerLauncher.BriefFolderIn(options.DataFolder),
            services.GetRequiredService<ClaudeJobRemoval>(), services.GetRequiredService<McpHttp>(), () => services.GetRequiredService<RoleModels>().McpTransport));
        builder.Services.AddSingleton(services => new LoggingWorkerLauncher(services.GetRequiredService<ClaudeWorkerLauncher>(), logWriter,
            services.GetRequiredService<ClaudeJobState>(), services.GetRequiredService<TimeProvider>()) { Reboot = services.GetRequiredService<RebootHold>() });
        builder.Services.AddSingleton<IWorkerLauncher>(services => services.GetRequiredService<LoggingWorkerLauncher>());
        builder.Services.AddHostedService(services => new StartWatch(services.GetRequiredService<IWorkerLauncher>()));
        builder.Services.AddSingleton<IGitHub, GhCli>();
        // The CI capacity (PIL987): the count read from GitHub when asked, the reservations this node keeps for the fleet, and who the keeper is.
        builder.Services.AddSingleton(services => new CiCountReader(services.GetRequiredService<IGitHub>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new CiReservations(services.GetRequiredService<CiCountReader>(), services.GetRequiredService<TimeProvider>(), () => services.GetRequiredService<RoleModels>().FlightCiJobs));
        builder.Services.AddSingleton(services => new CiKeeper(options.Machine, services.GetRequiredService<CiReservations>(), () => services.GetRequiredService<FlightCommander>().Fleet));
        AddCiChecks(builder);
        builder.Services.AddSingleton(_ => new RoleModels(options.Saved));
        builder.Services.AddSingleton(services => 
        {
            var gate = new StartGate(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
            {
                Outage = services.GetRequiredService<TurnOutage>(), Reboot = services.GetRequiredService<RebootHold>(),
                StatusLimit = services.GetRequiredService<RoleModels>().StartLimit, Pace = () => services.GetRequiredService<RoleModels>().FiveHourPace,
                Machine = options.Machine, StartedAt = services.GetRequiredService<TimeProvider>().GetUtcNow(), PeerAccounts = () => services.GetRequiredService<AdmissionGate>().Fleet.Cached.Peers.Select(p => (p.Name, p.Load.Usage?.Account?.Email)), // StartedAt: the TimeProvider's now as the gate is built, which is as the node starts its sweeps
            };
            services.GetRequiredService<NodeState>().HoldSource = gate.CurrentHold;
            return gate;
        });
    }

    /// <summary>The admission gate, counting this node's sessions and the fleet's.</summary>
    private static void AddAdmission(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton(services =>
        {
            var slots = new AdmissionGate(services.GetRequiredService<NodeState>(), services.GetRequiredService<RoleModels>, options.Machine, services.GetRequiredService<TimeProvider>());
            // The machines of this one's fleet count in admission; a setting the keeper of the count is sent is applied as this machine's own.
            slots.Fleet.Fleet = services.GetRequiredService<FlightCommander>().Fleet;
            slots.SettingApplier = args => services.GetRequiredService<NodeSettingsCommands>().Set(new CommandRequest
            {
                Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = args, Who = "fleet", Grant = "fleet",
            }).Error;
            return slots;
        });
    }

    /// <summary>
    /// The failures looked into: a failure in a test the PR does not touch is filed as an investigation. Its ledger is kept in the
    /// node's data folder, so a restart keeps which failure already has its investigation.
    /// </summary>
    private static void AddFailureInvestigations(WebApplicationBuilder builder, LogWriter logWriter, NodeOptions options)
    {
        builder.Services.AddSingleton(_ => new FailureLedger(FailureLedger.FileIn(options.DataFolder)) { Error = logWriter });
        builder.Services.AddSingleton(services => new FailureInvestigations(services.GetRequiredService<NodeState>(), services.GetRequiredService<IGitHub>(),
            services.GetRequiredService<FailureLedger>(), services.GetRequiredService<TimeProvider>())
        {
            Error = logWriter,
            Planes = services.GetRequiredService<Planes>(),
            CreateFlight = (command, token) => services.GetRequiredService<FlightCommander>().RunAsync(command, token),
        });
        // What a failure under investigation does to its PR: retried once, then the tower on alert and the flights held. Its alerts are kept
        // in the data folder too, so a restart keeps the holds.
        builder.Services.AddSingleton(services => new FailureAlerts(services.GetRequiredService<NodeState>(), services.GetRequiredService<IGitHub>(),
            services.GetRequiredService<FailureInvestigations>(), services.GetRequiredService<TimeProvider>(), FailureAlerts.FileIn(options.DataFolder))
        {
            Error = logWriter,
            // For an alert written before it kept its checkout: the node's own repos say where the name is, none when two share it.
            RepoPathOf = name => services.GetRequiredService<RepoCatalog>().Repos().Where(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray() is [var one] ? one.Path : null,
        });
    }

    /// <summary>The leg commander.</summary>
    private static void AddLegs(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(services =>
        {
            var legs = ActivatorUtilities.CreateInstance<LegCommander>(services);
            legs.Models = services.GetRequiredService<RoleModels>();
            // A stored go-around another machine asked for is sent only while that machine may still command this node (#1993).
            legs.MayCommand = async (machine, ct) => LanPeerKey.TryParse(machine, out var peer) && await services.GetRequiredService<NodeLan>().NameOfPairedAsync(peer, ct) is not null;
            legs.Gate = services.GetRequiredService<StartGate>();
            legs.DesignRecord = services.GetRequiredService<Pilot.Node.Designs.DesignRecord>();
            legs.DesignFiles = services.GetRequiredService<Pilot.Node.Designs.DesignStore>();
            legs.DropJobs = (owners, why) => services.GetRequiredService<JobRunner>().DropQueuedOf(owners, why);
            legs.CiChecks = services.GetRequiredService<CiChecks>();
            legs.CiShare = services.GetRequiredService<CiShare>();
            legs.Slots = services.GetRequiredService<AdmissionGate>();
            legs.Attachments = services.GetRequiredService<Attachments>();
            legs.Releases = services.GetRequiredService<PackageReleases>();
            legs.Feed = services.GetRequiredService<INuGetFeed>();
            services.GetRequiredService<JobRunner>().Feed = services.GetRequiredService<INuGetFeed>();
            legs.Ledger = services.GetRequiredService<SpendLedger>();
            legs.SiblingSync = services.GetRequiredService<RepoSync>();
            // Read as it is when a finish's check ends: a finish that outlasts the command route's deadline was answered queued.
            legs.ReplyDeadline = () => services.GetRequiredService<NodeCommands>().ReplyDeadline;
            legs.Error = services.GetRequiredService<LogWriter>();
            legs.Investigations = services.GetRequiredService<FailureInvestigations>();
            // The alerts run a held leg check through the commander, which refuses the go-around of a held flight: set here, as it needs both.
            legs.Alerts = services.GetRequiredService<FailureAlerts>();
            legs.Alerts.Legs = legs;
            // A PR's conflict with its base is put to the flight's flying worker as a line from the node, as a landing tells its sessions.
            legs.Say = async (id, text, ct) =>
                (await services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = [text], Who = LegWatch.Who }, ct)).Ok;
            // A flight another node hands over goes on by the normal advance, as the sweep takes every flying flight's.
            services.GetRequiredService<FlightCommander>().Advance = legs.AdvanceFlightAsync;
            // A flight made here is planned at once: the create starts its planner, so no further plan-flight is needed.
            services.GetRequiredService<FlightCommander>().Plan = (code, who, token) =>
                legs.RunAsync(new CommandRequest { Verb = Verbs.PlanFlight, Target = Verbs.FlightTarget(code), Who = who }, token).ToEndAsync(token);
            services.GetRequiredService<FlightCommander>().HoldForUnblocker = legs.HoldForUnblockerAsync;
            services.GetRequiredService<Investigator>().HoldForUnblocker = legs.HoldForUnblockerAsync;
            return legs;
        });
    }

    /// <summary>The reviews of any PR.</summary>
    private static void AddPrReviews(WebApplicationBuilder builder, LogWriter logWriter)
    {
        builder.Services.AddSingleton(services =>
        {
            var reviews = WithFixerResume(ActivatorUtilities.CreateInstance<PrReviews>(services), services);
            reviews.Models = services.GetRequiredService<RoleModels>();
            reviews.Slots = services.GetRequiredService<AdmissionGate>();
            reviews.Error = logWriter;
            reviews.Investigations = services.GetRequiredService<FailureInvestigations>();
            reviews.Alerts = services.GetRequiredService<FailureAlerts>();
            reviews.DropJobs = (owners, why) => services.GetRequiredService<JobRunner>().DropQueuedOf(owners, why);
            reviews.TakeFlightVerdict = services.GetRequiredService<LegCommander>().TakePrVerdictAsync;
            reviews.SendFlightRound = services.GetRequiredService<LegCommander>().AnsweredDesignAsync;
            // Cards about something that failed are held while it is tried again (#2220).
            var state = services.GetRequiredService<NodeState>();
            state.Retries = new CardRetries(state, reviews) { Legs = () => services.GetRequiredService<LegCommander>() };
            return reviews;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<PrReviews>());
    }

    /// <summary>The live sessions' processes, each with its session's name: how the node tells one that speaks to it.</summary>
    private static Func<IEnumerable<ListedSession>> LiveSessions(IServiceProvider services) => () =>
    {
        var processes = services.GetRequiredService<SessionTracker>().ListedPids();
        // The listing leaves the watchtower's stream session out, so its process comes from the watchtower, which started it.
        if (services.GetRequiredService<Watchtower>().NewestStreamProcess() is { } tower)
        {
            processes.Add((tower.RowId, tower.ProcessId, tower.ProcessStartedAt));
        }
        return processes.Join(services.GetRequiredService<NodeState>().Sessions(), p => p.Id, s => s.Id, (p, s) => new ListedSession(p.Pid, s.Name, p.ListedAt, s.SessionId));
    };

    /// <summary>The commands the node takes, the assistant's commands it runs, and the LAN: the grants and, when announced, its discovery.</summary>
    private static void AddCommands(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton<Autopilot>();
        builder.Services.AddSingleton<NodeCommands>();
        builder.Services.AddSingleton(services => new CallerChain(OsProcessTable.Instance, services.GetRequiredService<ILogger<CallerChain>>())
        {
            Sessions = LiveSessions(services), Looks = services.GetRequiredService<SessionLooks>(),
            Jobs = () => services.GetRequiredService<NodeState>().LocalJobs(), Heard = services.GetRequiredService<ShellLines>(),
            IsSessions = name => Standing.IsASessions(name, services.GetRequiredService<NodeState>(), services.GetRequiredService<Watchtower>().Name),
        });
        builder.Services.AddSingleton<NodeLan>().AddSingleton<SealedLan>().AddHostedService<GrantsAtStart>();
        builder.Services.AddSingleton<IWorkOfMachines>(services => new WorkOfMachines(services.GetRequiredService<JobRunner>, services.GetRequiredService<StandingJobs>));
        builder.Services.AddHostedService(services => new FleetTalk(services.GetRequiredService<NodeLan>(), services.GetRequiredService<PresenceFleet>(), services.GetRequiredService<TimeProvider>(),
            services.GetService<IWakeSignal>() ?? new NetworkWake(), services.GetRequiredService<ILogger<FleetTalk>>()));
        builder.Services.AddSingleton(new LanPlaces());
        builder.Services.Configure<SocketTransportOptions>(sockets => sockets.MaxReadBufferSize = LanPlaces.ReadAhead);
        if (options.Lan && options.LanAnnounce && !options.LanLoopbackOnly)
        {
            NetworkBinds.Check("the node's LAN discovery (UDP, every interface) with LanAnnounce on");
            builder.Services.AddLanDiscovery(lan =>
            {
                lan.ServiceName = NodeWire.LanService;
                lan.ServicePort = options.LanPort;
                lan.NodeName = $"{options.Machine} {Environment.MachineName}";
                lan.StableNodeIdPath = Path.Combine(options.DataFolder, "lan-node-id");
                lan.Properties["machine"] = options.Machine;
                lan.Properties["wire"] = NodeWire.Version.ToString(CultureInfo.InvariantCulture);
                // Whether this machine has an interactive desktop for GUI jobs (the lane's own setting is live and not announced).
                lan.Properties["gui"] = DesktopCapability.Why() is null ? "yes" : "no";
            });
        }
    }

    /// <summary>The watch on every leg's worker.</summary>
    private static void AddLegWatch(WebApplicationBuilder builder, LogWriter logWriter)
    {
        builder.Services.AddSingleton(services =>
        {
            var legs = services.GetRequiredService<LegCommander>();
            var commands = services.GetRequiredService<NodeCommands>();
            return new LegWatch(services.GetRequiredService<NodeState>(), commands.RunAsync, services.GetRequiredService<TimeProvider>())
            {
                Pilot = Briefs.Run(legs.Cli, legs.Socket),
                Models = services.GetRequiredService<RoleModels>(),
                Background = services.GetRequiredService<BackgroundTaskBook>(),
                Ledger = services.GetRequiredService<SessionLedger>(), Reports = services.GetRequiredService<ReportBook>(),
                Gate = services.GetRequiredService<StartGate>(),
                Outage = services.GetRequiredService<TurnOutage>(),
                Error = logWriter,
                Ready = services.GetRequiredService<JobRunner>().Recovered,
                StartedPlanner = legs.StartedPlanner, PlannerStarting = legs.PlannerStarting, LegsStarting = legs.LegsStarting, PlannerGateHeld = legs.PlannerGateHeld, CallingAnything = legs.IsCallingAnything,
                RestartPlanner = legs.RestartPlannerAsync,
                ReadFixPr = legs.ReadFixPrAsync, FixPrMerged = legs.FixPrMergedAsync,
                RaiseNothingToPlanAgain = legs.RaiseNothingToPlanAgainAsync,
                StopPlanner = legs.StopPlannerAsync,
                RestartWorker = legs.RestartWorkerAsync,
                RestartValidator = legs.RestartValidatorAsync,
                PlaneHead = legs.PlaneHeadOfAsync,
                PlaneCommits = legs.PlaneCommitsAsync,
                StartTicker = legs.StartTickerAsync, WakeWaits = legs.WakeWaits,
                StopSession = legs.StopSessionAsync,
                AskCards = services.GetRequiredService<SessionAskCards>(),
                ChangedFiles = async (flight, ct) =>
                {
                    var diff = await services.GetRequiredService<IGit>().RunAsync(["diff", "--name-only", $"{flight.Base}...HEAD"], flight.Worktree, ct);
                    return diff.Ok ? diff.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : null;
                },
                TellEndedJobs = (owners, ct) => services.GetRequiredService<JobRunner>().TellUntoldOf(owners, ct),
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<LegWatch>());
    }

    /// <summary>The watchtower, its chat and the compactor.</summary>
    private static void AddWatchtower(WebApplicationBuilder builder, LogWriter logWriter)
    {
        builder.Services.AddSingleton(services =>
        {
            var legs = services.GetRequiredService<LegCommander>();
            var commands = services.GetRequiredService<NodeCommands>();
            return new Watchtower(services.GetRequiredService<NodeState>(), services.GetRequiredService<IWorkerLauncher>(), commands.RunAsync,
                services.GetRequiredService<NodeOptions>(), services.GetRequiredService<TimeProvider>())
            {
                Pilot = Briefs.Run(legs.Cli, legs.Socket), AllowedTools = ClaudePermissions.SessionRules(legs.Cli ?? "pilot", legs.Socket),
                Ready = () => services.GetRequiredService<SessionTracker>().FirstPoll,
                Models = services.GetRequiredService<RoleModels>(),
                Gate = services.GetRequiredService<StartGate>(),
                UiConnected = () => services.GetRequiredService<PageViews>().Any,
                Error = logWriter,
                JobRecord = services.GetRequiredService<ClaudeJobState>().Read,
                Transcripts = services.GetRequiredService<TranscriptBook>(),
                Profile = services.GetRequiredService<SessionTracker>().Profile,
                // The watchtower is one long-lived claude -p stream-json process the node owns (PIL855).
                Streams = new ClaudeStreamProcessLauncher(),
                Ledger = services.GetRequiredService<SessionLedger>(), Wakes = services.GetRequiredService<AutopilotWakes>(),
                Schedules = services.GetRequiredService<StandingJobs>(),
                Account = () => ClaudeAccount.Read(ClaudeAccount.FileFor(services.GetRequiredService<SessionTracker>().Profile.Root)),
                WillStartItself = services.GetRequiredService<LegCommander>().WillStartItself,
                Prepare = start => services.GetRequiredService<ClaudeWorkerLauncher>().WithMcp(start),
                Remotely = services.GetRequiredService<RemoteAccess>().Approvals,
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<Watchtower>());
        // The node's thinking (summaries, the verdict before a ring, the plain wording of a card) is asked of the watchtower's own stream (PIL855).
        builder.Services.AddSingleton<IBrain>(services => new BrainClient(() => services.GetRequiredService<Watchtower>().CurrentStream(), services.GetRequiredService<TimeProvider>())
        {
            Outage = services.GetRequiredService<TurnOutage>(), Model = () => services.GetRequiredService<RoleModels>().Model(RoleModels.Watchtower),
            Log = line => logWriter.WriteLine(line),
        });
        builder.Services.AddSingleton<SendLog>();
        builder.Services.AddSingleton(services => new SendTimings(services.GetRequiredService<TimeProvider>(), logWriter));
        builder.Services.AddSingleton(services => new CommandTimings(services.GetRequiredService<TimeProvider>(), logWriter));
        builder.Services.AddSingleton(services => new WatchtowerChat(services.GetRequiredService<Watchtower>(), services.GetRequiredService<TranscriptBook>(), services.GetRequiredService<SendLog>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services => new Compactor(services.GetRequiredService<NodeState>(), services.GetRequiredService<Watchtower>(),
            services.GetRequiredService<NodeCommands>().RunAsync, services.GetRequiredService<TimeProvider>())
        {
            Models = services.GetRequiredService<RoleModels>(),
            Gate = services.GetRequiredService<StartGate>(),
            Ledger = services.GetRequiredService<SessionLedger>(),
            Error = logWriter,
            PersonMessages = row => services.GetRequiredService<TranscriptBook>().PersonMessages(row.SessionId),
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<Compactor>());
    }

    /// <summary>The usage the account reports.</summary>
    private static void AddUsage(WebApplicationBuilder builder)
    {
        // From the profile the tracker reads, so a test node, on a profile of its own, never reads the machine's.
        builder.Services.AddSingleton(services => new UsageReader(
            services.GetRequiredService<NodeState>(),
            Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "rate-limits.json"),
            services.GetRequiredService<TimeProvider>())
        {
            AccountFile = ClaudeAccount.FileFor(services.GetRequiredService<SessionTrackerOptions>().Profile.Root),
            Outage = services.GetRequiredService<TurnOutage>(),
            Api = new UsageApi(
                new HttpClient { Timeout = TimeSpan.FromSeconds(20) },
                Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, ".credentials.json"),
                services.GetRequiredService<TimeProvider>(),
                services.GetRequiredService<ILoggerFactory>().CreateLogger<UsageApi>()),
        });
        builder.Services.AddSingleton(services => new TurnOutage(services.GetRequiredService<NodeState>()) { Holds = services.GetRequiredService<RoleModels>().HoldsOnFamily });
        builder.Services.AddHostedService(services => services.GetRequiredService<UsageReader>());
    }

    /// <summary>The jobs the node runs for a plane.</summary>
    private static void AddJobs(WebApplicationBuilder builder)
    {
        // A bench on a spot VM (#823): az, ssh and scp for the VM, and Azure's public price list for what it costs. Used only when the cloud
        // settings are saved and the bench is not --local.
        builder.Services.AddSingleton<ICloudProcess, SystemCloudProcess>();
        builder.Services.AddSingleton<IRetailPrices>(_ => new AzureRetailPrices(new HttpClient(new CountingHandler(NodeTraffic.Shared) { InnerHandler = new HttpClientHandler() })));
        builder.Services.AddSingleton<ICloudBench>(services => new AzureBench(services.GetRequiredService<ICloudProcess>(), services.GetRequiredService<IRetailPrices>(), services.GetRequiredService<TimeProvider>()));
        builder.Services.AddSingleton(services =>
        {
            var commands = services.GetRequiredService<NodeCommands>();
            var nodeOptions = services.GetRequiredService<NodeOptions>();
            return new JobRunner(services.GetRequiredService<NodeState>(), nodeOptions, services.GetRequiredService<TimeProvider>())
            {
                Reboot = services.GetRequiredService<RebootHold>(),
                // The real shell launcher unless a test registered another (an in-memory one, #933).
                Launcher = services.GetService<IJobLauncher>() ?? RealJobLauncher.Instance,
                Say = commands.RunAsync, MarkRetried = command => services.GetRequiredService<SessionMessenger>().RetriedBySender(command),
                LastCommandAt = commands.LastCommandAt,
                Log = services.GetRequiredService<LogWriter>(),
                Ledger = services.GetRequiredService<SessionLedger>(),
                Fleet = () => services.GetRequiredService<FlightCommander>().Fleet,
                MaxRunning = Math.Max(1, nodeOptions.Jobs.Count), AutoJobs = nodeOptions.Jobs.IsAuto,
                JobsPerRepo = nodeOptions.Saved?.JobsPerRepo?.Count ?? NodeSettings.JobsPerRepoDefault, AutoJobsPerRepo = nodeOptions.Saved?.JobsPerRepo?.IsAuto == true,
                GuiSlots = nodeOptions.Saved?.GuiSlots ?? NodeSettings.GuiSlotsDefault,
                DesktopProbe = services.GetService<IDesktopProbe>() is { } probe ? probe.Why : DesktopCapability.Why,
                MinFreeMemory = (long)(Math.Max(0, nodeOptions.JobMemoryGigabytes) * (1L << 30)), HeavyMemoryFloor = (long)((nodeOptions.Saved?.HeavyMemoryGigabytes ?? NodeSettings.HeavyMemoryDefault) * (1L << 30)),
                Priority = nodeOptions.JobPriority,
                PlaneOutput = nodeOptions.Saved?.JobPlaneOutput ?? NodeSettings.JobPlaneOutputDefault,
                CloudBench = services.GetRequiredService<ICloudBench>(),
                Git = services.GetRequiredService<IGit>(),
                BuildCache = nodeOptions.Saved?.JobBuildCache ?? NodeSettings.JobBuildCacheDefault,
                EndedForGood = id => services.GetRequiredService<SessionTracker>().IsEndedForGood(id),
                Outage = services.GetRequiredService<TurnOutage>(),
                Sleep = services.GetRequiredService<SleepClock>(),
                EndedAfterTurn = id => services.GetRequiredService<SessionTracker>().EndedAfterFinishedTurn(id),
                // A job's end is told to its owner only once the tracker has listed the sessions (pilot #810), as the watchtower waits.
                Ready = () => services.GetRequiredService<SessionTracker>().FirstPoll,
                Lifetime = services.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<JobRunner>());
        builder.Services.AddSleepClock();
        builder.Services.AddSingleton(services => new BenchRun(
            services.GetRequiredService<NodeState>(), services.GetRequiredService<NodeOptions>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<Planes>(),
            services.GetRequiredService<IGit>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<JobRunner>()));
        builder.Services.AddSingleton(services => new PlaneVerbs(services.GetRequiredService<NodeState>(), services.GetRequiredService<JobRunner>()));
        builder.Services.AddSingleton(services => new PlaneGit(services.GetRequiredService<NodeState>(), services.GetRequiredService<IGit>()));
    }

    /// <summary>The sweep that advances every flying flight.</summary>
    private static void AddFlightAdvance(WebApplicationBuilder builder, LogWriter logWriter)
    {
        builder.Services.AddSingleton(services =>
        {
            var advance = ActivatorUtilities.CreateInstance<FlightAdvance>(services);
            advance.Error = logWriter;
            return advance;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<FlightAdvance>());
    }

    /// <summary>The summaries and the digest.</summary>
    private static void AddSummaries(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        // Every summary is the one-off no-tools call of the summary model, never an ask of the watchtower, whose context it filled (#1412).
        builder.Services.AddSingleton<ISummaryModel>(services => new ClaudeSummaryModel(Pilot.Node.Sessions.NodeFolders.Summary(options.DataFolder), services.GetRequiredService<RoleModels>()));
        builder.Services.AddSingleton(services => new Summaries(services.GetRequiredService<NodeState>(), services.GetRequiredService<ISummaryModel>(), services.GetRequiredService<TimeProvider>())
        {
            Machine = options.Machine,
            Bounds = () => services.GetRequiredService<RoleModels>().Stale,
            // What a card the call proposes as resolved is checked against.
            GitHub = services.GetRequiredService<IGitHub>(),
            // The nodes this user's grants reach, the same a create-flight in maintenance may route to.
            Fleet = services.GetRequiredService<FlightCommander>().Fleet,
            Ledger = services.GetRequiredService<SpendLedger>(),
        });
        // The fleet summary follows changes with the one-off call while a client is attached, and none during a usage hold (#1412).
        builder.Services.AddSingleton(services => new SummaryFollower(services.GetRequiredService<NodeState>(), services.GetRequiredService<Summaries>(), services.GetRequiredService<TimeProvider>())
        {
            Bounds = () => services.GetRequiredService<RoleModels>().Stale,
            Held = () => services.GetRequiredService<TurnOutage>().IsOpen,
            Error = logWriter,
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<SummaryFollower>());
        // A flight's doing line (pilot #1854): Haiku writes it from what the node holds, and the follower keeps it current within doing-lines-per-hour.
        builder.Services.AddSingleton<IDoingModel>(_ => new ClaudeDoingModel(Pilot.Node.Sessions.NodeFolders.Doing(options.DataFolder)));
        builder.Services.AddSingleton(services => new DoingLines(services.GetRequiredService<NodeState>(), services.GetRequiredService<IDoingModel>(), services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<SpendLedger>(), id => services.GetRequiredService<TranscriptBook>().Read(id, -1)?.Entries));
        builder.Services.AddSingleton(services => new DoingFollower(services.GetRequiredService<NodeState>(), services.GetRequiredService<DoingLines>(), services.GetRequiredService<TimeProvider>())
        {
            PerHour = () => services.GetRequiredService<RoleModels>().DoingLinesPerHour,
            Held = () => services.GetRequiredService<TurnOutage>().IsOpen,
            Error = logWriter,
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<DoingFollower>());
        builder.Services.AddSingleton(services => new Digest(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
        {
            Bounds = () => services.GetRequiredService<RoleModels>().Stale,
            Autopilot = () => services.GetRequiredService<RoleModels>().Autopilot,
            Ledger = services.GetRequiredService<SpendLedger>(),
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<Digest>());
        // The standing jobs (#1858): kept in the data folder, looked at when the next is due, said by the watchtower.
        builder.Services.AddSingleton(services => new StandingJobs(StandingJobs.FileIn(options.DataFolder), services.GetRequiredService<TimeProvider>(), line => logWriter.WriteLine(line))
        {
            Fingerprint = () => StandingJobs.FingerprintOf(services.GetRequiredService<NodeState>()),
            Enabled = () => options.Watchtower,
        });
        builder.Services.AddHostedService(services => new StandingJobsTimer(services.GetRequiredService<StandingJobs>(), services.GetRequiredService<TimeProvider>()));
        // The follow-up backlog's counts per repo, and the ring for an issue with no flight after a day (pilot #1226).
        builder.Services.AddHostedService(services => new FollowUpSweep(services.GetRequiredService<NodeState>(), services.GetService<IGitHub>(), services.GetRequiredService<TimeProvider>())
        {
            IssuesOff = services.GetRequiredService<IssuesOff>(), Planes = services.GetRequiredService<Planes>(),
            Error = services.GetRequiredService<LogWriter>(), Machine = options.Machine, Fleet = () => services.GetRequiredService<FlightCommander>().Fleet,
            EnsureFlights = (code, ct) => services.GetRequiredService<FlightCommander>().EnsureFollowUpFlightsAsync(code, ct),
            // The repo watch's open-issue read, so a repo it reads is not listed again for its follow-ups; the repos pilot works in, as the
            // watch reads; and its first pass, which the first sweep waits for (#1503).
            OpenIssues = services.GetRequiredService<RepoWatch>().OpenIssuesOf,
            TrackedRepos = () => [.. services.GetRequiredService<RepoCatalog>().Tracked().Select(r => r.GitHub).OfType<string>()],
            WatchRead = () => services.GetRequiredService<RepoWatch>().ReadEveryRepo,
        });
        builder.Services.AddSingleton(services => new StaleWatch(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
        {
            Bounds = () => services.GetRequiredService<RoleModels>().Stale,
            Trackers = () => services.GetRequiredService<FlightCommander>().Trackers,
            TellEndedJobs = (owners, ct) => services.GetRequiredService<JobRunner>().TellUntoldOf(owners, ct),
            Say = async (id, text, ct) =>
                (await services.GetRequiredService<NodeCommands>().RunAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = [text], Who = LegWatch.Who }, ct)).Ok,
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<StaleWatch>());
    }

    /// <summary>Releases of pilot itself.</summary>
    private static void AddUpdates(WebApplicationBuilder builder, NodeOptions options)
    {
        // Releases of pilot itself: by --update-policy, for an installed release only (NodeUpdater).
        builder.Services.AddSingleton<IReleaseFeed>(_ => options.ReleaseFeed is { } feed
            ? new FolderReleaseFeed(feed, NodeUpdater.Layout.Product)
            : new GhReleaseFeed(NodeUpdater.Repo, NodeUpdater.Workflows, channel: options.UpdateChannel));
        builder.Services.AddSingleton(sp => { var x = ActivatorUtilities.CreateInstance<NodeUpdater>(sp); x.Exit = NodeExitRecord.For(options.DataFolder); return x; });
        builder.Services.AddHostedService(services => services.GetRequiredService<NodeUpdater>());
    }

    /// <summary>The Settings page: the restart, the setup checklist and the settings commands.</summary>
    private static void AddSettings(WebApplicationBuilder builder, NodeOptions options)
    {
        // The Settings page: a saved setting restarts the node to run with it, and the setup checklist's fixes.
        builder.Services.AddSingleton<RunningCommands>();
        builder.Services.AddHostedService(services => new CutOffCommands(services.GetRequiredService<RunningCommands>(), services.GetRequiredService<NodeState>(), services.GetRequiredService<IHostApplicationLifetime>()));
        builder.Services.AddSingleton(sp => { var x = ActivatorUtilities.CreateInstance<NodeRestarter>(sp); x.Exit = NodeExitRecord.For(options.DataFolder); return x; });
        builder.Services.AddSingleton(services => new NodeSetup(options, Environment.ProcessPath ?? "pilot-node",
            services.GetRequiredService<SessionTrackerOptions>().Profile.Root)
        {
            // From the profile root (the same file in production), so a node on a temporary profile never reads or writes the real ~/.claude/settings.json.
            SettingsFile = Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "settings.json"),
            ShortcutToken = () => Flights.ShortcutTracker.TokenFrom(services.GetRequiredService<RoleModels>().ShortcutToken),
            HooksServing = () => services.GetRequiredService<HookHttp>().Serving,
            HooksToken = () => services.GetRequiredService<HookHttp>().Token,
            McpEndpoint = () => services.GetRequiredService<McpHttp>() is { Serving: true } http && services.GetRequiredService<RoleModels>().McpTransport == "http" ? (http.Url, http.PersonToken) : null,
            ToastHealth = services.GetService<Pilot.Node.Toasts.ToastHealth>(),
            Toaster = services.GetService<Pilot.Node.Toasts.Toaster>(),
            // A tracked repo's checkout, or the repo of a flight: the folders the node starts sessions in beside the watchtower's and the clone cache.
            IsRepoCheckout = folder => services.GetRequiredService<RepoCatalog>().Tracked().Select(r => r.Path)
                .Concat(services.GetRequiredService<NodeState>().Flights().Select(f => f.RepoPath))
                .Any(path => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(folder),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)),
        });
        builder.Services.AddSingleton(services => new GitHubSignIn(UserSecrets.For(options.DataFolder), GitHubSignIn.KeyIn(typeof(GitHubSignIn).Assembly), services.GetRequiredService<IGitHub>().AccountAsync,
            new HttpClient(new CountingHandler(NodeTraffic.Shared) { InnerHandler = new HttpClientHandler() }) { Timeout = Timeout.InfiniteTimeSpan },
            services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<GitHubSignIn>>()));
        builder.Services.AddSingleton<NodeSettingsCommands>();
        if (WatchdogWatch.Applies(options, OperatingSystem.IsWindows()))
        {
            builder.Services.AddHostedService(services => new WatchdogWatch(services.GetRequiredService<NodeState>(), services.GetRequiredService<NodeSetup>(), services.GetRequiredService<TimeProvider>(), services.GetRequiredService<LogWriter>()));
        }
        if (options.Shared)
        {
            builder.Services.AddHostedService<OffThePorts>();
        }
    }

    /// <summary>The session tracker, and what delivers a message to a session.</summary>
    private static void AddSessions(WebApplicationBuilder builder, NodeOptions options, LogWriter logWriter)
    {
        var relayFolder = RelayFolder(options);
        builder.Services.AddSingleton(services => new SessionTracker(
            services.GetRequiredService<NodeState>(),
            services.GetRequiredService<IClaudeAgents>(),
            services.GetRequiredService<SessionTrackerOptions>(),
            () => services.GetRequiredService<EventHub>().ClientCount > 0,
            services.GetRequiredService<TimeProvider>(),
            services.GetRequiredService<ILogger<SessionTracker>>())
        {
            Hooks = services.GetRequiredService<HookBook>(),
            Reports = services.GetRequiredService<ReportBook>(),
            Attachments = services.GetRequiredService<Attachments>(),
            Starts = services.GetRequiredService<StartOptionsBook>(),
            Launched = services.GetRequiredService<SessionLedger>(),
            Ledger = services.GetRequiredService<SpendLedger>(),
            Error = logWriter,
            IsWatchtowerId = id => services.GetRequiredService<Watchtower>().KnowsId(id),
            IsStreamSession = id => services.GetRequiredService<Watchtower>().OwnsSession(id),
            // One reader of Claude Code's job folder (the node's singleton), for both a job's record and whether its folder is gone.
            JobRecord = services.GetRequiredService<ClaudeJobState>().Read,
            JobGone = services.GetRequiredService<ClaudeJobState>().IsGone,
            // A fork or resume made outside the node is told by its process's --resume (#1844).
            CommandLineOf = Pilot.Node.Flights.ProcessDetails.ReadFullCommandLine,
            // A session that ends on its own takes its queued jobs off the queue (#327).
            DropJobs = (owners, why) => services.GetRequiredService<JobRunner>().DropQueuedOf(owners, why),
            IsBeingReplaced = id => services.GetRequiredService<LegCommander>().IsBeingReplaced(id),
            // What the node keeps for a session alone goes when its row ends or is forgotten (#2038).
            SessionGone = SessionGoneOf(services.GetRequiredService<TranscriptBook>(), services.GetRequiredService<McpHttp>(), services.GetRequiredService<ShellLines>()),
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<SessionTracker>());
        // The relay's throwaway session runs in a folder of the node's own, as v1's runs in its state folder.
        builder.Services.AddSingleton<ISessionDelivery>(services => new ClaudeCliDelivery(
            services.GetRequiredService<IClaudeAgents>(), relayFolder, services.GetRequiredService<SessionTrackerOptions>().Profile) {
            RosterFile = SessionRoster.FileIn(options.DataFolder),
            RestoreMcpConfig = (name, cwd, path) => services.GetRequiredService<ClaudeWorkerLauncher>().RestoreMcpConfig(name, cwd, path),
        });
        AddSessionMessenger(builder, logWriter);
    }

    /// <summary>The relay's throwaway session runs in this folder of the node's own, as v1's runs in its state folder.</summary>
    private static string RelayFolder(NodeOptions options) => Pilot.Node.Sessions.NodeFolders.Relay(options.DataFolder);
}
