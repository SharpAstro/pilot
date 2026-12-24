using Pilot.Contracts;
using Pilot.Node.Flights;
using Pilot.Node.Sessions;
using Pilot.Node.Updates;

namespace Pilot.Node;

public static partial class NodeApp
{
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
                    return MachineSampler.BuildOwners(owners, jobs.RunningPids(), Environment.ProcessId);
                },
                // A job's CPU is counted by its group, not by the walk above (#2114).
                Groups = jobs.RunningGroups,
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
            builder.Services.AddSingleton(services => new NodeRowPublisher(services.GetRequiredService<NodeState>(), () => OwnRow(services), services.GetRequiredService<TimeProvider>())
            {
                Logger = services.GetService<ILogger<NodeRowPublisher>>(),
            });
            builder.Services.AddHostedService(services => services.GetRequiredService<NodeRowPublisher>());
            // Landed flights past archive-landed-after are archived in small batches, off the start path (PIL1083).
            builder.Services.AddHostedService(services => new FlightArchiveSweep(services.GetRequiredService<NodeState>(), services.GetRequiredService<FlightArchiver>(), services.GetRequiredService<FlightCommander>(), services.GetRequiredService<TimeProvider>())
            {
                After = () => services.GetRequiredService<RoleModels>().ArchiveLandedAfter,
                Archived = () => services.GetRequiredService<NodeRowPublisher>().Tick(),
                Error = services.GetRequiredService<LogWriter>(),
            });
            AddJobRetention(builder, options);
            // Branches of flights that landed before the node deleted them at landing go in small batches, off the start path (PIL1101).
            builder.Services.AddHostedService(services => new LandedBranchSweep(services.GetRequiredService<NodeState>(), new LandedBranches(services.GetRequiredService<Planes>().Git), services.GetService<IGitHub>(), services.GetRequiredService<TimeProvider>())
            {
                Enabled = () => services.GetRequiredService<RoleModels>().DeleteLandedBranches,
                Error = services.GetRequiredService<LogWriter>(),
            });
        }
    }
}
