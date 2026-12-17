using System.Globalization;
using LAN.Lib;
using Pilot.Contracts;
using Pilot.Node.Flights;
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
        // A reboot made ready (#916): maintenance mode, every live session told to save its state, the node collecting the files.
        builder.Services.AddSingleton<RebootHold>();
        builder.Services.AddSingleton(services =>
        {
            var messenger = services.GetRequiredService<SessionMessenger>();
            return new RebootPrep(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>(), RebootPrep.FolderIn(options.DataFolder), services.GetRequiredService<RebootHold>())
            {
                MaintenanceOn = () => services.GetRequiredService<RoleModels>().Maintenance,
                Lifted = () => services.GetRequiredService<JobRunner>().Pump(),
                Say = async (id, text, ct) => (await messenger.SayAsync(new CommandRequest { Verb = Verbs.Say, Target = Verbs.SessionTarget(id), Args = [text], Who = "node" }, ct)).Ok,
                // Ended as the node's own stop, without cancelling the jobs the session queued: a queued job stays queued for the session that starts again.
                EndKeepingJobs = async (id, why, ct) => await messenger.StopAsync(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(id), Args = [why], Who = Flights.LegWatch.Who }, ct, $"{SessionEndReasons.Watchtower}: {why}"),
                Restore = async (row, file, ct) =>
                {
                    await services.GetRequiredService<LegCommander>().RebootSavedAsync(row, file, ct);
                    await services.GetRequiredService<PrReviews>().RebootSavedAsync(row, file, ct);
                },
                BoundSetting = () => services.GetRequiredService<RoleModels>().RebootBound,
                // The event log read costs; asked at most every two minutes (a boot after the request is a one-way fact once seen).
                BootedAfter = CachedBoot(),
                WorkOf = async (row, ct) => await WorkLeft(services.GetRequiredService<IGit>(), row.Cwd, ct),
                End = async (id, why, ct) => await messenger.EndAsync(new CommandRequest { Verb = Verbs.EndSession, Target = Verbs.SessionTarget(id), Args = [why], Who = Flights.LegWatch.Who }, ct),
                SetMaintenance = on => services.GetRequiredService<NodeSettingsCommands>().Set(new CommandRequest
                    { Verb = Verbs.Set, Target = Verbs.NodeTarget, Args = [NodeSettings.MaintenanceKey, on ? "on" : "off"], Who = "node" }),
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<RebootPrep>());
        return logWriter;
    }

    private static Func<DateTimeOffset, DateTimeOffset?> CachedBoot()
    {
        var gate = new object();
        DateTime? asked = null;
        DateTimeOffset? answer = null;
        return after =>
        {
            lock (gate)
            {
                if (answer is null && (asked is null || DateTime.UtcNow - asked >= TimeSpan.FromMinutes(2)))
                {
                    asked = DateTime.UtcNow;
                    answer = MachineBoot.Read(after)?.BootedAt;
                }
                return answer;
            }
        };
    }

    // What a session left in its folder, read with git off every lock: uncommitted changes and commits not on a remote branch. Null when the folder is no
    // checkout, git cannot read it, or nothing is left.
    private static async Task<string?> WorkLeft(Flights.IGit git, string folder, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(folder) || !Flights.Planes.IsCheckout(folder))
        {
            return null;
        }
        var parts = new List<string>();
        var status = await git.RunAsync(["status", "--porcelain"], folder, cancellationToken);
        if (status.Ok && status.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length is > 0 and var files)
        {
            parts.Add($"{files} uncommitted {(files == 1 ? "file" : "files")}");
        }
        var ahead = await git.RunAsync(["rev-list", "--count", "HEAD", "--not", "--remotes"], folder, cancellationToken);
        if (ahead.Ok && int.TryParse(ahead.Output.Trim(), out var commits) && commits > 0)
        {
            parts.Add($"{commits} {(commits == 1 ? "commit" : "commits")} not pushed");
        }
        return parts.Count > 0 ? string.Join(", ", parts) : null;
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
                        Archive = new FlightArchive(options.DataFolder) { Error = logWriter },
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
        builder.Services.AddSingleton(services => services.GetRequiredService<StoreRecovery>().State);
        builder.Services.AddSingleton<PageViews>();
        builder.Services.AddSingleton<EventHub>();
        // The desktop toasts of Ring cards (#1356) and the pilot: scheme their click opens: Windows only.
        Pilot.Node.Toasts.ToastServices.AddToasts(builder.Services);
    }

    /// <summary>What the node knows of Claude Code: its agents, the hooks and the transcripts.</summary>
    private static void AddSessionBooks(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton<IClaudeAgents, ClaudeCliAgents>();
        var relayFolder = RelayFolder(options);
        builder.Services.AddSingleton(SessionTrackerOptions.FromEnvironment() with { HiddenFolders = [relayFolder] });
        builder.Services.AddSingleton<ReportBook>();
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
        builder.Services.AddSingleton(services => new Pilot.Node.Designs.DesignSync(services.GetRequiredService<Pilot.Node.Designs.DesignStore>(), services.GetRequiredService<RepoCatalog>(), services.GetRequiredService<IGitHub>(), services.GetRequiredService<TimeProvider>(), options.Machine) { IssuesOff = services.GetRequiredService<IssuesOff>(), Error = logWriter, Lock = services.GetRequiredService<Pilot.Node.Designs.DesignLock>(), Record = services.GetRequiredService<Pilot.Node.Designs.DesignRecord>(), PrefixOf = repo => { var flights = services.GetRequiredService<NodeState>(); return FlightCodes.PrefixFor(repo, flights.Flights(), flights.ArchivedFlightRows()); }, Mirrored = () => services.GetRequiredService<NodeState>().RefreshIdeaDesigns(), OpenIssues = services.GetRequiredService<RepoWatch>().OpenIssuesOf, WatchRead = () => services.GetRequiredService<RepoWatch>().FirstPass });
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
            LastMaintenance = () => services.GetRequiredService<IdleMaintenance>().Last,
            DiskAlertGb = () => services.GetRequiredService<RoleModels>().DiskAlertGb,
            Planes = services.GetRequiredService<Planes>(),
            GitHub = services.GetService<IGitHub>(),
            Queue = services.GetRequiredService<RemovalQueue>(),
            Repos = () => [.. services.GetRequiredService<RepoCatalog>().Repos().Where(r => r.GitHub is not null).Select(r => r.Path)],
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
        builder.Services.AddSingleton<StopGate>();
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
            flights.Attachments = services.GetRequiredService<Attachments>();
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
            // The last copy of each peer's flights and legs, so a flight of a node that went down can still be read (#894).
            flights.Copy = services.GetRequiredService<FleetCopy>();
            return flights;
        });
        builder.Services.AddSingleton(services => new PeerPresence(services.GetRequiredService<TimeProvider>(),
            () => TimeSpan.FromHours(services.GetRequiredService<RoleModels>().Stale.UnreachableHours),
            PeerAway.Cards(services.GetRequiredService<NodeState>)));
        builder.Services.AddSingleton(services => new PresenceFleet(new HeldTokenFleet(Environment.GetEnvironmentVariable("PILOT_CLIENT_GRANTS") is { Length: > 0 } grants
                ? grants
                : Path.Combine(options.DataFolder, "client-grants.json"),
                // Where each held node announces itself now, when this node runs LAN discovery; else the last address it answered at.
                services.GetService<LAN.Lib.LanDiscovery>() is { } lan ? () => lan.PeersOf(NodeWire.LanService) : null),
            services.GetRequiredService<PeerPresence>()));
        builder.Services.AddHostedService(services => new PeerProbe(services.GetRequiredService<PresenceFleet>(), services.GetRequiredService<TimeProvider>()));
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
        builder.Services.AddSingleton(_ => new SpendLedger(SpendLedger.FileIn(options.DataFolder)) { Error = logWriter });
        builder.Services.AddSingleton(services => new ClaudeWorkerLauncher(services.GetRequiredService<ClaudeTrust>(), services.GetRequiredService<StartOptionsBook>(),
            services.GetRequiredService<SessionLedger>(), options, services.GetRequiredService<SendTimings>(), ClaudeWorkerLauncher.BriefFolderIn(options.DataFolder),
            services.GetRequiredService<ClaudeJobRemoval>(), services.GetRequiredService<McpHttp>(), () => services.GetRequiredService<RoleModels>().McpTransport));
        builder.Services.AddSingleton(services => new LoggingWorkerLauncher(services.GetRequiredService<ClaudeWorkerLauncher>(), logWriter,
            services.GetRequiredService<ClaudeJobState>(), services.GetRequiredService<TimeProvider>()) { Reboot = services.GetRequiredService<RebootHold>() });
        builder.Services.AddSingleton<IWorkerLauncher>(services => services.GetRequiredService<LoggingWorkerLauncher>());
        builder.Services.AddHostedService(services => new StartWatch(services.GetRequiredService<IWorkerLauncher>()));
        builder.Services.AddSingleton<ICheckRunner, JobCheckRunner>();
        builder.Services.AddSingleton<IGitHub, GhCli>();
        builder.Services.AddSingleton(_ => new RoleModels(options.Saved));
        builder.Services.AddSingleton(services => 
        {
            var gate = new StartGate(services.GetRequiredService<NodeState>(), services.GetRequiredService<TimeProvider>())
            {
                Outage = services.GetRequiredService<TurnOutage>(), Reboot = services.GetRequiredService<RebootHold>(),
                StatusLimit = services.GetRequiredService<RoleModels>().StartLimit,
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
            // The peers this node holds grants for count in admission; a setting the keeper of the count is sent is applied as this machine's own.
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
            CreateFlight = (command, token) => services.GetRequiredService<FlightCommander>().RunAsync(command, token),
        });
        // What a failure under investigation does to its PR: retried once, then the tower on alert and the flights held. Its alerts are kept
        // in the data folder too, so a restart keeps the holds.
        builder.Services.AddSingleton(services => new FailureAlerts(services.GetRequiredService<NodeState>(), services.GetRequiredService<IGitHub>(),
            services.GetRequiredService<FailureInvestigations>(), services.GetRequiredService<TimeProvider>(), FailureAlerts.FileIn(options.DataFolder))
        {
            Error = logWriter,
        });
    }

    /// <summary>The leg commander.</summary>
    private static void AddLegs(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton(services =>
        {
            var legs = ActivatorUtilities.CreateInstance<LegCommander>(services);
            legs.Models = services.GetRequiredService<RoleModels>();
            legs.Gate = services.GetRequiredService<StartGate>();
            legs.DesignRecord = services.GetRequiredService<Pilot.Node.Designs.DesignRecord>();
            legs.DesignFiles = services.GetRequiredService<Pilot.Node.Designs.DesignStore>();
            legs.DropJobs = (owners, why) => services.GetRequiredService<JobRunner>().DropQueuedOf(owners, why);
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
            return reviews;
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<PrReviews>());
    }

    /// <summary>The commands the node takes, the assistant's commands it runs, and the LAN: the grants and, when announced, its discovery.</summary>
    private static void AddCommands(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton<Autopilot>();
        builder.Services.AddSingleton<NodeCommands>();
        builder.Services.AddSingleton<NodeLan>();
        if (options.Lan && options.LanAnnounce)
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
                Ledger = services.GetRequiredService<SessionLedger>(),
                Gate = services.GetRequiredService<StartGate>(),
                Outage = services.GetRequiredService<TurnOutage>(),
                Error = logWriter,
                Ready = services.GetRequiredService<JobRunner>().Recovered,
                StartedPlanner = legs.StartedPlanner, PlannerStarting = legs.PlannerStarting, LegsStarting = legs.LegsStarting, PlannerGateHeld = legs.PlannerGateHeld, CallingAnything = legs.IsCallingAnything,
                RestartPlanner = legs.RestartPlannerAsync,
                StopPlanner = legs.StopPlannerAsync,
                RestartWorker = legs.RestartWorkerAsync,
                RestartValidator = legs.RestartValidatorAsync,
                PlaneHead = legs.PlaneHeadOfAsync,
                PlaneCommits = legs.PlaneCommitsAsync,
                StartTicker = legs.StartTickerAsync, WakeWaits = legs.WakeWaits,
                StopSession = legs.StopSessionAsync,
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
                WillStartItself = services.GetRequiredService<LegCommander>().WillStartItself,
                Prepare = start => services.GetRequiredService<ClaudeWorkerLauncher>().WithMcp(start),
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

    /// <summary>The machine's sampling, and the node's own row, which rides the same clock.</summary>
    private static void AddMachine(WebApplicationBuilder builder, NodeOptions options)
    {
        builder.Services.AddSingleton(services =>
        {
            var state = services.GetRequiredService<NodeState>();
            var tracker = services.GetRequiredService<SessionTracker>();
            var jobs = services.GetRequiredService<JobRunner>();
            return new MachineSampler(state, services.GetRequiredService<TimeProvider>())
            {
                // A session's name, or the watchtower's role for the node's own; a job's id. A job's tree is walked from its root.
                Owners = () =>
                {
                    var sessions = state.Sessions().ToDictionary(s => s.Id, StringComparer.Ordinal);
                    var owners = new List<(string, int)>();
                    foreach (var (id, pid) in tracker.LivePids())
                    {
                        if (sessions.TryGetValue(id, out var row))
                        {
                            owners.Add((row.Role == SessionRole.Watchtower ? MachineSampler.WatchtowerOwner : row.Name, pid));
                        }
                    }
                    foreach (var (id, pid) in jobs.RunningPids())
                    {
                        owners.Add((id, pid));
                    }
                    return owners;
                },
                // The repos' drive, else the Claude profile's (one and the same on most machines).
                DiskPath = () => options.RepoRoots.FirstOrDefault(Directory.Exists) ?? services.GetRequiredService<SessionTrackerOptions>().Profile.Root,
                // Every 5 s while a GUI or TUI shows Home, where the machine is drawn; every 15 s otherwise.
                Views = services.GetRequiredService<PageViews>(),
                Logger = services.GetService<ILogger<MachineSampler>>(),
            };
        });
        // Off for a test node, whose stream a sample every few seconds would number into the deltas the test counts.
        if (options.MachineSampling)
        {
            builder.Services.AddHostedService(services => services.GetRequiredService<MachineSampler>());
            // One sweep, both the hosted look and the handler of a stray card's End (end-stray), which only ends what it named.
            builder.Services.AddSingleton(services => new StraySweep(services.GetRequiredService<NodeState>(), OsProcessTable.Instance, services.GetRequiredService<TimeProvider>()) { LivePids = () => services.GetRequiredService<SessionTracker>().LivePids().Select(p => (p.Id, p.Pid)).ToList(), KnownOf = services.GetRequiredService<JobRunner>().KnownOf });
            builder.Services.AddHostedService(services => services.GetRequiredService<StraySweep>());
            // The same table, read for callers that hammer the node (#870); its End is end-poller.
            builder.Services.AddSingleton(services => new PollerSweep(services.GetRequiredService<NodeState>(), services.GetRequiredService<CommandCallers>(), OsProcessTable.Instance, services.GetRequiredService<TimeProvider>()) { LivePids = () => services.GetRequiredService<SessionTracker>().LivePids().Select(p => p.Pid).ToList(), KnownOf = services.GetRequiredService<JobRunner>().KnownOf });
            builder.Services.AddHostedService(services => services.GetRequiredService<PollerSweep>());
            // The node's own row rides the same tick of the clock (a settings change has no event to hook).
            builder.Services.AddSingleton(services =>
            {
                var state = services.GetRequiredService<NodeState>();
                var models = services.GetRequiredService<RoleModels>();
                var watchtower = services.GetRequiredService<Watchtower>();
                return new NodeRowPublisher(state, () => new NodeRow
                {
                    Maintenance = models.Maintenance, Autopilot = models.Autopilot,
                    AcceptsFleetFlights = models.AcceptsFleetFlights,
                    Account = state.Usage()?.Account,
                    CanRunGui = services.GetRequiredService<JobRunner>().GuiWhy() is null,
                    GuiReason = services.GetRequiredService<JobRunner>().GuiWhy(),
                    ArchivedFlights = state.ArchivedFlightCount(), IdeasRead = state.IdeasRead,
                    Watchtower = watchtower.Health(),
                }, services.GetRequiredService<TimeProvider>())
                {
                    Logger = services.GetService<ILogger<NodeRowPublisher>>(),
                };
            });
            builder.Services.AddHostedService(services => services.GetRequiredService<NodeRowPublisher>());
            // Landed flights past archive-landed-after are archived in small batches, off the start path (PIL1083).
            builder.Services.AddHostedService(services => new FlightArchiveSweep(services.GetRequiredService<NodeState>(), services.GetRequiredService<FlightArchiver>(), services.GetRequiredService<FlightCommander>(), services.GetRequiredService<TimeProvider>())
            {
                After = () => services.GetRequiredService<RoleModels>().ArchiveLandedAfter,
                Archived = () => services.GetRequiredService<NodeRowPublisher>().Tick(),
                Error = services.GetRequiredService<LogWriter>(),
            });
            // Branches of flights that landed before the node deleted them at landing go in small batches, off the start path (PIL1101).
            builder.Services.AddHostedService(services => new LandedBranchSweep(services.GetRequiredService<NodeState>(), new LandedBranches(services.GetRequiredService<Planes>().Git), services.GetService<IGitHub>(), services.GetRequiredService<TimeProvider>())
            {
                Enabled = () => services.GetRequiredService<RoleModels>().DeleteLandedBranches,
                Error = services.GetRequiredService<LogWriter>(),
            });
        }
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
                MaxRunning = Math.Max(1, nodeOptions.MaxJobs),
                JobsPerRepo = nodeOptions.Saved?.JobsPerRepo ?? NodeSettings.JobsPerRepoDefault,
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
                EndedAfterTurn = id => services.GetRequiredService<SessionTracker>().EndedAfterFinishedTurn(id),
                // A job's end is told to its owner only once the tracker has listed the sessions (pilot #810), as the watchtower waits.
                Ready = () => services.GetRequiredService<SessionTracker>().FirstPoll,
                Lifetime = services.GetService<Microsoft.Extensions.Hosting.IHostApplicationLifetime>(),
            };
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<JobRunner>());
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
        // The brain answers a summary; the one-off call of the summary model (sonnet by default) is what runs when it is down (PIL855).
        builder.Services.AddSingleton<ISummaryModel>(services => new BrainSummaryModel(services.GetRequiredService<IBrain>(),
            new ClaudeSummaryModel(Path.Combine(options.DataFolder, "summary"), services.GetRequiredService<RoleModels>()),
            line => logWriter.WriteLine(line)));
        builder.Services.AddSingleton(services => new Summaries(services.GetRequiredService<NodeState>(), services.GetRequiredService<ISummaryModel>(), services.GetRequiredService<TimeProvider>())
        {
            Machine = options.Machine,
            Bounds = () => services.GetRequiredService<RoleModels>().Stale,
            // What a card the call proposes as resolved is checked against.
            GitHub = services.GetRequiredService<IGitHub>(),
            // The nodes this user's grants reach, the same a create-flight in maintenance may route to.
            Fleet = services.GetRequiredService<FlightCommander>().Fleet,
        });
        // The fleet summary follows changes through the watchtower while a client is attached (PIL903).
        builder.Services.AddSingleton(services => new SummaryFollower(services.GetRequiredService<NodeState>(), services.GetRequiredService<Summaries>(), services.GetRequiredService<TimeProvider>())
        {
            Bounds = () => services.GetRequiredService<RoleModels>().Stale,
            Error = logWriter,
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<SummaryFollower>());
        // A flight's doing line (pilot #1854): Haiku writes it from what the node holds, and the follower keeps it current within doing-lines-per-hour.
        builder.Services.AddSingleton<IDoingModel>(_ => new ClaudeDoingModel(Path.Combine(options.DataFolder, "doing")));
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
            IssuesOff = services.GetRequiredService<IssuesOff>(),
            Error = services.GetRequiredService<LogWriter>(), Machine = options.Machine, Fleet = () => services.GetRequiredService<FlightCommander>().Fleet,
            EnsureFlights = (code, ct) => services.GetRequiredService<FlightCommander>().EnsureFollowUpFlightsAsync(code, ct),
            // The repo watch's open-issue read, so a repo it reads is not listed again for its follow-ups; the repos pilot works in, as the
            // watch reads; and its first pass, which the first sweep waits for (#1503).
            OpenIssues = services.GetRequiredService<RepoWatch>().OpenIssuesOf,
            TrackedRepos = () => [.. services.GetRequiredService<RepoCatalog>().Tracked().Select(r => r.GitHub).OfType<string>()],
            WatchRead = () => services.GetRequiredService<RepoWatch>().FirstPass,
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
            : new GhReleaseFeed(NodeUpdater.Repo, channel: options.UpdateChannel));
        builder.Services.AddSingleton(sp => { var x = ActivatorUtilities.CreateInstance<NodeUpdater>(sp); x.Exit = NodeExitRecord.For(options.DataFolder); return x; });
        builder.Services.AddHostedService(services => services.GetRequiredService<NodeUpdater>());
    }

    /// <summary>The Settings page: the restart, the setup checklist and the settings commands.</summary>
    private static void AddSettings(WebApplicationBuilder builder, NodeOptions options)
    {
        // The Settings page: a saved setting restarts the node to run with it, and the setup checklist's fixes.
        builder.Services.AddSingleton(sp => { var x = ActivatorUtilities.CreateInstance<NodeRestarter>(sp); x.Exit = NodeExitRecord.For(options.DataFolder); return x; });
        builder.Services.AddSingleton(services => new NodeSetup(options, Environment.ProcessPath ?? "pilot-node",
            services.GetRequiredService<SessionTrackerOptions>().Profile.Root)
        {
            // From the profile root (the same file in production), so a node on a temporary profile never reads or writes the real ~/.claude/settings.json.
            SettingsFile = Path.Combine(services.GetRequiredService<SessionTrackerOptions>().Profile.Root, "settings.json"),
            ShortcutToken = () => Flights.ShortcutTracker.TokenFrom(services.GetRequiredService<RoleModels>().ShortcutToken),
            HooksServing = () => services.GetRequiredService<HookHttp>().Serving,
            HooksToken = () => services.GetRequiredService<HookHttp>().Token,
            ToastHealth = services.GetService<Pilot.Node.Toasts.ToastHealth>(),
            Toaster = services.GetService<Pilot.Node.Toasts.Toaster>(),
            // A tracked repo's checkout, or the repo of a flight: the folders the node starts sessions in beside the watchtower's and the clone cache.
            IsRepoCheckout = folder => services.GetRequiredService<RepoCatalog>().Tracked().Select(r => r.Path)
                .Concat(services.GetRequiredService<NodeState>().Flights().Select(f => f.RepoPath))
                .Any(path => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)), Path.TrimEndingDirectorySeparator(folder),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)),
        });
        builder.Services.AddSingleton<NodeSettingsCommands>();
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
        });
        builder.Services.AddHostedService(services => services.GetRequiredService<SessionTracker>());
        // The relay's throwaway session runs in a folder of the node's own, as v1's runs in its state folder.
        builder.Services.AddSingleton<ISessionDelivery>(services => new ClaudeCliDelivery(
            services.GetRequiredService<IClaudeAgents>(), relayFolder, services.GetRequiredService<SessionTrackerOptions>().Profile) { RosterFile = SessionRoster.FileIn(options.DataFolder) });
        AddSessionMessenger(builder, logWriter);
    }

    /// <summary>The relay's throwaway session runs in this folder of the node's own, as v1's runs in its state folder.</summary>
    private static string RelayFolder(NodeOptions options) => Path.Combine(options.DataFolder, "relay");
}
